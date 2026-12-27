import Foundation

enum QwenProtocol {
    static let name = "Qwen Omni (Alibaba)"
    private struct Catalog: Decodable {
        let voices: [String]
        let languages: [String]
    }

    private static let catalog: Catalog = {
        guard let url = Bundle.main.url(forResource: "QwenVoices", withExtension: "json"),
              let data = try? Data(contentsOf: url),
              let catalog = try? JSONDecoder().decode(Catalog.self, from: data) else {
            return Catalog(voices: ["Tina"], languages: [])
        }
        return catalog
    }()

    static var voices: [String] { catalog.voices }
    static func supports(_ language: String) -> Bool {
        catalog.languages.contains(language.components(separatedBy: "-")[0])
    }
    static func validWorkspace(_ id: String) -> Bool {
        id.range(of: #"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\z"#, options: .regularExpression) != nil
    }
    static func message(_ type: String, fields: [String: Any] = [:]) throws -> Data {
        var object = fields
        object["type"] = type
        return try JSONSerialization.data(withJSONObject: object)
    }
}

actor GeminiLiveTransport {
    private var qwenPrompt = ""
    private var qwenTextPending = false
    private var qwenRestorePrompt = false
    private var qwenHasAudio = false
    private var qwenLastFrame = Date.distantPast
    private var qwenTimeout: Task<Void, Never>?
    enum Event: Sendable {
        case connected
        case reconnecting
        case inputTranscript(String)
        case outputTranscript(String)
        case audio(Data)
        case interrupted
        case turnComplete
        case toolRequested(GeminiServerMessage.ToolCall)
        case mediaDropped(String, Int)
        case mediaSent(String, Int)
        case mediaMetrics(String)
        case ended
    }

    private var socket: URLSessionWebSocketTask?
    private var receiveTask: Task<Void, Never>?
    private var continuation: AsyncThrowingStream<Event, Error>.Continuation?
    private var streamID: UUID?
    private var openAi: OpenAiLiveTransport?
    private var configuration: GeminiLiveConfiguration?
    private var apiKey: String?
    private var resumptionHandle: String?
    private var seededHistory = false
    private var reconnectAttempts = 0
    private var closed = false
    private var ready = false
    private struct QueuedMedia: Sendable {
        let data: Data
        let kind: String
        let enqueuedAt: TimeInterval
    }
    private var mediaQueue: [QueuedMedia] = []
    private var queuedMediaBytes = 0
    private var drainingMedia = false
    private var droppedAudio = 0
    private var droppedVideo = 0
    private var mediaGeneration = 0
    private var sentAudio = 0
    private var sentVideo = 0
    private var enqueuedAudio = 0

    func eventStream() -> AsyncThrowingStream<Event, Error> {
        let id = UUID()
        streamID = id
        return AsyncThrowingStream { continuation in
            self.continuation = continuation
            continuation.onTermination = { [weak self] _ in
                Task { await self?.closeStream(id) }
            }
        }
    }

    private func closeStream(_ id: UUID) async {
        if streamID == id { await close() }
    }

    func connect(apiKey: String, configuration: GeminiLiveConfiguration) async throws {
        let normalizedKey = apiKey.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !normalizedKey.isEmpty else { throw GeminiLiveError.missingAPIKey }
        closeSocketOnly()
        self.apiKey = normalizedKey
        self.configuration = configuration
        resumptionHandle = nil
        seededHistory = false
        reconnectAttempts = 0
        closed = false
        if let workspace = configuration.qwenWorkspace {
            try openQwenSocket(workspace, key: normalizedKey, configuration: configuration)
            return
        }
        if configuration.useOpenAi {
            let id = streamID
            let live = await OpenAiLiveTransport(key: normalizedKey, configuration: configuration) { [weak self] result in
                Task { await self?.receiveOpenAi(result, stream: id) }
            }
            openAi = live
            try await live.start()
            return
        }
        try await openSocket()
    }

    private func receiveOpenAi(_ result: Result<Event, Error>, stream: UUID?) {
        guard streamID == stream, !closed else { return }
        switch result {
        case .success(let event):
            if case .connected = event { ready = true }
            continuation?.yield(event)
        case .failure(let error):
            continuation?.finish(throwing: error)
        }
    }

    func sendAudio(_ pcm: Data) async {
        if let openAi { await openAi.sendAudio(pcm); return }
        do {
            enqueueMedia(
                try configuration?.qwenWorkspace == nil ? GeminiLiveConfiguration.realtimeAudioMessage(pcm)
                    : QwenProtocol.message("input_audio_buffer.append", fields: ["audio": pcm.base64EncodedString()]),
                limit: 128 * 1_024,
                kind: "audio"
            )
        } catch {
            continuation?.finish(throwing: error)
        }
    }

    func finishAudioStream() async throws {
        if let openAi { await openAi.mute(); return }
        if configuration?.qwenWorkspace != nil { qwenHasAudio = false; return }
        try await send(GeminiLiveConfiguration.audioStreamEndMessage())
    }

    func suspendForSystemInterruption() async throws {
        if let openAi {
            await openAi.suspendForSystemInterruption()
            return
        }
        if configuration?.qwenWorkspace != nil { qwenHasAudio = false; return }
        try await send(GeminiLiveConfiguration.audioStreamEndMessage())
    }

    func resumeAfterSystemInterruption() async {
        if let openAi { await openAi.unmute() }
    }

    func sendText(_ text: String) async throws {
        guard ready else { throw GeminiLiveError.disconnected }
        if let openAi { try await openAi.sendText(text); return }
        if configuration?.qwenWorkspace != nil {
            guard !qwenTextPending, !qwenRestorePrompt else { throw GeminiLiveError.invalidResponse }
            qwenTextPending = true
            let prompt = qwenPrompt + "\nRespond once to this user message:\n" + text
            try await send(QwenProtocol.message("session.update", fields: ["session": ["instructions": prompt]]))
            return
        }
        try await send(GeminiLiveConfiguration.textTurnMessage(text))
    }

    func sendVideo(_ jpeg: Data) async {
        if let openAi { await openAi.sendVideo(jpeg); return }
        do {
            if configuration?.qwenWorkspace != nil {
                guard qwenHasAudio, jpeg.count <= 190_000, Date().timeIntervalSince(qwenLastFrame) >= 1 else { return }
                qwenLastFrame = Date()
                enqueueMedia(try QwenProtocol.message("input_image_buffer.append", fields: ["image": jpeg.base64EncodedString()]),
                             limit: 256 * 1_024, kind: "wideo")
                return
            }
            enqueueMedia(
                try GeminiLiveConfiguration.realtimeVideoMessage(jpeg),
                limit: 32 * 1_024,
                kind: "wideo"
            )
        } catch {
            continuation?.finish(throwing: error)
        }
    }

    func stopVideo() async {
        if let openAi { await openAi.stopVideo() }
    }

    func sendToolResponse(id: String, name: String, response: [String: Any]) async throws {
        if let openAi {
            try await openAi.toolResponse(id: id, data: JSONSerialization.data(withJSONObject: response))
            return
        }
        try await send(GeminiLiveConfiguration.toolResponseMessage(id: id, name: name, response: response))
    }

    func close() async {
        guard !closed else { return }
        closed = true
        ready = false
        clearMediaQueue()
        let previousOpenAi = openAi
        openAi = nil
        closeSocketOnly()
        continuation?.finish()
        continuation = nil
        streamID = nil
        apiKey = nil
        configuration = nil
        resumptionHandle = nil
        if let previousOpenAi { await previousOpenAi.close() }
    }

    private func openQwenSocket(_ workspace: String, key: String, configuration: GeminiLiveConfiguration) throws {
        guard QwenProtocol.validWorkspace(workspace),
              let url = URL(string: "wss://\(workspace).ap-southeast-1.maas.aliyuncs.com/api-ws/v1/realtime?model=qwen3.8-omni-flash-realtime")
        else { throw GeminiLiveError.invalidResponse }
        var request = URLRequest(url: url)
        request.setValue("Bearer " + key, forHTTPHeaderField: "Authorization")
        let task = URLSession.shared.webSocketTask(with: request)
        socket = task
        qwenTextPending = false
        qwenRestorePrompt = false
        qwenHasAudio = false
        qwenLastFrame = .distantPast
        qwenPrompt = configuration.instruction + "\n" + configuration.history.suffix(12).map {
            ($0.gemini ? "Assistant: " : "User: ") + $0.text
        }.joined(separator: "\n")
        task.resume()
        qwenTimeout = Task { [weak self] in
            try? await Task.sleep(for: .seconds(25))
            guard !Task.isCancelled else { return }
            await self?.qwenTimedOut(task)
        }
        receiveTask = Task { [weak self] in await self?.receiveQwen(task) }
    }

    private func qwenTimedOut(_ task: URLSessionWebSocketTask) {
        if socket == task, !ready { continuation?.finish(throwing: GeminiLiveError.disconnected) }
    }

    private func receiveQwen(_ task: URLSessionWebSocketTask) async {
        do {
            while !Task.isCancelled, task == socket {
                let message = try await task.receive()
                guard task == socket, !Task.isCancelled else { return }
                guard case .string(let text) = message,
                      let event = try JSONSerialization.jsonObject(with: Data(text.utf8)) as? [String: Any]
                else { throw GeminiLiveError.invalidResponse }
                switch event["type"] as? String {
                case "session.created":
                    let session: [String: Any] = [
                        "modalities": ["text", "audio"], "instructions": qwenPrompt,
                        "enable_search": configuration?.allowGoogleSearch ?? false,
                        "input_audio_transcription": ["model": "qwen3-asr-flash-realtime"],
                        "turn_detection": ["type": "semantic_vad"],
                        "audio": [
                            "input": ["format": ["type": "pcm", "sample_rate": 16000] as [String: Any]],
                            "output": ["voice": configuration?.voiceName ?? "Tina", "format": ["type": "pcm", "sample_rate": 24000] as [String: Any]] as [String: Any]
                        ]
                    ]
                    try await send(QwenProtocol.message("session.update", fields: ["session": session]))
                case "session.updated":
                    if !ready {
                        ready = true
                        qwenTimeout?.cancel()
                        continuation?.yield(.connected)
                    } else if qwenTextPending {
                        qwenTextPending = false
                        qwenRestorePrompt = true
                        try await send(QwenProtocol.message("response.create"))
                    }
                case "input_audio_buffer.speech_started": continuation?.yield(.interrupted)
                case "conversation.item.input_audio_transcription.completed":
                    if let text = event["transcript"] as? String { continuation?.yield(.inputTranscript(text)) }
                case "response.audio_transcript.delta":
                    if let delta = event["delta"] as? String { continuation?.yield(.outputTranscript(delta)) }
                case "response.audio.delta":
                    if let delta = event["delta"] as? String, let data = Data(base64Encoded: delta) {
                        continuation?.yield(.audio(data))
                    }
                case "response.done":
                    if qwenRestorePrompt {
                        qwenRestorePrompt = false
                        try await send(QwenProtocol.message("session.update", fields: ["session": ["instructions": qwenPrompt]]))
                    }
                    continuation?.yield(.turnComplete)
                case "error":
                    let code = ((event["error"] as? [String: Any])?["code"] as? String ?? "").lowercased()
                    if code.contains("quota") || code.contains("balance") {
                        throw GeminiLiveError.service(code: 429, status: "", message: "")
                    }
                    throw GeminiLiveError.invalidResponse
                default: break
                }
            }
        } catch {
            if task == socket, !Task.isCancelled { continuation?.finish(throwing: error) }
        }
    }

    private func openSocket() async throws {
        guard let apiKey, let configuration else { throw GeminiLiveError.disconnected }
        var components = URLComponents(url: GeminiLiveConfiguration.endpoint, resolvingAgainstBaseURL: false)!
        components.queryItems = [URLQueryItem(name: "key", value: apiKey)]
        guard let url = components.url else { throw GeminiLiveError.disconnected }

        let task = URLSession.shared.webSocketTask(with: url)
        socket = task
        task.resume()
        try await send(configuration.setupMessage(resumptionHandle: resumptionHandle))
        receiveTask = Task { [weak self] in
            await self?.receiveLoop(task: task)
        }
    }

    private func receiveLoop(task: URLSessionWebSocketTask) async {
        do {
            while !Task.isCancelled, task == socket {
                let message = try await task.receive()
                let data: Data
                switch message {
                case let .data(value): data = value
                case let .string(value): data = Data(value.utf8)
                @unknown default: throw GeminiLiveError.invalidResponse
                }
                try await handle(GeminiServerMessage.parse(data))
            }
        } catch is CancellationError {
            return
        } catch {
            let closeReason = task.closeReason.flatMap { String(data: $0, encoding: .utf8) } ?? ""
            let closeCode = Int(task.closeCode.rawValue)
            if closeCode != 0, closeCode != 1000, !closeReason.isEmpty {
                await recoverOrFinish(GeminiLiveError.service(code: closeCode, status: "WebSocket", message: closeReason))
            } else {
                await recoverOrFinish(error)
            }
        }
    }

    private func handle(_ message: GeminiServerMessage) async throws {
        if let error = message.serviceError { throw error }
        if let handle = message.resumptionHandle {
            resumptionHandle = handle
            reconnectAttempts = 0
        }
        if message.setupComplete {
            if !seededHistory, resumptionHandle == nil,
               let history = try configuration?.historyMessage() {
                try await send(history)
                seededHistory = true
            }
            ready = true
            continuation?.yield(.connected)
        }
        if message.interrupted { continuation?.yield(.interrupted) }
        if let text = message.inputTranscript, !text.isEmpty {
            continuation?.yield(.inputTranscript(text))
        }
        if let text = message.outputTranscript, !text.isEmpty {
            continuation?.yield(.outputTranscript(text))
        }
        for chunk in message.audioChunks { continuation?.yield(.audio(chunk)) }
        for call in message.toolCalls { continuation?.yield(.toolRequested(call)) }
        if message.turnComplete { continuation?.yield(.turnComplete) }
        if let delay = message.goAwayDelay, resumptionHandle != nil {
            Task { [weak self] in
                try? await Task.sleep(for: .seconds(delay))
                await self?.resumeSession()
            }
        }
    }

    private func resumeSession() async {
        guard !closed, resumptionHandle != nil else { return }
        continuation?.yield(.reconnecting)
        closeSocketOnly()
        do {
            try await openSocket()
        } catch {
            await recoverOrFinish(error)
        }
    }

    private func recoverOrFinish(_ error: Error) async {
        guard !closed else { return }
        if resumptionHandle != nil, reconnectAttempts < 2 {
            reconnectAttempts += 1
            continuation?.yield(.reconnecting)
            if reconnectAttempts > 1 { try? await Task.sleep(for: .seconds(1)) }
            closeSocketOnly()
            do {
                try await openSocket()
                return
            } catch {
                await recoverOrFinish(error)
                return
            }
        }
        continuation?.finish(throwing: error)
        continuation = nil
        closeSocketOnly()
    }

    private func send(_ data: Data) async throws {
        guard let socket else { throw GeminiLiveError.disconnected }
        guard let text = String(data: data, encoding: .utf8) else { throw GeminiLiveError.invalidResponse }
        try await socket.send(.string(text))
    }

    private func enqueueMedia(_ data: Data, limit: Int, kind: String) {
        guard ready, socket != nil, queuedMediaBytes < limit else {
            if kind == "audio" {
                droppedAudio += 1
                if droppedAudio.isMultiple(of: 25) {
                    continuation?.yield(.mediaDropped(kind, droppedAudio))
                }
            } else {
                droppedVideo += 1
                continuation?.yield(.mediaDropped(kind, droppedVideo))
            }
            return
        }
        mediaQueue.append(QueuedMedia(
            data: data,
            kind: kind,
            enqueuedAt: Date().timeIntervalSince1970
        ))
        queuedMediaBytes += data.count
        let itemCount = mediaQueue.count
        if kind == "audio" { enqueuedAudio += 1 }
        if kind == "audio", enqueuedAudio == 1 || enqueuedAudio.isMultiple(of: 100) {
            continuation?.yield(.mediaMetrics(
                "kolejka: typ=audio dodano=\(enqueuedAudio) elementy=\(itemCount) bajty=\(queuedMediaBytes)"
            ))
        }
        guard !drainingMedia else { return }
        drainingMedia = true
        let generation = mediaGeneration
        Task { [weak self] in await self?.drainMediaQueue(generation: generation) }
    }

    private func drainMediaQueue(generation: Int) async {
        while !closed, ready, generation == mediaGeneration, let item = mediaQueue.first {
            do {
                try await send(item.data)
            } catch {
                guard generation == mediaGeneration else { return }
                drainingMedia = false
                if configuration?.qwenWorkspace != nil { continuation?.finish(throwing: error); return }
                await recoverOrFinish(error)
                return
            }
            guard generation == mediaGeneration, !mediaQueue.isEmpty else { return }
            mediaQueue.removeFirst()
            queuedMediaBytes -= item.data.count
            let latencyMs = Int((Date().timeIntervalSince1970 - item.enqueuedAt) * 1_000)
            if item.kind == "audio" {
                if configuration?.qwenWorkspace != nil { qwenHasAudio = true }
                sentAudio += 1
                if sentAudio == 1 || sentAudio.isMultiple(of: 100) {
                    continuation?.yield(.mediaSent("audio", sentAudio))
                    continuation?.yield(.mediaMetrics(
                        "wysyłka: typ=audio liczba=\(sentAudio) opóźnienieMs=\(latencyMs) " +
                        "pozostało=\(mediaQueue.count) bajty=\(queuedMediaBytes)"
                    ))
                }
            } else {
                sentVideo += 1
                continuation?.yield(.mediaSent("wideo", sentVideo))
                continuation?.yield(.mediaMetrics(
                    "wysyłka: typ=wideo liczba=\(sentVideo) opóźnienieMs=\(latencyMs) " +
                    "pozostało=\(mediaQueue.count) bajty=\(queuedMediaBytes)"
                ))
            }
        }
        if generation == mediaGeneration { drainingMedia = false }
    }

    private func clearMediaQueue() {
        mediaGeneration += 1
        mediaQueue.removeAll(keepingCapacity: true)
        queuedMediaBytes = 0
        drainingMedia = false
    }

    private func closeSocketOnly() {
        ready = false
        clearMediaQueue()
        qwenTimeout?.cancel()
        receiveTask?.cancel()
        receiveTask = nil
        socket?.cancel(with: .goingAway, reason: nil)
        socket = nil
    }
}

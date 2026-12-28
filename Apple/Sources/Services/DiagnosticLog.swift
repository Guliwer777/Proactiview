import Foundation

/// Do dziennika trafiają wyłącznie kody zdarzeń i czas. Błędy z sieci mogą zawierać dane użytkownika.
enum DiagnosticEvent: String, Sendable {
    case appStart, gemini4Live, geminiLiveDuplex1, gptLive12
    case connectedMs, firstAudioAfterConnectMs, reconnecting, switchModel, automaticSwitch
    case callEnd, interrupted, phonePause, phoneResume, microphoneStreaming, microphoneOn, microphoneOff
    case cameraReady, cameraOff, cameraFront, cameraBack, screenOn, screenOff, audioDropped, videoDropped
    case keyError, apiError, quotaError, networkError, timeout, invalidResponse, disconnected
    case microphoneError, cameraError, screenError, audioError, historyError, otherError
    case voiceCatalog, voiceCacheHit, voiceCacheMiss, voiceFallback, voicePlayback, voiceError

    static func failure(_ error: Error) -> Self {
        if let network = error as? URLError { return network.code == .timedOut ? .timeout : .networkError }
        guard let live = error as? GeminiLiveError else { return .otherError }
        if live.isQuotaOrBillingError { return .quotaError }
        switch live {
        case .missingAPIKey: return .keyError
        case .service(let code, _, _), .openAiService(let code, _):
            return code == 401 || code == 403 ? .keyError : .apiError
        case .invalidResponse, .openAiInvalidResponse: return .invalidResponse
        case .disconnected, .openAiDisconnected: return .disconnected
        }
    }

    var timed: Bool { self == .connectedMs || self == .firstAudioAfterConnectMs }
}

/// Kolejka obsługuje także eksport, więc odczyt uwzględnia wszystkie wcześniejsze wpisy.
final class DiagnosticLog: @unchecked Sendable {
    static let directory = FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask)[0]
        .appendingPathComponent("Proactiview", isDirectory: true)
    static let shared = DiagnosticLog(file: directory.appendingPathComponent("events.log"))
    static let retention: TimeInterval = 24 * 60 * 60
    static let maxBytes = 1_000_000

    private let file: URL
    private let limit: Int
    private let queue = DispatchQueue(label: "pl.proactivelive.diagnostics", qos: .utility)
    private let formatter: ISO8601DateFormatter = {
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return formatter
    }()
    private var entries = [(date: Date, row: String)]()
    private var bytes = 0
    private var loaded = false

    init(file: URL, limit: Int = DiagnosticLog.maxBytes) {
        self.file = file
        self.limit = limit
    }

    func record(_ event: DiagnosticEvent, elapsed: TimeInterval = 0, at date: Date = Date()) {
        queue.async {
            do {
                if event == .appStart {
                    // Dawne dzienniki deweloperskie były oddzielnymi, nieograniczonymi plikami.
                    let directory = self.file.deletingLastPathComponent()
                    try? FileManager.default.removeItem(at: directory.appendingPathComponent("voice-preview-diagnostic.log"))
                    try? FileManager.default.removeItem(at: directory.appendingPathComponent("Proactiview.txt"))
                    try? FileManager.default.removeItem(at: directory.deletingLastPathComponent()
                        .appendingPathComponent("proactiview-audio-diagnostic.log"))
                }
                let milliseconds = Int(min(max(elapsed, 0), Self.retention) * 1_000)
                try self.update(event, milliseconds, at: date)
            } catch {
                self.loaded = false
            }
        }
    }

    func report(at date: Date = Date()) async throws -> Data {
        try await withCheckedThrowingContinuation { continuation in
            queue.async {
                do {
                    try self.update(nil, 0, at: date)
                    continuation.resume(returning: self.data())
                } catch {
                    self.loaded = false
                    continuation.resume(throwing: error)
                }
            }
        }
    }

    private func data() -> Data {
        Data(entries.lazy.map(\.row).joined().utf8)
    }

    private func line(_ date: Date, _ event: DiagnosticEvent, _ duration: Int) -> String {
        formatter.string(from: date) + " " + event.rawValue + (event.timed ? " \(duration)" : "") + "\n"
    }

    private func load(at now: Date) throws {
        entries.removeAll(keepingCapacity: true)
        bytes = 0
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        if FileManager.default.fileExists(atPath: file.path) {
            let input = try Data(contentsOf: file, options: .mappedIfSafe)
            for raw in String(decoding: input.suffix(limit), as: UTF8.self).split(separator: "\n") {
                let fields = raw.split(separator: " ")
                guard fields.count == 2 || fields.count == 3,
                      let date = formatter.date(from: String(fields[0])),
                      date <= now, now.timeIntervalSince(date) < Self.retention,
                      let event = DiagnosticEvent(rawValue: String(fields[1])) else { continue }
                let duration = fields.count == 3 ? Int(fields[2]) ?? -1 : 0
                guard (0...86_400_000).contains(duration) else { continue }
                let row = line(date, event, duration)
                guard row.dropLast() == raw else { continue }
                entries.append((date, row))
                bytes += row.utf8.count
            }
        }
        loaded = true
    }

    private func update(_ event: DiagnosticEvent?, _ milliseconds: Int, at now: Date) throws {
        var rewrite = !loaded || (entries.last?.date ?? .distantPast) > now
        if rewrite { try load(at: now) }
        let row = event.map { line(now, $0, milliseconds) }
        if let row {
            entries.append((now, row))
            bytes += row.utf8.count
        }
        var expired = 0
        for item in entries {
            guard bytes > limit || now.timeIntervalSince(item.date) >= Self.retention else { break }
            bytes -= item.row.utf8.count
            expired += 1
        }
        if expired > 0 {
            entries.removeFirst(expired)
            rewrite = true
        }
        if rewrite || !FileManager.default.fileExists(atPath: file.path) {
            try data().write(to: file, options: [.atomic, .completeFileProtectionUntilFirstUserAuthentication])
        } else if let row {
            let output = try FileHandle(forWritingTo: file)
            defer { try? output.close() }
            try output.seekToEnd()
            try output.write(contentsOf: Data(row.utf8))
        }
    }
}

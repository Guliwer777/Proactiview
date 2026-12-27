using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using System.Text.RegularExpressions;

namespace Proactiview;

internal sealed class QwenLive(string key, string workspace, string instruction, TranscriptLine[] history, bool search, string? voice = null) : ILiveSession
{
    private sealed record Catalog(string[] Voices, string[] Languages);
    private static readonly Catalog Available = ReadCatalog();
    internal static IReadOnlyList<string> Voices => Available.Voices;
    internal static bool Supports(string language) => Available.Languages.Contains(language.Split('-')[0]);

    private static Catalog ReadCatalog()
    {
        using var stream = typeof(QwenLive).Assembly.GetManifestResourceStream("Proactiview.Resources.QwenVoices.json")!;
        return JsonSerializer.Deserialize<Catalog>(stream, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })!;
    }

    internal static string Voice(string? id) => id != null && Voices.Contains(id) ? id : "Tina";
    internal const string Name = "Qwen Omni (Alibaba)";
    internal static bool ValidWorkspace(string? id) =>
        id != null && Regex.IsMatch(id, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\z");

    public event Action? Ready;
    public event Action? Reconnecting { add { } remove { } }
    public event Action<int>? FirstAudioSent;
    public event Action<int>? FirstVideoSent;
    public event Action<byte[]>? Audio;
    public event Action<bool, string>? Transcript;
    public event Action? Interrupted;
    public event Action? TurnComplete;
    public Func<bool, string?, bool, CancellationToken, Task<object>>? CaptureRequested { get; set; }

    private record Packet(object Data, int Audio = 0, int Video = 0);
    private readonly Channel<Packet> outgoing = Channel.CreateBounded<Packet>(32);
    private int microphone = 1, camera = 1;
    private volatile bool ready, hasAudio;
    private long lastFrame;
    private bool pendingText, restorePrompt;
    private string prompt = "";

    internal static async Task<byte[]> SampleAsync(string key, string workspace, string voice, string text, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(20));
        using var pcm = new System.IO.MemoryStream();
        var session = new QwenLive(key, workspace, "Read the following sentence exactly once in its original language. Do not translate it or add any words: " + text, [], false, voice);
        session.Ready += () => session.outgoing.Writer.TryWrite(new(new { type = "response.create" }));
        session.Audio += bytes => pcm.Write(bytes);
        session.TurnComplete += lifetime.Cancel;
        await session.RunAsync(lifetime.Token);
        token.ThrowIfCancellationRequested();
        return PreviewWave.FromPcm(pcm.ToArray());
    }

    public int ReplaceMicrophone() => Interlocked.Increment(ref microphone);
    public int ReplaceCamera() => Interlocked.Increment(ref camera);
    public (int Microphone, int Camera) PauseInputs() => (ReplaceMicrophone(), ReplaceCamera());

    public void SendAudio(int device, ReadOnlySpan<byte> pcm)
    {
        if (ready && device == microphone)
            outgoing.Writer.TryWrite(new(new { type = "input_audio_buffer.append", audio = Convert.ToBase64String(pcm) }, Audio: device));
    }

    public void SendVideo(int device, ReadOnlySpan<byte> jpeg)
    {
        var now = Environment.TickCount64;
        if (!ready || !hasAudio || device != camera || jpeg.Length > 190000 || now - lastFrame < 1000) return;
        if (outgoing.Writer.TryWrite(new(new { type = "input_image_buffer.append", image = Convert.ToBase64String(jpeg) }, Video: device)))
            lastFrame = now;
    }

    public Task<bool> SendTextAsync(string message)
    {
        if (!ready || pendingText || restorePrompt) return Task.FromResult(false);
        pendingText = outgoing.Writer.TryWrite(new(new { type = "session.update", session = new
        {
            instructions = prompt + "\nRespond once to this user message:\n" + message
        }}));
        return Task.FromResult(pendingText);
    }

    public async Task<string> RunAsync(CancellationToken cancellation)
    {
        if (!ValidWorkspace(workspace)) return "call_api_error";
        using var socket = new ClientWebSocket();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        lifetime.CancelAfter(TimeSpan.FromSeconds(25));
        socket.Options.SetRequestHeader("Authorization", "Bearer " + key);
        var endpoint = new Uri($"wss://{workspace}.ap-southeast-1.maas.aliyuncs.com/api-ws/v1/realtime?model=qwen3.8-omni-flash-realtime");
        try
        {
            await socket.ConnectAsync(endpoint, lifetime.Token);
            prompt = instruction + "\n" + string.Join("\n", history.TakeLast(30).Select(line =>
                (line.Gemini ? "Assistant: " : "User: ") + line.Text));
            var sender = SendAsync(socket, lifetime.Token);
            var receiver = ReceiveAsync(socket, lifetime);
            var completed = await Task.WhenAny(sender, receiver);
            await completed;
            return completed == receiver ? await receiver : "call_network_error";
        }
        catch (OperationCanceledException) { return cancellation.IsCancellationRequested ? "call_ended" : "call_timeout"; }
        catch (WebSocketException) { return "call_network_error"; }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or ArgumentException)
        {
            return "call_api_error";
        }
        finally
        {
            ready = false;
            lifetime.Cancel();
            outgoing.Writer.TryComplete();
        }
    }

    private async Task SendAsync(ClientWebSocket socket, CancellationToken token)
    {
        await foreach (var packet in outgoing.Reader.ReadAllAsync(token))
        {
            if (packet.Audio != 0 && packet.Audio != microphone || packet.Video != 0 && packet.Video != camera) continue;
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(packet.Data), WebSocketMessageType.Text, true, token);
            if (packet.Audio != 0)
            {
                hasAudio = true;
                FirstAudioSent?.Invoke(packet.Audio);
            }
            if (packet.Video != 0) FirstVideoSent?.Invoke(packet.Video);
        }
    }

    private async Task<string> ReceiveAsync(ClientWebSocket socket, CancellationTokenSource lifetime)
    {
        var buffer = new byte[16384];
        using var stream = new System.IO.MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), lifetime.Token);
            if (result.MessageType == WebSocketMessageType.Close) return "call_closed";
            stream.Write(buffer, 0, result.Count);
            if (stream.Length > 8 * 1024 * 1024) return "call_api_error";
            if (!result.EndOfMessage) continue;
            using var doc = JsonDocument.Parse(stream.GetBuffer().AsMemory(0, (int)stream.Length));
            stream.SetLength(0);
            var root = doc.RootElement;
            string Field(string name) => root.TryGetProperty(name, out var item) ? item.GetString() ?? "" : "";
            switch (Field("type"))
            {
                case "session.created":
                    await outgoing.Writer.WriteAsync(new(new
                    {
                        type = "session.update",
                        session = new
                        {
                            modalities = new[] { "text", "audio" }, instructions = prompt, enable_search = search,
                            turn_detection = new { type = "semantic_vad" },
                            input_audio_transcription = new { model = "qwen3-asr-flash-realtime" },
                            audio = new
                            {
                                input = new { format = new { type = "pcm", sample_rate = 16000 } },
                                output = new { voice = Voice(voice), format = new { type = "pcm", sample_rate = 24000 } }
                            }
                        }
                    }), lifetime.Token);
                    break;
                case "session.updated":
                    if (!ready)
                    {
                        ready = true;
                        lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
                        Ready?.Invoke();
                    }
                    else if (pendingText)
                    {
                        pendingText = false;
                        restorePrompt = true;
                        await outgoing.Writer.WriteAsync(new(new { type = "response.create" }), lifetime.Token);
                    }
                    break;
                case "input_audio_buffer.speech_started": Interrupted?.Invoke(); break;
                case "conversation.item.input_audio_transcription.completed": Transcript?.Invoke(false, Field("transcript")); break;
                case "response.audio_transcript.delta": Transcript?.Invoke(true, Field("delta")); break;
                case "response.audio.delta": Audio?.Invoke(Convert.FromBase64String(Field("delta"))); break;
                case "response.done":
                    if (restorePrompt)
                    {
                        restorePrompt = false;
                        await outgoing.Writer.WriteAsync(new(new { type = "session.update", session = new { instructions = prompt } }), lifetime.Token);
                    }
                    TurnComplete?.Invoke();
                    break;
                case "error":
                    var error = root.ToString().ToLowerInvariant();
                    return error.Contains("quota") || error.Contains("balance") ? "call_quota_error" : "call_api_error";
            }
        }
    }
}

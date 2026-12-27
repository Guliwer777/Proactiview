using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace Proactiview;

internal sealed class DuplexLive(string key, string instruction, TranscriptLine[] history, bool search, string? voice = null) : ILiveSession
{
    internal const string Name = "Gemini Live Duplex 1";
    private static readonly Uri Endpoint = new("wss://generativelanguage.googleapis.com/v1beta/interactions/live");

    public event Action? Ready;
    public event Action? Reconnecting { add { } remove { } }
    public event Action<int>? FirstAudioSent;
    public event Action<int>? FirstVideoSent;
    public event Action<byte[]>? Audio;
    public event Action<bool, string>? Transcript;
    public event Action? Interrupted { add { } remove { } }
    public event Action? TurnComplete;
    public Func<bool, string?, bool, CancellationToken, Task<object>>? CaptureRequested { get; set; }

    private record Packet(object Data, int Audio = 0, int Video = 0);
    private readonly Channel<Packet> outgoing = Channel.CreateBounded<Packet>(32);
    private int microphone = 1, camera = 1;
    private volatile bool ready;
    private long lastFrame, lastAudio;

    private object Setup()
    {
        var gemini = new GeminiLive(key, instruction, "", history, allowGoogleSearch: false);
        var setup = JsonSerializer.SerializeToElement(gemini.Setup(null, false)).GetProperty("setup");
        var tools = new List<object>();
        foreach (var declaration in setup.GetProperty("tools")[0].GetProperty("functionDeclarations").EnumerateArray())
        {
            var tool = System.Text.Json.Nodes.JsonNode.Parse(declaration.GetRawText())!.AsObject();
            tool.Remove("behavior");
            tool["type"] = "function";
            if (tool["parameters"] is { } schema)
                tool["parameters"] = System.Text.Json.Nodes.JsonNode.Parse(schema.ToJsonString()
                    .Replace("STRING", "string").Replace("BOOLEAN", "boolean").Replace("OBJECT", "object"));
            tools.Add(tool);
        }
        if (search) tools.Add(new { type = "google_search" });
        var config = new Dictionary<string, object> { ["thinking_level"] = "low" };
        if (!string.IsNullOrEmpty(voice)) config["speech_config"] = new[] { new { voice } };
        return new
        {
            event_type = "interaction.create", model = "gemini-live-duplex-1", store = false,
            system_instruction = setup.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString(),
            generation_config = config, tools
        };
    }

    private async Task KeepAliveAsync(CancellationToken token)
    {
        var silence = Convert.ToBase64String(new byte[6400]);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        while (await timer.WaitForNextTickAsync(token))
            if (ready && Environment.TickCount64 - Interlocked.Read(ref lastAudio) >= 150)
                outgoing.Writer.TryWrite(new(new { event_type = "input.audio.append", data = silence }));
    }

    public int ReplaceMicrophone() => Interlocked.Increment(ref microphone);
    public int ReplaceCamera() => Interlocked.Increment(ref camera);
    public (int Microphone, int Camera) PauseInputs() => (ReplaceMicrophone(), ReplaceCamera());

    public void SendAudio(int device, ReadOnlySpan<byte> pcm)
    {
        if (ready && device == microphone)
            outgoing.Writer.TryWrite(new(new { event_type = "input.audio.append", data = Convert.ToBase64String(pcm) }, Audio: device));
    }

    public void SendVideo(int device, ReadOnlySpan<byte> jpeg)
    {
        var now = Environment.TickCount64;
        if (!ready || device != camera || jpeg.Length > 190000 || now - lastFrame < 1000) return;
        if (outgoing.Writer.TryWrite(new(new { event_type = "input.video.append", mime_type = "image/jpeg", data = Convert.ToBase64String(jpeg) }, Video: device)))
            lastFrame = now;
    }

    public Task<bool> SendTextAsync(string message) => Task.FromResult(false);

    public async Task<string> RunAsync(CancellationToken cancellation)
    {
        using var socket = new ClientWebSocket();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        lifetime.CancelAfter(TimeSpan.FromSeconds(25));
        socket.Options.SetRequestHeader("x-goog-api-key", key);
        try
        {
            await socket.ConnectAsync(Endpoint, lifetime.Token);
            await outgoing.Writer.WriteAsync(new(Setup()), lifetime.Token);
            var keepAlive = KeepAliveAsync(lifetime.Token);
            var sender = SendAsync(socket, lifetime.Token);
            var receiver = ReceiveAsync(socket, lifetime);
            var completed = await Task.WhenAny(sender, receiver, keepAlive);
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
            if (socket.State == WebSocketState.Open)
            {
                using var deadline = new CancellationTokenSource(1000);
                try
                {
                    await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { event_type = "interaction.complete" }),
                        WebSocketMessageType.Text, true, deadline.Token);
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", deadline.Token);
                }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or InvalidOperationException) { }
            }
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
                Interlocked.Exchange(ref lastAudio, Environment.TickCount64);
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
            switch (Field("event_type"))
            {
                case "interaction.created":
                case "interaction.connected":
                    if (ready) break;
                    ready = true;
                    lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
                    Ready?.Invoke();
                    break;
                case "output.transcript.delta":
                    if (Field("transcription_type") != "interim")
                        Transcript?.Invoke(Field("source") == "model", Field("text"));
                    break;
                case "output.transcript.stop": TurnComplete?.Invoke(); break;
                case "output.audio.append": Audio?.Invoke(Convert.FromBase64String(Field("data"))); break;
                case "interaction.completed":
                case "interaction.cancelled": return "call_ended";
                case "interaction.requires_reconnection": return "call_network_error";
                case "function_call":
                    var name = Field("name");
                    var allowed = name == "end_call" && microphone > 1;
                    object payload = new { error = "Unavailable" };
                    if (allowed) payload = new { ended = true };
                    else if (name is "take_photo" or "take_screenshot" && CaptureRequested is { } capture)
                    {
                        root.TryGetProperty("arguments", out var args);
                        var title = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("name", out var label)
                            && label.ValueKind == JsonValueKind.String ? label.GetString() : null;
                        var named = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("userNamed", out var flag)
                            && flag.ValueKind == JsonValueKind.True;
                        payload = await capture(name == "take_screenshot", title, named, lifetime.Token);
                    }
                    await outgoing.Writer.WriteAsync(new(new
                    {
                        event_type = "function_result", call_id = Field("call_id"), name, result = payload,
                        is_error = JsonSerializer.SerializeToElement(payload).TryGetProperty("error", out _)
                    }), lifetime.Token);
                    if (allowed) return "call_ended";
                    break;
                case "error":
                    var error = root.ToString().ToLowerInvariant();
                    return error.Contains("quota") || error.Contains("balance") ? "call_quota_error" : "call_api_error";
            }
        }
    }
}

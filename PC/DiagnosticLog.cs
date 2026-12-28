using System.Globalization;
using System.IO;

namespace Proactiview;

// Zdarzenie i czas trwania są jedynymi danymi, które można przekazać z rozmowy.
internal enum DiagnosticEvent
{
    AppStarted, StorageError, MissingKey, Gemini4Live, GeminiLiveDuplex1, GptLive12,
    Connected, Reconnecting, MicrophoneSent, CameraSent, ScreenSent, FirstAudioAfterConnect,
    MicrophoneOn, MicrophoneOff, CameraOn, ScreenOn, VideoOff, Paused, Resumed,
    MicrophoneError, CameraError, ScreenError, AudioError, PhotoError, HistoryError,
    SwitchModel, AutomaticSwitch, Ended, Disconnected, Timeout, NetworkError,
    QuotaError, ApiError, RuntimeMissing, OtherError, Interrupted, VoicePlayback, VoiceError
}

internal sealed class DiagnosticLog(string directory, TimeProvider? clock = null)
{
    internal const int MaximumBytes = 1_000_000;
    private const string Timestamp = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
    private readonly string journal = Path.Combine(directory, "events.log");
    private readonly string attachment = Path.Combine(directory, "Proactiview.txt");
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly Lock gate = new();
    private Task tail = Task.CompletedTask;
    private readonly Queue<(DateTimeOffset At, string Line)> entries = new();
    private int bytes;
    private bool loaded;
    private DateTimeOffset latest;

    public void Record(DiagnosticEvent kind, TimeSpan? elapsed = null)
    {
        if (!Enum.IsDefined(kind)) return;
        int? duration = elapsed is { } span ? (int)Math.Clamp(span.TotalMilliseconds, 0, 86_400_000) : null;
        _ = Enqueue(at =>
        {
            if (kind == DiagnosticEvent.AppStarted) DeleteAttachment();
            Update(at, kind, duration);
        });
    }

    public async Task<string> PrepareReportAsync()
    {
        // Migawka czeka na wcześniejsze zapisy i nie zawiera surowych danych z dysku.
        if (!await Enqueue(now =>
        {
            Update(now, null, null);
            File.WriteAllText(attachment, string.Concat(entries.Select(item => item.Line)));
        }).ConfigureAwait(false)) throw new IOException();
        return attachment;
    }

    public void DeleteAttachment()
    {
        if (!Path.IsPathFullyQualified(directory)) return;
        try { File.Delete(attachment); }
        catch (Exception ex) when (LocalStore.IsStorageError(ex)) { }
    }

    public Task FlushAsync()
    {
        lock (gate) return tail;
    }

    private Task<bool> Enqueue(Action<DateTimeOffset> action)
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            var next = tail.ContinueWith(_ =>
            {
                try { action(now); return true; }
                catch (Exception ex) when (LocalStore.IsStorageError(ex))
                {
                    loaded = false;
                    return false;
                }
            }, TaskScheduler.Default);
            tail = next;
            return next;
        }
    }

    private void Update(DateTimeOffset now, DiagnosticEvent? kind, int? duration)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new IOException();
        var cutoff = now.AddHours(-24);
        if (now < latest) loaded = false;
        var compact = !loaded;
        if (!loaded)
        {
            Directory.CreateDirectory(directory);
            entries.Clear();
            bytes = 0;
            latest = default;
            if (File.Exists(journal)) Load(cutoff, now);
            loaded = true;
        }
        var line = kind.HasValue ? Add(now, kind.Value, duration) : null;
        while (entries.TryPeek(out var item) && (item.At <= cutoff || bytes > MaximumBytes))
        {
            bytes -= entries.Dequeue().Line.Length;
            compact = true;
        }
        if (compact)
        {
            var temporary = journal + ".tmp";
            try
            {
                File.WriteAllText(temporary, string.Concat(entries.Select(entry => entry.Line)));
                File.Move(temporary, journal, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        else if (line != null) File.AppendAllText(journal, line);
    }

    private void Load(DateTimeOffset cutoff, DateTimeOffset now)
    {
        using var stream = File.OpenRead(journal);
        var overflow = stream.Length > MaximumBytes;
        if (overflow) stream.Seek(-MaximumBytes - 1, SeekOrigin.End);
        using var reader = new StreamReader(stream);
        if (overflow) reader.ReadLine();
        while (reader.ReadLine() is { } raw)
        {
            var parts = raw.Split(' ');
            if (parts.Length is < 2 or > 3
                || !DateTimeOffset.TryParseExact(parts[0], Timestamp, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var at) || at <= cutoff || at > now || at < latest
                || !Enum.TryParse<DiagnosticEvent>(parts[1], out var kind)
                || !Enum.IsDefined(kind) || parts[1] != kind.ToString()) continue;
            int? duration = null;
            if (parts.Length == 3)
            {
                if (!parts[2].EndsWith("ms", StringComparison.Ordinal)
                    || !int.TryParse(parts[2].AsSpan(0, parts[2].Length - 2), NumberStyles.None,
                        CultureInfo.InvariantCulture, out var value) || value > 86_400_000) continue;
                duration = value;
            }
            Add(at, kind, duration);
        }
    }

    private string Add(DateTimeOffset at, DiagnosticEvent kind, int? duration)
    {
        // Wszystkie dozwolone znaki są jednobajtowe w UTF-8. Nie zapisujemy BOM.
        var ms = duration?.ToString(CultureInfo.InvariantCulture);
        var line = at.ToString(Timestamp, CultureInfo.InvariantCulture) + " " + kind
            + (ms == null ? "" : " " + ms + "ms") + "\r\n";
        entries.Enqueue((at, line));
        latest = at;
        bytes += line.Length;
        return line;
    }
}

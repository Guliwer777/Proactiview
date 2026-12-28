using System.IO;
using System.Runtime.InteropServices;
using Xunit;

namespace Proactiview.Tests;

public sealed class DiagnosticTests : IDisposable
{
    private readonly string root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory,
        "test-" + Guid.NewGuid().ToString("N"))).FullName;

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task RestartAndExportDropExpiredAndUnknownRecords()
    {
        var clock = new Clock();
        var first = new DiagnosticLog(root, clock);
        first.Record(DiagnosticEvent.AppStarted);
        clock.Now = clock.Now.AddHours(1);
        first.Record(DiagnosticEvent.Connected, TimeSpan.FromMilliseconds(123));
        await first.FlushAsync();
        var journal = Path.Combine(root, "events.log");
        File.AppendAllText(journal, "2026-12-01T11:00:00.000Z Connected DANE_TESTOWE\r\n" +
            "2026-12-01T11:00:00.000Z DANE_TESTOWE\r\n" +
            "2026-12-03T11:00:00.000Z QuotaError\r\n");
        clock.Now = clock.Now.AddHours(23);
        var next = new DiagnosticLog(root, clock);
        next.Record(DiagnosticEvent.Gemini4Live);
        next.Record((DiagnosticEvent)999);
        var path = await next.PrepareReportAsync();
        Assert.Equal("2026-12-01T11:00:00.000Z Connected 123ms\r\n2026-12-02T10:00:00.000Z Gemini4Live\r\n",
            File.ReadAllText(path));
        Assert.Equal(File.ReadAllText(journal), File.ReadAllText(path));
        clock.Now = clock.Now.AddHours(1);
        await next.PrepareReportAsync();
        Assert.Single(File.ReadAllLines(path));
        Assert.Equal(File.ReadAllText(journal), File.ReadAllText(path));
        next.DeleteAttachment();
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task EarlierClockAndExpiredDataDoNotLeakIntoNewReports()
    {
        var clock = new Clock();
        var log = new DiagnosticLog(root, clock);
        log.Record(DiagnosticEvent.NetworkError);
        clock.Now = clock.Now.AddHours(-2);
        log.Record(DiagnosticEvent.MicrophoneError);
        var path = await log.PrepareReportAsync();
        Assert.EndsWith("MicrophoneError", Assert.Single(File.ReadAllLines(path)));
        clock.Now = clock.Now.AddHours(24);
        await log.PrepareReportAsync();
        Assert.Empty(File.ReadAllText(path));
        Assert.Empty(File.ReadAllText(Path.Combine(root, "events.log")));
    }

    [Fact]
    public async Task SizeLimitKeepsCompleteNewestEntriesAcrossRestart()
    {
        const string row = "2026-12-01T09:00:00.000Z Connected 10ms\r\n";
        var file = Path.Combine(root, "events.log");
        File.WriteAllText(file, string.Concat(Enumerable.Repeat(row, DiagnosticLog.MaximumBytes / row.Length + 100)));
        var log = new DiagnosticLog(root, new Clock());
        log.Record(DiagnosticEvent.FirstAudioAfterConnect, TimeSpan.FromMilliseconds(555));
        var path = await log.PrepareReportAsync();
        var lines = File.ReadAllLines(path);
        Assert.InRange(new FileInfo(path).Length, DiagnosticLog.MaximumBytes - row.Length, DiagnosticLog.MaximumBytes);
        Assert.Equal("2026-12-01T10:00:00.000Z FirstAudioAfterConnect 555ms", lines[^1]);
        Assert.All(lines[..^1], line => Assert.Equal(row.TrimEnd(), line));
        Assert.Equal(File.ReadAllText(path), File.ReadAllText(file));
    }

    [Fact]
    public async Task ExportWaitsForWritesAndKeepsAStableCopy()
    {
        var log = new DiagnosticLog(root);
        Parallel.For(0, 100, _ => log.Record(DiagnosticEvent.CameraSent));
        var path = await log.PrepareReportAsync();
        log.Record(DiagnosticEvent.ScreenSent);
        await log.FlushAsync();
        Assert.Equal(100, File.ReadAllLines(path).Length);
        Assert.Equal(101, File.ReadAllLines(Path.Combine(root, "events.log")).Length);
    }

    [Fact]
    public async Task FailureToSaveDoesNotInterruptTheCallAndExportFailsExplicitly()
    {
        var path = Path.Combine(root, "events.log");
        File.WriteAllText(path, "");
        var log = new DiagnosticLog(path);
        log.Record(DiagnosticEvent.Connected);
        await log.FlushAsync();
        await Assert.ThrowsAsync<IOException>(() => log.PrepareReportAsync());
    }

    [Theory]
    [InlineData(0U, true)]
    [InlineData(1U, true)]
    [InlineData(2U, false)]
    public void ComposeOpensOneEditableMessageAndTreatsCancellationAsNormal(uint code, bool normal)
    {
        const string address = "test@example.invalid";
        const string subject = "Proactiview · Windows · 1.0.0 (1)";
        const string body = "Opis błędu";
        var path = Path.Combine(root, "załącznik.txt");
        var requests = 0;
        uint Simulate(nuint session, nint owner, in ReportMail.Message message, uint flags, uint reserved)
        {
            requests++;
            Assert.Equal(8u, flags & 8u);
            Assert.Equal(0u, flags & 4u);
            Assert.Equal(1u, message.RecipientCount);
            Assert.Equal(1u, message.AttachmentCount);
            Assert.Equal(subject, message.Subject);
            Assert.Equal(body, message.Body);
            var recipient = Marshal.PtrToStructure<ReportMail.Recipient>(message.Recipients);
            Assert.Equal(1u, recipient.RecipientClass);
            Assert.Equal("SMTP:" + address, recipient.Address);
            var file = Marshal.PtrToStructure<ReportMail.Attachment>(message.Attachments);
            Assert.Equal(path, file.Path);
            Assert.Equal("załącznik.txt", file.Name);
            return code;
        }
        Assert.Equal(normal, ReportMail.Compose(0, address, subject, body, path, Simulate));
        Assert.Equal(1, requests);
    }

    [Fact]
    public void NoHistorySurvivesSwitchAndCannotReachTheBackup()
    {
        var store = new LocalStore(root);
        var transient = Conversation.New(keepHistory: false);
        transient.Transcript.Add(new TranscriptLine(false, "POMIŃ_TEST"));
        var switched = transient with { Transcript = [.. transient.Transcript] };
        Assert.False(switched.KeepHistory);
        store.SaveConversation(switched);
        Assert.False(store.HasLocalData);
        var saved = Conversation.New();
        store.SaveConversations([saved, switched]);
        var backup = Path.Combine(root, "export.json");
        store.Export(backup, includeApiKey: false);
        Assert.DoesNotContain("POMIŃ_TEST", File.ReadAllText(backup));
        Assert.Equal(saved.Id, Assert.Single(new LocalStore(root).ReadConversations()).Id);
    }

    public void Dispose()
    {
        foreach (var name in new[] { "events.log", "Proactiview.txt", "settings.json", "export.json" })
            File.Delete(Path.Combine(root, name));
        Directory.Delete(root);
    }
}

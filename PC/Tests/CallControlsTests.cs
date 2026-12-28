using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Xunit;

namespace Proactiview.Tests;

public sealed class CallControlsTests
{
    // Testujemy drzewo WPF w pamięci, bez Show, uruchamiania rozmowy lub edytora poczty.
    [Fact]
    public Task AccessibleActionsAndPrivateSessionOnAllModels()
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { CheckControls(); result.SetResult(); }
            catch (Exception ex) { result.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    private static void CheckControls()
    {
        var folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory,
            "controls-" + Guid.NewGuid().ToString("N"))).FullName;
        var store = new LocalStore(folder);
        var settings = new Settings { Language = "pl", ApiKey = "test", WelcomeCompleted = true };
        store.SaveSettings(settings);
        var window = new MainWindow(false, store);
        try
        {
            var strings = new Strings("pl");
            var panel = Assert.IsType<DockPanel>(window.Content);
            var page = Assert.IsType<ContentControl>(panel.Children[panel.Children.Count - 1]);
            Button Find(string key) => Assert.IsType<StackPanel>(Assert.IsType<ScrollViewer>(page.Content).Content)
                .Children.OfType<Button>().Single(button => AutomationProperties.GetName(button) == strings[key]);
            var start = Find("start_call");
            var item = Assert.IsType<MenuItem>(Assert.Single(start.ContextMenu.Items.Cast<object>()));
            Assert.Equal("Rozpocznij rozmowę bez zapisywania", item.Header);
            Assert.Contains("Shift+F10", AutomationProperties.GetHelpText(start));
            Find("help").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var report = new ButtonAutomationPeer(Find("help_report_problem"));
            Assert.Equal(AutomationControlType.Button, report.GetAutomationControlType());
            Assert.Equal("Zgłoś problem", report.GetName());
            Assert.Equal(strings["help_report_hint"], report.GetHelpText());

            var conversation = Conversation.New(keepHistory: false);
            using var output = new CallOutput();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var showCall = typeof(MainWindow).GetMethod("ShowCall", flags)!;
            var transcript = typeof(LiveCall).GetMethod("SetTranscript", flags)!;
            foreach (var provider in new[] { "gemini", "openai", "duplex" })
            {
                var call = new LiveCall(Dispatcher.CurrentDispatcher, store, settings with { WindowsLiveProvider = provider },
                    output, "test", "", conversation, 0);
                showCall.Invoke(window, [call, false, false, 1, provider != "gemini"]);
                var grid = Assert.IsType<Grid>(page.Content);
                var label = Assert.IsType<TextBlock>(Assert.IsType<StackPanel>(grid.Children[0]).Children[0]);
                Assert.True(label.Focusable && KeyboardNavigation.GetIsTabStop(label));
                var name = provider switch { "openai" => OpenAiLiveProtocol.Name, "duplex" => DuplexLive.Name, _ => "Gemini 4 Live" };
                Assert.Equal($"Rozmawiasz z {name}.", new TextBlockAutomationPeer(label).GetName());
                transcript.Invoke(call, [false, "TEST_PRYWATNY"]);
                conversation = call.Conversation;
                Assert.False(conversation.KeepHistory);
                call.End();
                Assert.Empty(store.ReadConversations());
            }
            Assert.Equal(3, conversation.Transcript.Count);
            Assert.DoesNotContain("TEST_PRYWATNY", File.ReadAllText(Path.Combine(folder, "settings.json")));
        }
        finally
        {
            window.Close();
            var diagnostics = Path.Combine(folder, "Diagnostics");
            File.Delete(Path.Combine(folder, "settings.json"));
            File.Delete(Path.Combine(diagnostics, "events.log"));
            Directory.Delete(diagnostics);
            Directory.Delete(folder);
        }
    }
}

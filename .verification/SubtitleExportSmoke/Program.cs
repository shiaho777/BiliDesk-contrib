using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using BiliDesk;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.Views;

internal static class Program
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

    [STAThread]
    private static int Main()
    {
        var app = new App();
        app.InitializeComponent();
        _ = app.Dispatcher.InvokeAsync(async () =>
        {
            var exitCode = 0;
            try { await VerifyAsync(); }
            catch (Exception ex) { Console.Error.WriteLine(ex); exitCode = 1; }
            finally { app.Shutdown(exitCode); }
        }, DispatcherPriority.ApplicationIdle);
        return app.Run();
    }

    private static async Task VerifyAsync()
    {
        var handler = new TrackHandler();
        using var http = new HttpClient(handler);
        typeof(ApiClient).GetField("_http", Instance)!.SetValue(Svc.Api, http);
        Svc.Toast.Shown += message => Console.WriteLine("Player: " + message);

        var player = new PlayerWindow();
        var button = Get<Button>(player, "BtnSubtitleExport");
        Check(!button.IsEnabled, "Disable export before a track is selected.");
        var generation = Get<int>(player, "_loadGen");
        var old = SelectAsync(player, "zh-Hans", "slow", generation);
        Check(handler.SlowStarted && !button.IsEnabled, "Disable export while cues are loading.");
        await SelectAsync(player, "ai-en", "fast", generation);
        Check(Get<string>(player, "_subtitleLan") == "ai-en" && button.IsEnabled,
            "Enable export for the latest completed track.");
        handler.ReleaseSlow();
        await old;
        Check(Get<string>(player, "_subtitleLan") == "ai-en" &&
              Get<List<SubtitleCue>>(player, "_subtitleCues").Single().Content == "中文\nLatest",
            "Discard the late response from the old selection.");

        Set(player, "_videoTitle", "BiliDesk 1.9");
        Set(player, "_currentCid", 102L);
        Set(player, "_pages", new List<VideoPage> { new() { Page = 1, Cid = 101 }, new() { Page = 2, Cid = 102 } });
        Set(player, "_subtitleDelayMs", 900L);
        var owner = new WindowInteropHelper(player).EnsureHandle();
        Check(owner != IntPtr.Zero, "Create the native player owner.");
        Console.WriteLine("PASS: WPF availability and out-of-order track responses.");

        var folder = Directory.CreateTempSubdirectory("subtitle-export-");
        try
        {
            AppPaths.SetDownloadDir(folder.FullName);
            var srt = await ExportAsync(player, button, folder.FullName, plainText: false);
            Check(File.ReadAllBytes(srt).SequenceEqual(Encoding.UTF8.GetBytes(
                "1\r\n00:00:00,125 --> 00:00:02,500\r\n中文\r\nLatest\r\n\r\n")),
                "Save canonical SRT as UTF-8 with the original timing.");
            File.Delete(srt);
            var txt = await ExportAsync(player, button, folder.FullName, plainText: true);
            Check(File.ReadAllBytes(txt).SequenceEqual(Encoding.UTF8.GetBytes("中文\r\nLatest\r\n")),
                "Save selected TXT as UTF-8 plain text.");
            Console.WriteLine("PASS: native SaveFileDialog, both extensions and actual UTF-8 file contents.");
        }
        finally { folder.Delete(recursive: true); }

        Method(player, "ResetSubtitleForNewMedia").Invoke(player, null);
        Check(!button.IsEnabled && Get<List<SubtitleCue>>(player, "_subtitleCues").Count == 0,
            "Disable export after switching media.");
        Console.WriteLine("PASS: no previous-media subtitles can be exported after reset.");
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Closed += (_, _) => closed.SetResult();
        player.Close();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(8));
    }

    private static async Task<string> ExportAsync(PlayerWindow player, Button button, string directory,
        bool plainText)
    {
        var stem = Path.Combine(directory, "BiliDesk 1.9_P2_ai-en");
        var drive = Task.Run(() => DriveSaveDialog(plainText));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await drive;
        for (var i = 0; i < 150 && Get<bool>(player, "_subtitleExporting"); i++) await Task.Delay(20);
        var path = stem + (plainText ? ".txt" : ".srt");
        Check(File.Exists(path), $"Expected file {Path.GetFileName(path)}. Found: {string.Join(", ", Directory.GetFiles(directory).Select(Path.GetFileName))}");
        return path;
    }

    private static void DriveSaveDialog(bool plainText)
    {
        IntPtr window = IntPtr.Zero;
        for (var i = 0; i < 200 && window == IntPtr.Zero; i++)
        {
            window = FindWindow("#32770", "导出字幕");
            if (window == IntPtr.Zero) Thread.Sleep(40);
        }
        Check(window != IntPtr.Zero, "Find the export dialog.");
        try
        {
            var dialog = AutomationElement.FromHandle(window);
            var fileNameEdit = new AndCondition(new PropertyCondition(AutomationElement.AutomationIdProperty, "1001"),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
            AutomationElement? edit = null;
            for (var i = 0; i < 100 && edit == null; i++)
            {
                edit = dialog.FindFirst(TreeScope.Descendants, fileNameEdit);
                if (edit == null) Thread.Sleep(40);
            }
            Check(edit != null, "Find the filename input.");
            var filename = (ValuePattern)edit!.GetCurrentPattern(ValuePattern.Pattern);
            Check(filename.Current.Value.Contains("BiliDesk 1.9_P2_ai-en"), "Default name identifies the video, part and track.");
            if (plainText)
            {
                var combos = dialog.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox));
                foreach (AutomationElement combo in combos)
                    Console.WriteLine($"Combo: {combo.Current.AutomationId} {combo.Current.Name}");
                var type = combos.Cast<AutomationElement>().FirstOrDefault(combo =>
                    combo.Current.AutomationId == "1136" ||
                    combo.Current.Name.StartsWith("Save as type", StringComparison.OrdinalIgnoreCase));
                Check(type != null, "Find the file type selector.");
                ((ExpandCollapsePattern)type!.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
                var condition = new PropertyCondition(AutomationElement.NameProperty, "纯文本 (*.txt)");
                AutomationElement? item = null;
                var popupItem = new AndCondition(condition,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                    new PropertyCondition(AutomationElement.ProcessIdProperty, Environment.ProcessId));
                for (var i = 0; i < 12 && item == null; i++)
                {
                    item = type.FindFirst(TreeScope.Descendants, condition) ??
                           AutomationElement.RootElement.FindFirst(TreeScope.Descendants, popupItem);
                    if (item == null) Thread.Sleep(40);
                }
                Check(item != null, "Find the TXT format option.");
                ((SelectionItemPattern)item!.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            }
            Console.WriteLine("Suggested filename: " + filename.Current.Value);
            var save = dialog.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "1"));
            Check(save != null, "Find Save.");
            Console.WriteLine("Invoking dialog action: " + save!.Current.Name);
            ((InvokePattern)save!.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            for (var i = 0; i < 150 && IsWindow(window); i++) Thread.Sleep(40);
            Check(!IsWindow(window), "Save closes the dialog.");
        }
        catch
        {
            PostMessage(window, 0x0010, IntPtr.Zero, IntPtr.Zero);
            throw;
        }
    }

    private static Task SelectAsync(PlayerWindow player, string language, string url, int mediaGeneration)
        => (Task)Method(player, "SelectSubtitleTrackAsync").Invoke(player,
            [new SubtitleTrack { Lan = language, Url = "https://example.invalid/" + url }, mediaGeneration])!;

    private static MethodInfo Method(PlayerWindow player, string name) => player.GetType().GetMethod(name, Instance)!;
    private static T Get<T>(PlayerWindow player, string name)
        => (T)player.GetType().GetField(name, Instance)!.GetValue(player)!;
    private static void Set(PlayerWindow player, string name, object value)
        => player.GetType().GetField(name, Instance)!.SetValue(player, value);

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string windowName);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    private sealed class TrackHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource<HttpResponseMessage> _slow =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool SlowStarted { get; private set; }

        public void ReleaseSlow() => _slow.SetResult(Response("Old track"));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri?.AbsolutePath == "/slow")
            {
                SlowStarted = true;
                return _slow.Task;
            }
            return Task.FromResult(Response("中文\nLatest"));
        }

        private static HttpResponseMessage Response(string content)
        {
            var json = JsonSerializer.Serialize(new { body = new[] { new { from = 0.125, to = 2.5, content } } });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }
}

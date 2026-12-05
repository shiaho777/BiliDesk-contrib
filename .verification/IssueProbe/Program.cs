using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BiliDesk;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.Views;
using BiliDesk.Views.Controls;

internal static class Program
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

    [STAThread]
    private static int Main(string[] args)
    {
        var app = new App();
        app.InitializeComponent();
        _ = app.Dispatcher.InvokeAsync(async () =>
        {
            var code = 0;
            try
            {
                using var http = new HttpClient(new StubHandler());
                typeof(ApiClient).GetField("_http", Instance)!.SetValue(Svc.Api, http);
                if (args.Single() == "corner") await VerifyCornerAsync();
                else await VerifyTabAsync();
            }
            catch (RegressionException ex) { Console.Error.WriteLine(ex.Message); code = 2; }
            catch (Exception ex) { Console.Error.WriteLine(ex); code = 1; }
            finally { app.Shutdown(code); }
        }, DispatcherPriority.ApplicationIdle);
        return app.Run();
    }

    private static async Task VerifyCornerAsync()
    {
        var main = new MainWindow();
        var mainHit = await VerifyWindowCornerAsync(main);
        App.IsExiting = true;
        main.Close();
        App.IsExiting = false;

        var player = new PlayerWindow();
        bool playerHit;
        try { playerHit = await VerifyWindowCornerAsync(player); }
        finally { await ClosePlayerAsync(player); }

        if (!mainHit || !playerHit)
            throw new RegressionException($"Maximized corner missed close: main={mainHit}, player={playerHit}.");
        Console.WriteLine("PASS: main and player hit the close button and return HTCLIENT at the same physical work-area corner.");
    }

    private static async Task<bool> VerifyWindowCornerAsync(Window window)
    {
        window.Show();
        await Task.Delay(150);
        var caption = FindVisual<WindowButtons>(window)!;
        var close = (Button)caption.FindName("BtnClose");
        var normalOrigin = close.PointToScreen(new Point(0, 0)) - window.PointToScreen(new Point(window.ActualWidth, 0));
        var normalHeight = close.ActualHeight;
        window.WindowState = WindowState.Maximized;
        await Task.Delay(450);
        window.UpdateLayout();
        var hwnd = new WindowInteropHelper(window).Handle;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref info)) throw new InvalidOperationException("Cannot read work area.");
        var monitorCorner = new Point(info.Work.Right - 1, info.Work.Top);
        var hit = window.InputHitTest(window.PointFromScreen(monitorCorner)) as DependencyObject;
        var closeHit = false;
        for (var visual = hit; visual != null; visual = VisualTreeHelper.GetParent(visual))
            if (ReferenceEquals(visual, close)) { closeHit = true; break; }
        var xy = (int)monitorCorner.X & 0xffff | ((int)monitorCorner.Y & 0xffff) << 16;
        var native = SendMessage(hwnd, 0x84, IntPtr.Zero, new IntPtr(xy)).ToInt32();
        Console.WriteLine($"{window.GetType().Name}: monitor corner={monitorCorner}; hit={hit?.GetType().Name}; close={closeHit}; native={native}; button origin={close.PointToScreen(new Point())}; size={close.ActualWidth}x{close.ActualHeight}");
        window.WindowState = WindowState.Normal;
        await Task.Delay(450);
        var restoredOrigin = close.PointToScreen(new Point(0, 0)) - window.PointToScreen(new Point(window.ActualWidth, 0));
        Check(Math.Abs(restoredOrigin.X - normalOrigin.X) < 2 && Math.Abs(restoredOrigin.Y - normalOrigin.Y) < 2
              && Math.Abs(close.ActualHeight - normalHeight) < 1, "Restoring returns the original close-button geometry.");
        return closeHit && native == 1;
    }

    private static async Task VerifyTabAsync()
    {
        var player = new PlayerWindow();
        try
        {
            player.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var intro = (RadioButton)player.FindName("TabIntro");
            var comments = (RadioButton)player.FindName("TabComments");
            Check(intro.IsChecked == true, "Fresh player starts on Intro with the legacy settings.");
            var setting = typeof(SettingsStore).GetProperty("OpenVideoOnComments");
            setting?.SetValue(Svc.Settings, true);
            player.PlayVideo("BV1probe0001");
            if (comments.IsChecked != true)
                throw new RegressionException("Opening a video still selects Intro with the requested default Comments.");
            var snapshot = (AppSettings)typeof(SettingsStore).GetMethod("Snapshot", Instance)!.Invoke(Svc.Settings, null)!;
            Check((bool)typeof(AppSettings).GetProperty("OpenVideoOnComments")!.GetValue(snapshot)!,
                "Write the preference to the settings snapshot.");
            setting!.SetValue(Svc.Settings, false);
            typeof(SettingsStore).GetMethod("ApplySanitized", Instance)!.Invoke(Svc.Settings, [snapshot]);
            Check((bool)setting.GetValue(Svc.Settings)!, "Read the saved preference.");
            intro.IsChecked = true;
            var load = typeof(PlayerWindow).GetMethod("LoadVideoAsync", Instance)!;
            _ = load.Invoke(player, [2L]);
            Check(intro.IsChecked == true, "Switching parts leaves the manually selected tab alone.");
            player.PlayVideo("BV1probe0002");
            Check(comments.IsChecked == true, "New video applies Comments in the reused player.");
            setting.SetValue(Svc.Settings, false);
            player.PlayVideo("BV1probe0003");
            Check(intro.IsChecked == true, "New video applies Intro in the reused player.");
            player.PlayVideoAndFocusComment("BV1probe0004", 12, 12);
            Check(comments.IsChecked == true, "Explicit comment links take priority.");
            Console.WriteLine("PASS: legacy Intro, both preferences, reused player, part change, and direct comment link.");
        }
        finally { await ClosePlayerAsync(player); }
    }

    private static async Task ClosePlayerAsync(PlayerWindow player)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.Closed += (_, _) => closed.TrySetResult();
        player.Close();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static T? FindVisual<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T target) return target;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindVisual<T>(VisualTreeHelper.GetChild(root, i)) is { } child) return child;
        return null;
    }

    private static void Check(bool passed, string detail)
    {
        if (!passed) throw new InvalidOperationException(detail);
    }

    private sealed class RegressionException(string message) : Exception(message);

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            await Task.Delay(5_000, token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"code\":-404}") };
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Monitor, Work; public int Flags; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
}

using System.IO;
using System.Windows;
using System.Windows.Threading;
using RedditMediaDownloader.Core.Services;
using RedditMediaDownloader.Web;

namespace RedditMediaDownloader.App;

public partial class App : Application
{
    private HeadlessAppBridge? _headlessBridge;
    private WebUiHost? _headlessHost;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
        base.OnStartup(e);

        if (e.Args.Any(a => a.Equals("--headless", StringComparison.OrdinalIgnoreCase)))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = RunHeadlessModeAsync(e.Args);
            return;
        }

        var main = new MainWindow();
        MainWindow = main;
        main.Show();
    }

    private async Task RunHeadlessModeAsync(string[] args)
    {
        string? dataDir = null;
        string? outputDir = null;
        string? bind = null;
        int? port = null;
        string? setUser = null;
        string? setPassword = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--data-dir" when i + 1 < args.Length: dataDir = args[++i]; break;
                case "--output-dir" when i + 1 < args.Length: outputDir = args[++i]; break;
                case "--bind" when i + 1 < args.Length: bind = args[++i]; break;
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var p): port = Math.Clamp(p, 1, 65535); i++; break;
                case "--set-user" when i + 1 < args.Length: setUser = args[++i]; break;
                case "--set-password" when i + 1 < args.Length: setPassword = args[++i]; break;
            }
        }

        try
        {
            _headlessBridge = new HeadlessAppBridge(dataDir, outputDir, appVersion: "3.4.0");
            var s = _headlessBridge.GetSettings();
            var dirty = false;
            if (!string.IsNullOrWhiteSpace(bind)) { s.WebUiBindAddress = bind.Trim(); dirty = true; }
            if (port.HasValue) { s.WebUiPort = port.Value; dirty = true; }
            if (!string.IsNullOrWhiteSpace(setUser) && !string.IsNullOrWhiteSpace(setPassword))
            {
                s.WebUiUsername = setUser.Trim();
                s.WebUiPasswordHash = WebAuthHelper.HashPassword(setPassword);
                s.WebUiSessionSecret = WebAuthHelper.GenerateSessionSecret();
                dirty = true;
            }
            if (dirty) _headlessBridge.ApplySettings(s);

            _headlessHost = new WebUiHost(_headlessBridge);
            await _headlessHost.StartAsync(s.WebUiBindAddress, s.WebUiPort, quietLogging: true);
        }
        catch (Exception ex)
        {
            WriteCrashLog("HeadlessStartup", ex);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _headlessHost?.StopAsync().GetAwaiter().GetResult(); } catch { }
        try { _headlessHost?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        _headlessBridge?.Dispose();
        base.OnExit(e);
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var logPath = WriteCrashLog("UI DispatcherUnhandledException", e.Exception);
        e.Handled = true;

        try
        {
            MessageBox.Show(
                $"An unexpected error occurred:\n\n{e.Exception.Message}\n\nDetails were saved to:\n{logPath}",
                "Reddit Media Downloader — Error Caught",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
        catch { }
    }

    private static void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            WriteCrashLog("AppDomain UnhandledException", ex);
    }

    private static void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteCrashLog("UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    private static string WriteCrashLog(string source, Exception ex)
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RedditMediaDownloader");
        var logPath = Path.Combine(dir, "crash.log");

        try
        {
            Directory.CreateDirectory(dir);
            var entry = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] {source}\n{ex}\n{new string('-', 72)}\n";
            File.AppendAllText(logPath, entry);
        }
        catch { }

        return logPath;
    }
}

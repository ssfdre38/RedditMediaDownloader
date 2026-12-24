using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace RedditMediaDownloader.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
        base.OnStartup(e);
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

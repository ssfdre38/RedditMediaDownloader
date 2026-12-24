using System.Runtime.InteropServices;
using RedditMediaDownloader.Core.Services;
using RedditMediaDownloader.Web;

namespace RedditMediaDownloader.Server;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        string? dataDir = Environment.GetEnvironmentVariable("RMD_DATA_DIR");
        string? outputDir = Environment.GetEnvironmentVariable("RMD_OUTPUT_DIR");
        string? bindOverride = Environment.GetEnvironmentVariable("RMD_BIND");
        int? portOverride = int.TryParse(Environment.GetEnvironmentVariable("RMD_PORT"), out var envPort) ? envPort : null;
        string? setUser = Environment.GetEnvironmentVariable("RMD_WEB_USER");
        string? setPassword = Environment.GetEnvironmentVariable("RMD_WEB_PASS");
        bool printSystemd = false;
        bool printLaunchd = false;
        bool listInterfaces = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "-h" or "--help":
                    PrintUsage();
                    return 0;
                case "--version":
                    Console.WriteLine("RedditMediaDownloader.Server v3.4.1");
                    return 0;
                case "--list-interfaces":
                    listInterfaces = true;
                    break;
                case "--data-dir" when i + 1 < args.Length:
                    dataDir = args[++i];
                    break;
                case "--output-dir" when i + 1 < args.Length:
                    outputDir = args[++i];
                    break;
                case "--bind" when i + 1 < args.Length:
                    bindOverride = args[++i];
                    break;
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var p):
                    portOverride = Math.Clamp(p, 1, 65535);
                    i++;
                    break;
                case "--set-user" when i + 1 < args.Length:
                    setUser = args[++i];
                    break;
                case "--set-password" when i + 1 < args.Length:
                    setPassword = args[++i];
                    break;
                case "--print-systemd":
                    printSystemd = true;
                    break;
                case "--print-launchd":
                    printLaunchd = true;
                    break;
            }
        }

        if (listInterfaces)
        {
            PrintInterfaces();
            return 0;
        }

        var resolvedDataDir = HeadlessAppBridge.ResolveDataDirectory(dataDir);
        if (printSystemd)
        {
            PrintSystemdUnit(resolvedDataDir, outputDir, bindOverride ?? "0.0.0.0", portOverride ?? 8742);
            return 0;
        }

        if (printLaunchd)
        {
            PrintLaunchdPlist(resolvedDataDir, outputDir, bindOverride ?? "0.0.0.0", portOverride ?? 8742);
            return 0;
        }

        using var bridge = new HeadlessAppBridge(resolvedDataDir, outputDir, appVersion: "3.4.1");
        var settings = bridge.GetSettings();

        var dirty = false;
        if (!string.IsNullOrWhiteSpace(bindOverride))
        {
            settings.WebUiBindAddress = bindOverride.Trim();
            dirty = true;
        }
        if (portOverride.HasValue)
        {
            settings.WebUiPort = portOverride.Value;
            dirty = true;
        }

        if (!string.IsNullOrWhiteSpace(setUser) || !string.IsNullOrWhiteSpace(setPassword))
        {
            if (string.IsNullOrWhiteSpace(setUser) || string.IsNullOrWhiteSpace(setPassword))
            {
                Console.Error.WriteLine("Error: Both --set-user and --set-password must be provided together.");
                return 2;
            }

            settings.WebUiUsername = setUser.Trim();
            settings.WebUiPasswordHash = WebAuthHelper.HashPassword(setPassword);
            settings.WebUiSessionSecret = WebAuthHelper.GenerateSessionSecret();
            dirty = true;
            Console.WriteLine($"Configured Web UI login for user '{settings.WebUiUsername}'.");
        }

        if (dirty)
            bridge.ApplySettings(settings);

        await using var host = new WebUiHost(bridge);
        await host.StartAsync(settings.WebUiBindAddress, settings.WebUiPort, quietLogging: false);

        Console.WriteLine("==================================================================");
        Console.WriteLine($" Reddit Media Downloader — Headless Server v3.4.1");
        Console.WriteLine($" Platform  : {RuntimeInformation.OSDescription.Trim()} ({RuntimeInformation.OSArchitecture})");
        Console.WriteLine($" Data Dir  : {bridge.DataDirectory}");
        Console.WriteLine($" Output Dir: {settings.OutputDirectory}");
        Console.WriteLine($" Bind Mode : {settings.WebUiBindAddress} (port {host.ActualPort})");
        Console.WriteLine($" Library   : {bridge.HistoryStore.Count:N0} tracked file(s)");
        Console.WriteLine(" Reachable Web UI URLs:");
        foreach (var ep in host.GetAccessibleEndpoints())
            Console.WriteLine($"   -> {ep.Url,-30}  [{ep.ProviderLabel}: {ep.InterfaceName}]");
        if (!settings.HasWebUiCredentials)
            Console.WriteLine(" [!] First-run setup active: open the Web UI in your browser to create your username & password.");
        else
            Console.WriteLine($" Auth      : Enabled (user: {settings.WebUiUsername})");
        Console.WriteLine(" Press Ctrl+C to stop cleanly.");
        Console.WriteLine("==================================================================");

        var shutdownTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            shutdownTcs.TrySetResult();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => shutdownTcs.TrySetResult();

        await shutdownTcs.Task;
        Console.WriteLine("Shutting down cleanly...");
        await host.StopAsync();
        return 0;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Reddit Media Downloader — Cross-Platform Headless Server (Windows / Linux / macOS)

            Usage:
              RedditMediaDownloader.Server [options]

            Options:
              --port <port>              HTTP port to listen on (default: 8742 or settings.json)
              --bind <target>            Bind scope: 0.0.0.0, 127.0.0.1, vpn (NetBird/Tailscale/WG),
                                         lan, lan+vpn, interface name (e.g. wt0 / tailscale0), or IP
              --list-interfaces          List all detected VPN/Mesh, LAN & host network interfaces
              --data-dir <path>          Direct OS path for history.db, settings.json & watchlist.json
              --output-dir <path>        Direct OS path for downloaded media (e.g. /mnt/nas/reddit or N:\reddit)
              --set-user <username>      Set or reset Web UI login username (pair with --set-password)
              --set-password <password>  Set or reset Web UI login password
              --print-systemd            Print a ready-to-use Linux systemd service unit
              --print-launchd            Print a ready-to-use macOS launchd plist
              --version                  Show version
              -h, --help                 Show this help

            Environment variables:
              RMD_PORT, RMD_BIND, RMD_DATA_DIR, RMD_OUTPUT_DIR, RMD_WEB_USER, RMD_WEB_PASS
            """);
    }

    private static void PrintInterfaces()
    {
        var endpoints = NetworkInterfaceDiscovery.DiscoverEndpoints();
        Console.WriteLine("Detected Network & VPN/Mesh Interfaces:");
        if (endpoints.Count == 0)
        {
            Console.WriteLine("  (none detected)");
            return;
        }

        foreach (var ep in endpoints)
            Console.WriteLine($"  {ep.DisplayLabel,-54}  --bind {ep.BindToken}");
    }

    private static void PrintSystemdUnit(string dataDir, string? outputDir, string bind, int port)
    {
        var exe = Environment.ProcessPath ?? "/usr/local/bin/RedditMediaDownloader.Server";
        var user = Environment.UserName;
        var outArg = string.IsNullOrWhiteSpace(outputDir) ? string.Empty : $" --output-dir \"{outputDir}\"";
        Console.WriteLine($"""
            # Save to /etc/systemd/system/reddit-media-downloader.service
            # Then run: sudo systemctl daemon-reload && sudo systemctl enable --now reddit-media-downloader
            [Unit]
            Description=Reddit Media Downloader Headless Server
            After=network-online.target
            Wants=network-online.target

            [Service]
            Type=simple
            User={user}
            ExecStart="{exe}" --bind {bind} --port {port} --data-dir "{dataDir}"{outArg}
            Restart=on-failure
            RestartSec=5

            [Install]
            WantedBy=multi-user.target
            """);
    }

    private static void PrintLaunchdPlist(string dataDir, string? outputDir, string bind, int port)
    {
        var exe = Environment.ProcessPath ?? "/usr/local/bin/RedditMediaDownloader.Server";
        var outXml = string.IsNullOrWhiteSpace(outputDir)
            ? string.Empty
            : $"\n    <string>--output-dir</string><string>{outputDir}</string>";
        Console.WriteLine($"""
            <!-- Save to ~/Library/LaunchAgents/net.barrer.redditmediadownloader.plist -->
            <!-- Then run: launchctl load -w ~/Library/LaunchAgents/net.barrer.redditmediadownloader.plist -->
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>Label</key><string>net.barrer.redditmediadownloader</string>
              <key>ProgramArguments</key>
              <array>
                <string>{exe}</string>
                <string>--bind</string><string>{bind}</string>
                <string>--port</string><string>{port}</string>
                <string>--data-dir</string><string>{dataDir}</string>{outXml}
              </array>
              <key>RunAtLoad</key><true/>
              <key>KeepAlive</key><true/>
            </dict>
            </plist>
            """);
    }
}

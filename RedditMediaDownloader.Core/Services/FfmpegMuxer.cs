using System.Diagnostics;

namespace RedditMediaDownloader.Core.Services;

public sealed record FfmpegStatus(bool IsAvailable, string? ResolvedPath, string VersionText);

public sealed record MediaMetadataTags(string? Title, string? Artist, string? Album, string? Comment, string? Date);

public static class FfmpegMuxer
{
    public static string? ResolveFfmpegPath(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
            return configuredPath;

        var exeName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";

        // Check app directory first
        var localExe = Path.Combine(AppContext.BaseDirectory, exeName);
        if (File.Exists(localExe))
            return localExe;

        // Check PATH environment variable
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim().Trim('"'), exeName);
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch
                {
                    // Ignore malformed PATH segments
                }
            }
        }

        // Common OS-native install locations (Windows, Linux, macOS Intel & Apple Silicon)
        string[] commonPaths = OperatingSystem.IsWindows()
            ? [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links", "ffmpeg.exe"),
                @"C:\ffmpeg\bin\ffmpeg.exe",
                @"C:\Program Files\ffmpeg\bin\ffmpeg.exe",
                @"C:\ProgramData\chocolatey\bin\ffmpeg.exe"
            ]
            : [
                "/usr/bin/ffmpeg",
                "/usr/local/bin/ffmpeg",
                "/opt/homebrew/bin/ffmpeg",
                "/opt/local/bin/ffmpeg",
                "/snap/bin/ffmpeg"
            ];

        foreach (var path in commonPaths)
        {
            if (File.Exists(path))
                return path;
        }

        return null;
    }

    public static async Task<FfmpegStatus> CheckAvailabilityAsync(string? configuredPath, CancellationToken ct = default)
    {
        var resolved = ResolveFfmpegPath(configuredPath);
        if (string.IsNullOrWhiteSpace(resolved))
            return new FfmpegStatus(false, null, "Not found (install FFmpeg to merge Reddit video audio)");

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = resolved,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-version");

            using var proc = Process.Start(psi);
            if (proc is null)
                return new FfmpegStatus(false, resolved, "Failed to start FFmpeg");

            var outputTask = proc.StandardOutput.ReadLineAsync(ct).AsTask();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            var firstLine = await outputTask.WaitAsync(timeoutCts.Token);
            try { await proc.WaitForExitAsync(timeoutCts.Token); } catch { /* ignore */ }

            if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(firstLine))
            {
                var shortVer = firstLine.Length > 60 ? firstLine[..60] : firstLine;
                return new FfmpegStatus(true, resolved, shortVer);
            }

            return new FfmpegStatus(false, resolved, $"FFmpeg exited with code {proc.ExitCode}");
        }
        catch (Exception ex)
        {
            return new FfmpegStatus(false, resolved, $"FFmpeg check failed: {ex.Message}");
        }
    }

    public static async Task MuxVideoAndAudioAsync(
        string ffmpegPath,
        string videoPath,
        string audioPath,
        string outputPath,
        CancellationToken ct = default,
        MediaMetadataTags? metadata = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            RedirectStandardOutput = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(videoPath);
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(audioPath);
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("copy");
        AddMetadataArgs(psi, metadata);
        psi.ArgumentList.Add("-movflags");
        psi.ArgumentList.Add("+faststart");
        psi.ArgumentList.Add(outputPath);

        await RunFfmpegProcessAsync(psi, ct);
    }

    public static async Task RemuxWithMetadataAsync(
        string ffmpegPath,
        string inputPath,
        string outputPath,
        MediaMetadataTags metadata,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            RedirectStandardOutput = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(inputPath);
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("copy");
        AddMetadataArgs(psi, metadata);
        psi.ArgumentList.Add("-movflags");
        psi.ArgumentList.Add("+faststart");
        psi.ArgumentList.Add(outputPath);

        await RunFfmpegProcessAsync(psi, ct);
    }

    public static async Task<bool> ConvertImageAsync(
        string ffmpegPath,
        string sourcePath,
        string targetPath,
        CancellationToken ct = default)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                UseShellExecute = false,
                RedirectStandardOutput = false,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(sourcePath);
            if (targetPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
            {
                psi.ArgumentList.Add("-q:v");
                psi.ArgumentList.Add("2");
            }
            psi.ArgumentList.Add(targetPath);

            await RunFfmpegProcessAsync(psi, ct);
            return File.Exists(targetPath) && new FileInfo(targetPath).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public static async Task DownloadManifestStreamAsync(
        string ffmpegPath,
        string manifestUrl,
        string userAgent,
        string outputPath,
        CancellationToken ct = default,
        MediaMetadataTags? metadata = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            RedirectStandardOutput = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        if (!string.IsNullOrWhiteSpace(userAgent))
        {
            psi.ArgumentList.Add("-user_agent");
            psi.ArgumentList.Add(userAgent);
        }
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(manifestUrl);
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("copy");
        AddMetadataArgs(psi, metadata);
        psi.ArgumentList.Add("-movflags");
        psi.ArgumentList.Add("+faststart");
        psi.ArgumentList.Add(outputPath);

        await RunFfmpegProcessAsync(psi, ct);
    }

    private static void AddMetadataArgs(ProcessStartInfo psi, MediaMetadataTags? metadata)
    {
        if (metadata is null)
            return;

        if (!string.IsNullOrWhiteSpace(metadata.Title))
        {
            psi.ArgumentList.Add("-metadata");
            psi.ArgumentList.Add($"title={metadata.Title}");
        }
        if (!string.IsNullOrWhiteSpace(metadata.Artist))
        {
            psi.ArgumentList.Add("-metadata");
            psi.ArgumentList.Add($"artist={metadata.Artist}");
        }
        if (!string.IsNullOrWhiteSpace(metadata.Album))
        {
            psi.ArgumentList.Add("-metadata");
            psi.ArgumentList.Add($"album={metadata.Album}");
        }
        if (!string.IsNullOrWhiteSpace(metadata.Comment))
        {
            psi.ArgumentList.Add("-metadata");
            psi.ArgumentList.Add($"comment={metadata.Comment}");
        }
        if (!string.IsNullOrWhiteSpace(metadata.Date))
        {
            psi.ArgumentList.Add("-metadata");
            psi.ArgumentList.Add($"date={metadata.Date}");
        }
    }

    private static async Task RunFfmpegProcessAsync(ProcessStartInfo psi, CancellationToken ct)
    {
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch FFmpeg process.");
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        try
        {
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // Ignore kill race
            }
            throw;
        }

        var stderr = await stderrTask;
        if (proc.ExitCode != 0)
        {
            var reason = string.IsNullOrWhiteSpace(stderr) ? $"Exit code {proc.ExitCode}" : stderr.Trim();
            throw new InvalidOperationException($"FFmpeg failed: {reason}");
        }
    }
}

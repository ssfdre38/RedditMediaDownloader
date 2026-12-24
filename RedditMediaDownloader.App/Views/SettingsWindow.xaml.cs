using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using RedditMediaDownloader.App.Infrastructure;
using RedditMediaDownloader.Core.Models;
using RedditMediaDownloader.Core.Services;

namespace RedditMediaDownloader.App.Views;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _workingCopy;
    private readonly RedditClient _redditClient;
    private readonly DownloadHistoryStore _historyStore;
    private CancellationTokenSource? _signInCts;

    public AppSettings? SavedSettings { get; private set; }

    public SettingsWindow(AppSettings currentSettings, RedditClient redditClient, DownloadHistoryStore historyStore)
    {
        InitializeComponent();
        WindowChromeHelper.EnableDarkTitleBar(this);

        _workingCopy = currentSettings.Clone();
        _redditClient = redditClient;
        _historyStore = historyStore;

        ClientIdBox.Text = _workingCopy.OAuthClientId;
        ClientSecretBox.Password = _workingCopy.OAuthClientSecret;
        RedirectPortBox.Text = _workingCopy.OAuthRedirectPort.ToString();
        UserAgentBox.Text = _workingCopy.UserAgent;
        RequestDelayBox.Text = _workingCopy.RequestDelayMs.ToString();
        EnableExternalResolversCheckBox.IsChecked = _workingCopy.EnableExternalHostResolvers;

        PutGalleriesInOwnFolderCheckBox.IsChecked = _workingCopy.PutGalleriesInOwnFolder;
        GroupUserDownloadsCheckBox.IsChecked = _workingCopy.GroupUserDownloadsInUserFolder;
        PreserveTimestampsCheckBox.IsChecked = _workingCopy.PreservePostTimestamps;
        CustomTemplateBox.Text = _workingCopy.CustomPathTemplate;

        FfmpegPathBox.Text = _workingCopy.FfmpegPath;
        WebpModeCombo.ItemsSource = Enum.GetValues<WebpConversionMode>();
        WebpModeCombo.SelectedItem = _workingCopy.WebpConversionMode;
        BandwidthLimitBox.Text = _workingCopy.MaxBandwidthKBps.ToString();
        AutoSyncHoursBox.Text = _workingCopy.AutoSyncWatchlistIntervalHours.ToString();
        EmbedMp4MetadataCheckBox.IsChecked = _workingCopy.EmbedMp4Metadata;
        PersistPendingQueueCheckBox.IsChecked = _workingCopy.PersistPendingQueue;
        AutoRemoveFailedCheckBox.IsChecked = _workingCopy.AutoRemoveFailedFromQueue;
        OpenInBuiltInViewerCheckBox.IsChecked = _workingCopy.OpenMediaInBuiltInViewer;
        OpenInWindowsPhotosCheckBox.IsChecked = _workingCopy.OpenImagesAndGifsInWindowsPhotos;
        MinimizeToTrayCheckBox.IsChecked = _workingCopy.MinimizeToTray;
        NotifyOnCompletionCheckBox.IsChecked = _workingCopy.NotifyOnCompletion;

        WebUiEnabledCheckBox.IsChecked = _workingCopy.WebUiEnabled;
        WebUiPortBox.Text = _workingCopy.WebUiPort.ToString();
        WebUiUsernameBox.Text = _workingCopy.WebUiUsername;
        PopulateWebUiBindOptions(_workingCopy.WebUiBindAddress);
        UpdateWebUiUrlsPreview();
        WebUiAuthHintLabel.Text = _workingCopy.HasWebUiCredentials
            ? $"Login configured for '{_workingCopy.WebUiUsername}'. Enter a new password above only if you want to change it."
            : "No login set yet — enter a username & password here, or create them on first visit in your browser.";

        ContentHashDedupCheckBox.IsChecked = _workingCopy.EnableContentHashDeduplication;
        PerceptualDedupCheckBox.IsChecked = _workingCopy.EnablePerceptualDeduplication;
        UpgradeLowerResCheckBox.IsChecked = _workingCopy.UpgradeLowerResVisualDuplicates;
        UseHistoryCheckBox.IsChecked = _workingCopy.UseHistoryTracking;

        Closed += (_, _) => _signInCts?.Cancel();

        UpdateRedirectUriPreview();
        UpdateSignedInStatusUi();
        UpdateTemplatePreviews();
        UpdateHistoryLabel();
        _ = CheckFfmpegAsync();
    }

    private void UpdateRedirectUriPreview()
    {
        var port = int.TryParse(RedirectPortBox.Text.Trim(), out var p) && p is >= 1024 and <= 65535 ? p : 65010;
        RedirectUriPreviewBox.Text = $"http://localhost:{port}/callback";
    }

    private void UpdateSignedInStatusUi()
    {
        if (!string.IsNullOrWhiteSpace(_workingCopy.EncryptedOAuthRefreshToken))
        {
            var user = string.IsNullOrWhiteSpace(_workingCopy.OAuthUsername) ? "authenticated user" : $"u/{_workingCopy.OAuthUsername}";
            OAuthStatusLabel.Text = $"Signed in as {user} (Saved, Upvoted, Subscribed & Multireddits unlocked).";
            SignOutBtn.Visibility = Visibility.Visible;
        }
        else if (!string.IsNullOrWhiteSpace(_workingCopy.OAuthClientId))
        {
            OAuthStatusLabel.Text = "App-only OAuth2 configured. Click 'Sign In with Browser' to unlock Saved/Upvoted/Multireddits.";
            SignOutBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            OAuthStatusLabel.Text = "Not signed in — enter your free Reddit Client ID to enable OAuth2.";
            SignOutBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateTemplatePreviews()
    {
        if (SinglePreviewLabel is null || GalleryPreviewLabel is null)
            return;

        var template = string.IsNullOrWhiteSpace(CustomTemplateBox.Text)
            ? "{subreddit}\\{year}-{month}\\{post_id}_{title}"
            : CustomTemplateBox.Text;
        var galleryFolder = PutGalleriesInOwnFolderCheckBox.IsChecked == true;

        SinglePreviewLabel.Text = "Image:   " + FileNameHelper.RenderTemplatePreview(template, galleryFolder, asGallery: false);
        GalleryPreviewLabel.Text = "Gallery: " + FileNameHelper.RenderTemplatePreview(template, galleryFolder, asGallery: true);
    }

    private void UpdateHistoryLabel()
    {
        HistoryCountLabel.Text =
            $"Tracked: {_historyStore.Count:N0}  •  SHA-256: {_historyStore.UniqueHashCount:N0}  •  dHash: {_historyStore.PerceptualHashCount:N0}  •  Size: {FileNameHelper.FormatBytes(_historyStore.TotalBytesTracked)}";
    }

    private async Task CheckFfmpegAsync()
    {
        FfmpegStatusLabel.Text = "Checking FFmpeg...";
        var status = await FfmpegMuxer.CheckAvailabilityAsync(FfmpegPathBox.Text.Trim());
        FfmpegStatusLabel.Text = status.IsAvailable
            ? $"Ready: {status.VersionText} ({status.ResolvedPath})"
            : status.VersionText;
    }

    private void RedirectPortBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateRedirectUriPreview();
    private void CustomTemplateBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateTemplatePreviews();
    private void TemplatePreviewOptionChanged(object sender, RoutedEventArgs e) => UpdateTemplatePreviews();

    private void InsertToken_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Content: string token })
        {
            var caret = CustomTemplateBox.CaretIndex;
            CustomTemplateBox.Text = CustomTemplateBox.Text.Insert(caret, token);
            CustomTemplateBox.CaretIndex = caret + token.Length;
            CustomTemplateBox.Focus();
        }
    }

    private void OpenRedditAppsPage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://www.reddit.com/prefs/apps") { UseShellExecute = true });
        }
        catch { }
    }

    private async void SignInBrowser_Click(object sender, RoutedEventArgs e)
    {
        var id = ClientIdBox.Text.Trim();
        var secret = ClientSecretBox.Password.Trim();
        var port = int.TryParse(RedirectPortBox.Text.Trim(), out var p) && p is >= 1024 and <= 65535 ? p : 65010;

        if (string.IsNullOrWhiteSpace(id))
        {
            OAuthStatusLabel.Text = "Enter your Reddit Client ID first (from reddit.com/prefs/apps).";
            return;
        }

        _signInCts?.Cancel();
        _signInCts = new CancellationTokenSource();

        SignInBrowserBtn.IsEnabled = false;
        TestOAuthBtn.IsEnabled = false;
        OAuthStatusLabel.Text = $"Waiting for Reddit authorization in your browser (callback http://localhost:{port}/callback)...";

        try
        {
            var result = await _redditClient.SignInInteractiveAsync(id, secret, port, UserAgentBox.Text.Trim(), _signInCts.Token);
            if (result.Success)
            {
                _workingCopy.OAuthClientId = id;
                _workingCopy.OAuthClientSecret = secret;
                _workingCopy.OAuthRedirectPort = port;
                _workingCopy.OAuthUsername = result.Username;
                _workingCopy.EncryptedOAuthRefreshToken = result.EncryptedRefreshToken;
                UpdateSignedInStatusUi();
            }
            else
            {
                OAuthStatusLabel.Text = result.Message;
            }
        }
        finally
        {
            SignInBrowserBtn.IsEnabled = true;
            TestOAuthBtn.IsEnabled = true;
        }
    }

    private void SignOut_Click(object sender, RoutedEventArgs e)
    {
        _workingCopy.EncryptedOAuthRefreshToken = string.Empty;
        _workingCopy.OAuthUsername = string.Empty;
        _redditClient.InvalidateCachedToken();
        UpdateSignedInStatusUi();
    }

    private void BrowseFfmpeg_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Locate ffmpeg.exe",
            Filter = "FFmpeg Executable (ffmpeg.exe)|ffmpeg.exe|Executables (*.exe)|*.exe|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            FfmpegPathBox.Text = dlg.FileName;
            _ = CheckFfmpegAsync();
        }
    }

    private void VerifyFfmpeg_Click(object sender, RoutedEventArgs e) => _ = CheckFfmpegAsync();

    private async void TestOAuth_Click(object sender, RoutedEventArgs e)
    {
        var id = ClientIdBox.Text.Trim();
        var secret = ClientSecretBox.Password.Trim();
        if (string.IsNullOrWhiteSpace(id))
        {
            OAuthStatusLabel.Text = "Enter your Reddit Client ID (and Client Secret for script apps) to test OAuth2.";
            return;
        }

        TestOAuthBtn.IsEnabled = false;
        OAuthStatusLabel.Text = "Testing OAuth2 credentials...";

        try
        {
            var result = await _redditClient.TestOAuthAsync(id, secret, _workingCopy.OAuthDeviceId, UserAgentBox.Text.Trim());
            OAuthStatusLabel.Text = result.Message;
        }
        finally
        {
            TestOAuthBtn.IsEnabled = true;
        }
    }

    private async void CleanEmptyFolders_Click(object sender, RoutedEventArgs e)
    {
        var root = _workingCopy.OutputDirectory;
        if (string.IsNullOrWhiteSpace(root))
            return;

        CleanEmptyFoldersBtn.IsEnabled = false;
        CleanEmptyFoldersBtn.Content = "Scanning...";
        try
        {
            var removed = await Task.Run(() => FileNameHelper.DeleteEmptySubfolders(root));
            MessageBox.Show(
                this,
                removed == 0
                    ? $"No empty folders found in '{root}'."
                    : $"Removed {removed:N0} empty folder(s) under '{root}'.",
                "Clean Empty Folders",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not scan output folder: {ex.Message}", "Clean Empty Folders", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            CleanEmptyFoldersBtn.Content = "Clean Empty Folders";
            CleanEmptyFoldersBtn.IsEnabled = true;
        }
    }

    private async void PruneHistory_Click(object sender, RoutedEventArgs e)
    {
        PruneHistoryBtn.IsEnabled = false;
        PruneHistoryBtn.Content = "Pruning...";
        try
        {
            var removed = await Task.Run(() => _historyStore.PruneMissingFiles());
            UpdateHistoryLabel();
            MessageBox.Show(this, $"Pruned {removed:N0} missing file entry(s) from history.", "History Pruned", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            PruneHistoryBtn.Content = "Prune Missing";
            PruneHistoryBtn.IsEnabled = true;
        }
    }

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            this,
            "Clear all tracked download history & SHA-256 hashes? Existing files on disk will not be deleted.",
            "Clear Download History",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm == MessageBoxResult.Yes)
        {
            _historyStore.Clear();
            UpdateHistoryLabel();
        }
    }

    private void PopulateWebUiBindOptions(string? selectedBind)
    {
        var endpoints = NetworkInterfaceDiscovery.DiscoverEndpoints();
        var vpnCount = endpoints.Count(e => e.Kind == NetworkEndpointKind.VpnMesh);
        var lanCount = endpoints.Count(e => e.Kind == NetworkEndpointKind.Lan);

        WebUiBindCombo.Items.Clear();

        void AddOption(string label, string tag) =>
            WebUiBindCombo.Items.Add(new ComboBoxItem { Content = label, Tag = tag });

        AddOption($"VPN / Mesh Only + Localhost ({vpnCount} VPN/Mesh active)", "vpn");
        AddOption($"LAN + VPN / Mesh + Localhost ({lanCount} LAN, {vpnCount} VPN)", "lan+vpn");
        AddOption("All Interfaces — VPN/Mesh + LAN + Localhost (0.0.0.0)", "0.0.0.0");
        AddOption("This PC Only (127.0.0.1)", "127.0.0.1");

        foreach (var ep in endpoints)
        {
            if (ep.Kind == NetworkEndpointKind.Loopback)
                continue;
            AddOption(ep.DisplayLabel, ep.BindToken);
        }

        var target = string.IsNullOrWhiteSpace(selectedBind) ? "0.0.0.0" : selectedBind.Trim();
        foreach (ComboBoxItem item in WebUiBindCombo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), target, StringComparison.OrdinalIgnoreCase))
            {
                WebUiBindCombo.SelectedItem = item;
                return;
            }
        }

        // Preserve any custom manual IP / interface name saved externally
        AddOption($"Custom ({target})", target);
        WebUiBindCombo.SelectedIndex = WebUiBindCombo.Items.Count - 1;
    }

    private string GetSelectedWebBindTag() =>
        (WebUiBindCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? _workingCopy.WebUiBindAddress;

    private int GetEnteredWebPort() =>
        int.TryParse(WebUiPortBox?.Text.Trim(), out var p) && p is >= 1 and <= 65535 ? p : _workingCopy.WebUiPort;

    private void UpdateWebUiUrlsPreview()
    {
        if (WebUiUrlsPreviewLabel is null)
            return;

        var bind = GetSelectedWebBindTag();
        var port = GetEnteredWebPort();
        var eps = NetworkInterfaceDiscovery.BuildAccessibleEndpoints(bind, port);

        if (eps.Count == 0)
        {
            WebUiUrlsPreviewLabel.Text = $"http://localhost:{port}  [Localhost]";
            return;
        }

        WebUiUrlsPreviewLabel.Text = string.Join(
            Environment.NewLine,
            eps.Select(e => $"{e.Url}   [{e.ProviderLabel}: {e.InterfaceName}]"));
    }

    private void WebUiBindOption_Changed(object sender, SelectionChangedEventArgs e) => UpdateWebUiUrlsPreview();
    private void WebUiPortBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateWebUiUrlsPreview();

    private void RefreshWebInterfaces_Click(object sender, RoutedEventArgs e)
    {
        var current = GetSelectedWebBindTag();
        PopulateWebUiBindOptions(current);
        UpdateWebUiUrlsPreview();
    }

    private void CopyPrimaryWebUrl_Click(object sender, RoutedEventArgs e)
    {
        var eps = NetworkInterfaceDiscovery.BuildAccessibleEndpoints(GetSelectedWebBindTag(), GetEnteredWebPort());
        var preferred = eps.FirstOrDefault(ep => ep.Kind == NetworkEndpointKind.VpnMesh)
            ?? eps.FirstOrDefault(ep => ep.Kind == NetworkEndpointKind.Lan)
            ?? eps.FirstOrDefault();

        if (preferred is not null)
        {
            try
            {
                Clipboard.SetText(preferred.Url);
                CopyWebUrlBtn.Content = "Copied!";
                _ = Task.Delay(1400).ContinueWith(_ => Dispatcher.InvokeAsync(() => CopyWebUrlBtn.Content = "Copy URL"));
            }
            catch { }
        }
    }

    private void OpenWebUi_Click(object sender, RoutedEventArgs e)
    {
        var port = GetEnteredWebPort();
        try
        {
            Process.Start(new ProcessStartInfo($"http://localhost:{port}") { UseShellExecute = true });
        }
        catch { }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _workingCopy.OAuthClientId = ClientIdBox.Text.Trim();
        _workingCopy.OAuthClientSecret = ClientSecretBox.Password.Trim();
        if (int.TryParse(RedirectPortBox.Text.Trim(), out var port) && port is >= 1024 and <= 65535)
            _workingCopy.OAuthRedirectPort = port;

        _workingCopy.UserAgent = string.IsNullOrWhiteSpace(UserAgentBox.Text)
            ? "windows:RedditMediaDownloader:v2.0.0 (by /u/dotnet_desktop_app)"
            : UserAgentBox.Text.Trim();

        if (int.TryParse(RequestDelayBox.Text.Trim(), out var delay))
            _workingCopy.RequestDelayMs = Math.Clamp(delay, 250, 10000);

        _workingCopy.EnableExternalHostResolvers = EnableExternalResolversCheckBox.IsChecked == true;
        _workingCopy.PutGalleriesInOwnFolder = PutGalleriesInOwnFolderCheckBox.IsChecked == true;
        _workingCopy.GroupUserDownloadsInUserFolder = GroupUserDownloadsCheckBox.IsChecked == true;
        _workingCopy.PreservePostTimestamps = PreserveTimestampsCheckBox.IsChecked == true;
        _workingCopy.CustomPathTemplate = string.IsNullOrWhiteSpace(CustomTemplateBox.Text)
            ? "{subreddit}\\{year}-{month}\\{post_id}_{title}"
            : CustomTemplateBox.Text.Trim();

        _workingCopy.FfmpegPath = FfmpegPathBox.Text.Trim();
        if (WebpModeCombo.SelectedItem is WebpConversionMode wm)
            _workingCopy.WebpConversionMode = wm;
        if (int.TryParse(BandwidthLimitBox.Text.Trim(), out var kbps))
            _workingCopy.MaxBandwidthKBps = Math.Clamp(kbps, 0, 1_000_000);
        if (int.TryParse(AutoSyncHoursBox.Text.Trim(), out var syncH))
            _workingCopy.AutoSyncWatchlistIntervalHours = Math.Clamp(syncH, 0, 168);

        _workingCopy.EmbedMp4Metadata = EmbedMp4MetadataCheckBox.IsChecked == true;
        _workingCopy.PersistPendingQueue = PersistPendingQueueCheckBox.IsChecked == true;
        _workingCopy.AutoRemoveFailedFromQueue = AutoRemoveFailedCheckBox.IsChecked == true;
        _workingCopy.OpenMediaInBuiltInViewer = OpenInBuiltInViewerCheckBox.IsChecked == true;
        _workingCopy.OpenImagesAndGifsInWindowsPhotos = OpenInWindowsPhotosCheckBox.IsChecked == true;
        _workingCopy.MinimizeToTray = MinimizeToTrayCheckBox.IsChecked == true;
        _workingCopy.NotifyOnCompletion = NotifyOnCompletionCheckBox.IsChecked == true;

        _workingCopy.WebUiEnabled = WebUiEnabledCheckBox.IsChecked == true;
        if (WebUiBindCombo.SelectedItem is ComboBoxItem { Tag: string bindTag })
            _workingCopy.WebUiBindAddress = bindTag;
        if (int.TryParse(WebUiPortBox.Text.Trim(), out var webPort) && webPort is >= 1 and <= 65535)
            _workingCopy.WebUiPort = webPort;

        var newWebUser = WebUiUsernameBox.Text.Trim();
        var newWebPass = WebUiPasswordBox.Password;
        if (!string.IsNullOrWhiteSpace(newWebUser))
            _workingCopy.WebUiUsername = newWebUser;
        if (!string.IsNullOrEmpty(newWebPass))
        {
            if (newWebPass.Length < 4)
            {
                MessageBox.Show(this, "Web UI password must be at least 4 characters.", "Invalid Password", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (string.IsNullOrWhiteSpace(_workingCopy.WebUiUsername))
            {
                MessageBox.Show(this, "Enter a Web UI username alongside the password.", "Missing Username", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _workingCopy.WebUiPasswordHash = WebAuthHelper.HashPassword(newWebPass);
            _workingCopy.WebUiSessionSecret = WebAuthHelper.GenerateSessionSecret();
        }
        _workingCopy.EnableContentHashDeduplication = ContentHashDedupCheckBox.IsChecked == true;
        _workingCopy.EnablePerceptualDeduplication = PerceptualDedupCheckBox.IsChecked == true;
        _workingCopy.UpgradeLowerResVisualDuplicates = UpgradeLowerResCheckBox.IsChecked == true;
        _workingCopy.UseHistoryTracking = UseHistoryCheckBox.IsChecked == true;

        SavedSettings = _workingCopy;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}

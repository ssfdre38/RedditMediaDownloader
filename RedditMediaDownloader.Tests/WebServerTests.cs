using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Text.Json;
using RedditMediaDownloader.Core.Models;
using RedditMediaDownloader.Core.Services;
using RedditMediaDownloader.Web;

namespace RedditMediaDownloader.Tests;

public sealed class WebServerTests
{
    [Fact]
    public void WebAuthHelper_HashesPasswordsAndValidatesSignedSessions()
    {
        var hash = WebAuthHelper.HashPassword("Sovereign#2026!");
        Assert.StartsWith("pbkdf2:", hash);
        Assert.True(WebAuthHelper.VerifyPassword("Sovereign#2026!", hash));
        Assert.False(WebAuthHelper.VerifyPassword("wrongpass", hash));
        Assert.False(WebAuthHelper.VerifyPassword("", hash));

        var secret = WebAuthHelper.GenerateSessionSecret();
        var token = WebAuthHelper.CreateSessionToken("daniel", secret, DateTimeOffset.UtcNow.AddHours(1));
        Assert.True(WebAuthHelper.ValidateSessionToken(token, "daniel", secret, out var user));
        Assert.Equal("daniel", user);

        // Wrong user, tampered signature, wrong secret, and expired token must all fail
        Assert.False(WebAuthHelper.ValidateSessionToken(token, "other", secret, out _));
        Assert.False(WebAuthHelper.ValidateSessionToken(token + "x", "daniel", secret, out _));
        Assert.False(WebAuthHelper.ValidateSessionToken(token, "daniel", WebAuthHelper.GenerateSessionSecret(), out _));

        var expired = WebAuthHelper.CreateSessionToken("daniel", secret, DateTimeOffset.UtcNow.AddSeconds(-10));
        Assert.False(WebAuthHelper.ValidateSessionToken(expired, "daniel", secret, out _));
    }

    [Fact]
    public void NetworkInterfaceDiscovery_ClassifiesVpnMeshLanVirtualAndPublicAndResolvesBindTargets()
    {
        // NetBird (wt0, IF_TYPE_PROP_VIRTUAL = 53, WireGuard Tunnel, 100.64.0.0/10)
        var (nbKind, nbLabel) = NetworkInterfaceDiscovery.ClassifyEndpoint("wt0", "WireGuard Tunnel", (NetworkInterfaceType)53, IPAddress.Parse("100.95.198.162"));
        Assert.Equal(NetworkEndpointKind.VpnMesh, nbKind);
        Assert.Equal("NetBird / WireGuard", nbLabel);

        // Tailscale
        var (tsKind, tsLabel) = NetworkInterfaceDiscovery.ClassifyEndpoint("tailscale0", "Tailscale Tunnel", NetworkInterfaceType.Tunnel, IPAddress.Parse("100.88.12.5"));
        Assert.Equal(NetworkEndpointKind.VpnMesh, tsKind);
        Assert.Equal("Tailscale", tsLabel);

        // ZeroTier
        var (ztKind, ztLabel) = NetworkInterfaceDiscovery.ClassifyEndpoint("zt7n2k1", "ZeroTier One Virtual Port", NetworkInterfaceType.Ethernet, IPAddress.Parse("10.147.20.9"));
        Assert.Equal(NetworkEndpointKind.VpnMesh, ztKind);
        Assert.Equal("ZeroTier", ztLabel);

        // WireGuard & OpenVPN
        var (wgKind, _) = NetworkInterfaceDiscovery.ClassifyEndpoint("wg0", "WireGuard", NetworkInterfaceType.Tunnel, IPAddress.Parse("10.66.66.2"));
        Assert.Equal(NetworkEndpointKind.VpnMesh, wgKind);
        var (ovKind, ovLabel) = NetworkInterfaceDiscovery.ClassifyEndpoint("OpenVPN", "TAP-Windows Adapter V9", NetworkInterfaceType.Ethernet, IPAddress.Parse("10.8.0.4"));
        Assert.Equal(NetworkEndpointKind.VpnMesh, ovKind);
        Assert.Equal("OpenVPN", ovLabel);

        // VirtualBox & WSL switches should be Virtual (not LAN or VPN)
        var (vbKind, _) = NetworkInterfaceDiscovery.ClassifyEndpoint("Ethernet 3", "VirtualBox Host-Only Ethernet Adapter", NetworkInterfaceType.Ethernet, IPAddress.Parse("192.168.56.1"));
        Assert.Equal(NetworkEndpointKind.Virtual, vbKind);
        var (wslKind, _) = NetworkInterfaceDiscovery.ClassifyEndpoint("vEthernet (WSL (Hyper-V firewall))", "Hyper-V Virtual Ethernet Adapter", NetworkInterfaceType.Ethernet, IPAddress.Parse("172.25.32.1"));
        Assert.Equal(NetworkEndpointKind.Virtual, wslKind);

        // Regular LAN & Public WAN
        var (lanKind, _) = NetworkInterfaceDiscovery.ClassifyEndpoint("Wi-Fi", "Intel Wi-Fi 6E", NetworkInterfaceType.Wireless80211, IPAddress.Parse("192.168.1.42"));
        Assert.Equal(NetworkEndpointKind.Lan, lanKind);
        var (pubKind, _) = NetworkInterfaceDiscovery.ClassifyEndpoint("Ethernet", "Intel(R) Ethernet Controller X550", NetworkInterfaceType.Ethernet, IPAddress.Parse("40.160.53.129"));
        Assert.Equal(NetworkEndpointKind.Public, pubKind);

        // Bind target resolution
        var sample = new List<DiscoveredNetworkEndpoint>
        {
            new("wt0", "WireGuard Tunnel", "100.95.198.162", NetworkEndpointKind.VpnMesh, "NetBird / WireGuard"),
            new("Wi-Fi", "Intel Wi-Fi", "192.168.1.42", NetworkEndpointKind.Lan, "LAN"),
            new("Ethernet", "Intel X550", "40.160.53.129", NetworkEndpointKind.Public, "Public / WAN"),
            new("Ethernet 3", "VirtualBox Host-Only", "192.168.56.1", NetworkEndpointKind.Virtual, "Virtual / WSL")
        };

        var vpnBinds = NetworkInterfaceDiscovery.ResolveBindAddresses("vpn", sample).Select(ip => ip.ToString()).ToList();
        Assert.Equal(["127.0.0.1", "100.95.198.162"], vpnBinds);

        var lanVpnBinds = NetworkInterfaceDiscovery.ResolveBindAddresses("lan+vpn", sample).Select(ip => ip.ToString()).ToList();
        Assert.Equal(["127.0.0.1", "100.95.198.162", "192.168.1.42"], lanVpnBinds);

        var ifaceBinds = NetworkInterfaceDiscovery.ResolveBindAddresses("iface:wt0", sample).Select(ip => ip.ToString()).ToList();
        Assert.Equal(["127.0.0.1", "100.95.198.162"], ifaceBinds);

        var rawNameBinds = NetworkInterfaceDiscovery.ResolveBindAddresses("wt0", sample).Select(ip => ip.ToString()).ToList();
        Assert.Equal(["127.0.0.1", "100.95.198.162"], rawNameBinds);

        // VPN endpoints rank first in accessible URLs
        var urls = NetworkInterfaceDiscovery.BuildAccessibleEndpoints("vpn", 8742, sample);
        Assert.Equal("http://100.95.198.162:8742", urls[0].Url);
        Assert.Equal(NetworkEndpointKind.VpnMesh, urls[0].Kind);
        Assert.DoesNotContain(urls, u => u.IpAddress == "40.160.53.129");
    }

    [Fact]
    public async Task WebUiHost_EndToEndAuthLibraryRangeStreamingWatchlistSettingsAndDelete()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "RMD_WEBTEST_" + Guid.NewGuid().ToString("N")[..8]);
        var dataDir = Path.Combine(tempRoot, "data");
        var outDir = Path.Combine(tempRoot, "media");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(outDir);

        try
        {
            using var bridge = new HeadlessAppBridge(dataDir, outDir, appVersion: "3.4.0");
            var sampleVideo = Path.Combine(outDir, "clip01.mp4");
            var videoBytes = new byte[] { 0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70, 0x6D, 0x70, 0x34, 0x32 };
            File.WriteAllBytes(sampleVideo, videoBytes);

            bridge.HistoryStore.MarkDownloaded("vid1_0", sampleVideo, "sha_vid1", videoBytes.Length, new MediaItem
            {
                UniqueKey = "vid1_0",
                PostId = "vid1",
                Subreddit = "videos",
                Author = "daniel",
                PostTitle = "Test Clip",
                PostPermalink = "https://www.reddit.com/r/videos/comments/vid1/",
                Kind = MediaKind.Video,
                MediaUrl = "https://v.redd.it/vid1/DASH_720.mp4",
                FileExtension = ".mp4",
                SuggestedFileName = "clip01.mp4"
            });
            bridge.HistoryStore.Save();

            await using var host = new WebUiHost(bridge);
            await host.StartAsync("127.0.0.1", 0, quietLogging: true);
            Assert.True(host.IsRunning);
            Assert.True(host.ActualPort > 0);

            var cookies = new CookieContainer();
            using var handler = new HttpClientHandler { CookieContainer = cookies, UseCookies = true };
            using var http = new HttpClient(handler) { BaseAddress = new Uri($"http://127.0.0.1:{host.ActualPort}") };

            // 1. Embedded PWA assets load cleanly
            var htmlResp = await http.GetAsync("/");
            Assert.Equal(HttpStatusCode.OK, htmlResp.StatusCode);
            Assert.Contains("Reddit Media Downloader", await htmlResp.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/app.js")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/app.css")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/manifest.json")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/icon.svg")).StatusCode);

            // 2. Protected API & media routes reject unauthenticated access
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/status")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/media/file/vid1_0")).StatusCode);

            // 3. First-run setup creates admin account & signs in
            var setupResp = await http.PostAsJsonAsync("/api/auth/setup", new { username = "daniel", password = "MyStrongPassword!" });
            Assert.Equal(HttpStatusCode.OK, setupResp.StatusCode);

            // Calling setup a second time must be rejected
            var setupAgain = await http.PostAsJsonAsync("/api/auth/setup", new { username = "hacker", password = "badpassword" });
            Assert.Equal(HttpStatusCode.Conflict, setupAgain.StatusCode);

            // 4. Logout & re-login checks
            await http.PostAsync("/api/auth/logout", null);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/status")).StatusCode);

            var badLogin = await http.PostAsJsonAsync("/api/auth/login", new { username = "daniel", password = "wrong" });
            Assert.Equal(HttpStatusCode.Unauthorized, badLogin.StatusCode);

            var goodLogin = await http.PostAsJsonAsync("/api/auth/login", new { username = "daniel", password = "MyStrongPassword!" });
            Assert.Equal(HttpStatusCode.OK, goodLogin.StatusCode);

            // 5. Library search & HTTP Range streaming (206 Partial Content for MP4 seeking!)
            var libJson = await http.GetStringAsync("/api/library?sub=videos");
            using (var doc = JsonDocument.Parse(libJson))
            {
                Assert.Equal(1, doc.RootElement.GetProperty("total").GetInt32());
                Assert.Equal("Test Clip", doc.RootElement.GetProperty("items")[0].GetProperty("title").GetString());
            }

            using var rangeReq = new HttpRequestMessage(HttpMethod.Get, "/media/file/vid1_0");
            rangeReq.Headers.Range = new RangeHeaderValue(0, 3);
            using var rangeResp = await http.SendAsync(rangeReq);
            Assert.Equal(HttpStatusCode.PartialContent, rangeResp.StatusCode);
            var slice = await rangeResp.Content.ReadAsByteArrayAsync();
            Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x18 }, slice);

            // 6. Watchlist CRUD sync
            var addWl = await http.PostAsJsonAsync("/api/watchlist", new
            {
                sourceMode = "Subreddit",
                target = "r/EarthPorn",
                sort = "Top",
                timeframe = "Week",
                limit = 50,
                isUnlimited = false,
                deepSweep = false,
                enabled = true
            });
            Assert.Equal(HttpStatusCode.OK, addWl.StatusCode);
            Assert.Single(bridge.GetWatchlist());
            Assert.Equal("EarthPorn", bridge.GetWatchlist()[0].Target);

            // 7. Settings update preserves auth credentials
            var setResp = await http.PutAsJsonAsync("/api/settings", new { maxConcurrency = 6, maxBandwidthKBps = 2048 });
            Assert.Equal(HttpStatusCode.OK, setResp.StatusCode);
            var updatedSettings = bridge.GetSettings();
            Assert.Equal(6, updatedSettings.MaxConcurrency);
            Assert.Equal(2048, updatedSettings.MaxBandwidthKBps);
            Assert.True(updatedSettings.HasWebUiCredentials);

            // 8. Native OS filesystem directory browser & VPN/network interfaces endpoint
            var browseResp = await http.GetAsync($"/api/fs/browse?path={Uri.EscapeDataString(tempRoot)}");
            Assert.Equal(HttpStatusCode.OK, browseResp.StatusCode);
            var browseText = await browseResp.Content.ReadAsStringAsync();
            Assert.Contains("media", browseText);

            var netResp = await http.GetAsync("/api/network/interfaces");
            Assert.Equal(HttpStatusCode.OK, netResp.StatusCode);
            var netText = await netResp.Content.ReadAsStringAsync();
            Assert.Contains("accessibleEndpoints", netText);
            Assert.Contains("discoveredInterfaces", netText);

            // 9. Delete from Library removes file from disk & SQLite history
            var delResp = await http.DeleteAsync("/api/library/vid1_0");
            Assert.Equal(HttpStatusCode.OK, delResp.StatusCode);
            Assert.False(File.Exists(sampleVideo));
            Assert.Equal(0, bridge.HistoryStore.Count);
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }
}

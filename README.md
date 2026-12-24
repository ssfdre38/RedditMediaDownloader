# Reddit Media Downloader v3.4 (.NET 10 / WPF + Cross-Platform Web UI & Headless Server)

A flagship Windows desktop GUI built in .NET 10 and WPF for downloading **media only** from Reddit and external media hosts — featuring grouped gallery subfolders, perceptual visual deduplication (dHash + HD auto-upgrade), native animated GIF & inline video playback, List/Grid gallery views, an Offline Downloaded Library, subreddit search, auto WebP conversion, MP4 metadata tagging, Windows Photos integration, watchlists with scheduled auto-sync, and 1-click OAuth2 sign-in.

## Download & Install (Windows 10 / 11 x64)

Grab the latest build from **[GitHub Releases](https://github.com/ssfdre38/RedditMediaDownloader/releases/latest)** — both builds are self-contained (no `.NET` install required):

- **Windows Installer (`RedditMediaDownloader-v3.4.0-win-x64-Setup.exe`)** — Recommended. Installs per-user (no admin required) or system-wide with Start Menu / Desktop shortcuts and clean uninstall. Includes the built-in Web UI and `--headless` mode.
- **Portable Standalone (`RedditMediaDownloader-v3.4.0-win-x64-Portable.exe` / `.zip`)** — Zero-install single executable; just run anywhere.
- **Cross-Platform Headless Server (`RedditMediaDownloader-Server-v3.4.0-{win-x64|linux-x64|linux-arm64|osx-arm64|osx-x64}`)** — Native single-file headless Web UI + downloader servers for Windows, Linux, Raspberry Pi / ARM NAS, and macOS (Intel & Apple Silicon) with direct OS filesystem paths (no Docker bind-mount headaches).

> **Optional for `v.redd.it` video + audio muxing & MP4 tagging:** Install FFmpeg (`winget install Gyan.FFmpeg`) or place `ffmpeg.exe` on your `PATH`. The app automatically detects FFmpeg on startup.

## Key Capabilities

- **Four Source Modes + Subreddit Search**
  - **Pasted URLs (Batch + Drag & Drop + Clipboard Watcher):** Post URLs, mobile `/s/` share links, `redd.it`, galleries, `v.redd.it`, `i.redd.it`, **Imgur albums/galleries/pages**, **RedGifs**, **Streamable**, **Giphy**, Catbox, direct media links, or subreddit/user URLs.
  - **Subreddit & Search:** Browse `Hot`, `New`, `Top`, `Rising`, **search inside any subreddit** (`/r/{sub}/search` by keyword or `flair:...`), or run **Unlimited (entire subreddit)** with **Deep Sweep** across all sorts/timeframes and live streaming downloads.
  - **User Posts:** `New`, `Hot`, `Top`, custom limit or **Unlimited + Deep Sweep**.
  - **Account (OAuth2 Sign-In):** Download your **Saved**, **Upvoted**, **Subscribed Subreddits**, and **Multireddits** directly after 1-click browser sign-in.
- **Gallery Subfolders, Post-Processing & Templates**
  - **Grouped Galleries (ON by default):** Multi-image Reddit galleries and Imgur albums are placed inside their own dedicated subfolder (`r_<subreddit>\<postId>_<title>\01.jpg`, `02.jpg`, ...) instead of loose images.
  - **Auto-Convert `.webp` → `.jpg` / `.png`** (optional in Settings, powered by native Windows WIC with FFmpeg fallback).
  - **MP4 Metadata Tagging:** Automatically embeds post title, `u/author`, `r/subreddit`, permalink, and post date via FFmpeg `-c copy` (zero quality loss).
  - **Custom Path Templates** with live single + gallery previews and original Reddit post timestamp preservation.
- **Dual-Layer Deduplication & Pro Engine**
  - **Exact SHA-256 + Perceptual 64-bit dHash:** Catches both byte-identical reposts AND re-compressed/resized visual reposts — and automatically upgrades lower-resolution duplicates when a higher-resolution copy arrives.
  - **Pause / Resume**, live **MB/s speed & ETA**, configurable **bandwidth cap (KB/s)**, and **Persistent Pending Queue** that resumes automatically across restarts.
  - **Smart Filters:** Include/exclude title keywords, flair match, min upvotes, max age (days), min width/height, orientation (`1080p Wallpaper` preset), media type, and NSFW.
- **Next-Gen Desktop UX**
  - **List & Visual Thumbnail Grid Views** for both the Active Queue and **Offline Downloaded Library** tab.
  - **Built-In Media Viewer (`Double-Click` / `Space` / `View`):** Non-modal, multi-monitor-aware viewer with EXIF auto-orientation, true pixel-accurate **Fit / 1:1 / Fit Width / Fit Height** modes, rotation without clipping (`[`/`]`), horizontal/vertical flip (`H`/`V`), clamped drag pan + interactive **Zoom Minimap**, **bidirectional 7-slide NAS prefetch cache** + instant thumbnail placeholders, lazy-loaded **Gallery & All-Items Filmstrip (`G`)**, native animated **GIF & inline MP4 player** (click-to-seek, `,`/`.` frame-stepping, `0.25×`–`2×` speed, volume slider), **borderless fullscreen (`F`/`F11`)** with auto-hiding cursor/arrows, **Delete/Recycle triage (`Del`)**, **Metadata Info HUD (`I`)**, and 1-click handoff to **Windows Photos (`Enter`)**.
  - **SQLite WAL History (`history.db`) & 5-Band O(1) dHash Index:** Fast delta commits and instant perceptual duplicate matching across tens of thousands of NAS files, plus async **Clean Empty Folders** in Settings.
  - **Built-In & Headless Web UI (Real-Time Bidirectional Sync & VPN/Mesh Support):** Enable the built-in Web UI in Settings (default port `8742`) to browse your library on phone/tablet/LAN or over VPN/Mesh networks (**NetBird, Tailscale, WireGuard, ZeroTier, OpenVPN**) with bind-to-VPN-only (`vpn` / `lan+vpn` / `iface:wt0`), cached thumbnails, HTTP `Range` MP4 streaming, touch-swipe Lightbox, remote downloading, live SSE sync with the Desktop app, Watchlist editing/sync, native OS folder browser, and salted PBKDF2-SHA256 username/password login.
  - **Native Cross-Platform Headless Server (`RedditMediaDownloader.Server`):** Run 24/7 natively on Linux, Windows, or macOS using direct paths (`--data-dir`, `--output-dir`, `--port`, `--bind vpn|lan+vpn|wt0|0.0.0.0`, `--list-interfaces`, `--set-user`, `--set-password`, plus `--print-systemd` / `--print-launchd`), or launch the Windows app headless with `RedditMediaDownloader.exe --headless`.
  - **Watchlists & Scheduled Auto-Sync**, **Clipboard Monitor**, **System Tray & Windows Notifications**, remembered screen-safe window bounds, and **DPAPI-encrypted** OAuth credentials.

## Reddit OAuth2 Setup (Recommended)

Reddit frequently returns `HTTP 403 Blocked` to unauthenticated `.json` requests. To use the official `oauth.reddit.com` API:

1. Visit `https://www.reddit.com/prefs/apps` while signed into Reddit and click **create another app...**
2. Choose **installed app** (no secret needed) or **web app** / **script**, and set redirect URI to `http://localhost:65010/callback`
3. Open **Settings** in Reddit Media Downloader, paste your **Client ID** (and **Client Secret** if applicable), and click **Sign In with Browser** (unlocks Saved/Upvoted/Multireddits) or **Test App-Only OAuth2**, then save.

## Build, Test & Single-File Publish

```powershell
dotnet build -c Release
dotnet test -c Release
dotnet run --project RedditMediaDownloader.App -c Release
```

Create a standalone single-file `.exe` or full Windows installer (`dist\`):

```powershell
.\publish-single-file.ps1 -SelfContained
.\build-release.ps1 -Version 3.4.0
```

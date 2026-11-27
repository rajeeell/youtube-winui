# FluentTube

A native Windows 11 YouTube client with browser-style tabs. Nothing in it uses Chromium or WebView2.

*FluentTube is an independent open-source project. It isn't affiliated with or endorsed by YouTube or Google.*

## Install

Download **`FluentTube-win-Setup.exe`** from the [latest release](https://github.com/rajeeell/youtube-winui/releases/latest)
and run it. FluentTube installs for your user account (no admin rights needed), adds itself to the Start menu
and desktop, and **updates itself** when a new version is released. Uninstall it from Settings → Apps.

> Windows SmartScreen may say "Windows protected your PC", because the installer isn't code-signed.
> Click **More info → Run anyway**.

Requires Windows 10 (19041) or Windows 11, x64.

## How it works

- **UI**: WinUI 3 / Windows App SDK (Mica, tabs in the title bar like Edge).
- **Playback**: Windows Media Foundation (`MediaPlayerElement`). YouTube serves HD video and audio as
  separate streams, so the app plays both on two `MediaPlayer`s locked to one `MediaTimelineController`
  clock. A custom chunked HTTP stream feeds them (YouTube cuts off long open-ended downloads).
  VP9/WebM is preferred because Media Foundation plays it reliably; up to 4K is available.
- **Public data** (search, video info, channels, playlists, streams): [YoutubeExplode](https://github.com/Tyrrrz/YoutubeExplode).
- **Your account** (subscriptions, liked videos, playlists, comments, like/subscribe): the official
  YouTube Data API v3 with Google sign-in.

## Build from source

Needs the .NET 10 SDK (`winget install Microsoft.DotNet.SDK.10`). To build and install it with a Start menu
shortcut in one step:

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

Or just build and run:

```powershell
dotnet build YouTubeApp -c Release -p:Platform=x64
```

```powershell
& ".\YouTubeApp\bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\FluentTube.exe"
```

## Releasing (maintainers)

Push a version tag, and GitHub Actions builds the installer and publishes the release
([`.github/workflows/release.yml`](.github/workflows/release.yml)). Installed copies update themselves.

```powershell
git tag v1.0.1; git push origin v1.0.1
```

## Signing in (one-time setup, about 3 minutes)

Google doesn't allow sign-in inside embedded app views, and every desktop app needs its own OAuth client.
So you create a free one yourself:

1. Open <https://console.cloud.google.com/> and create a project.
2. **APIs & Services → Library**: enable **YouTube Data API v3**.
3. **Google Auth Platform → Branding**: set an app name and your email.
4. **Audience**: choose **External**, then click **Publish app**. If you leave it in "Testing", Google expires
   your sign-in every 7 days.
5. **Clients → Create client → Desktop app**. Copy the Client ID and Client secret.
6. In the app, click the account icon (top right) → **Sign in with Google**, then paste the ID and secret.

Your browser opens once for Google's sign-in page. Google will warn that the app is unverified, which is
expected for a personal app: click **Advanced → Go to (your app name)**. After that the app keeps you signed in:
the refresh token is stored encrypted with Windows DPAPI in `%LOCALAPPDATA%\FluentTube.Data\auth`.

## Features

- **Player**: up to 4K, captions (including auto-generated and auto-translate), quality / speed / loop / autoplay
  in the gear menu, chapters on the seek bar, theater mode, miniplayer (always-on-top mini window), full screen,
  Up next countdown, keyboard media keys and the Windows media overlay.
- **Watch page**: Up next (YouTube's related videos), playlist queue with loop and shuffle, like/dislike, subscribe,
  share at the current time, save to Watch later or your playlists, clickable timestamps, chapter chips,
  comments with replies, sorting and posting.
- **Library**: watch history (resume where you left off, red progress bars on thumbnails, search, pause, clear),
  Watch later, liked videos, your playlists.
- **Channels**: banner, Videos / Playlists / About.
- **Search**: views and upload dates on results, YouTube's filters (upload date, duration, live, 4K, HD,
  subtitles, Creative Commons, sort by), Shorts in results.
- **Shorts**: vertical player with an endless feed. Scroll, use ↑/↓ or the arrow buttons; `/shorts/` links open here.
- **Live streams**: live playback with quality choice, and the live chat (read-only).
- **Comments**: readable without signing in (top comments + replies); sorting and posting when signed in.
- **Seek bar previews**: hover the seek bar for YouTube's thumbnail preview and chapter name.
- **Notifications**: a bell with new uploads from your subscriptions (checked every 15 minutes) and Windows
  desktop notifications that open the video when clicked.
- **Tabs**: browser-style, with restore of every tab and its playback position.

## Keyboard

| Action | How |
|---|---|
| New tab / close tab | `Ctrl+T` / `Ctrl+W` (or middle-click the tab) |
| Open in a background tab | `Ctrl+click` or middle-click any video, or right-click → Open in new tab |
| Switch tabs | `Ctrl+Tab`, `Ctrl+Shift+Tab`, `Ctrl+1…9` |
| Back / forward | `Alt+←/→`, mouse side buttons |
| Search or open a link | `Ctrl+L`, then type or paste any YouTube URL (video, shorts, playlist, channel, @handle) |
| Play / pause | `Space` or `K`, or click the video |
| Seek | `J` / `L` (±10 s), `←` / `→` (±5 s), `0`–`9` (jump to 0–90%), `,` / `.` (frame step) |
| Speed | `Shift+,` / `Shift+.` |
| Captions | `C` |
| Theater / miniplayer / full screen | `T` / `I` / `F` (or double-click); `Esc` to leave |
| Next / previous video | `Shift+N` / `Shift+P`, or your keyboard's media keys |
| Mute | `M` |

## Limits

- YouTube's personal home recommendations aren't available to other apps. The home page instead shows the
  latest uploads from your subscriptions, plus Trending.
- Your account's YouTube watch history and Watch Later can't be read by other apps, so this app keeps its own
  history and Watch Later on your PC.
- Sending live chat messages, and YouTube's own notification inbox (mentions, replies), need youtube.com's
  browser sign-in, which other apps can't use. The bell instead tracks new uploads from your subscriptions.
- Not built: community posts.
- Age-restricted or members-only videos may not play, since playback doesn't use your Google cookies.
- The Data API's free quota is 10,000 units a day, plenty for personal use. Search and playback don't use it.

Logs: `%LOCALAPPDATA%\FluentTube.Data\log.txt`.

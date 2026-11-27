# YouTube for Windows (WinUI 3, no Chromium)

A native WinUI 3 YouTube app with browser-style tabs. Nothing in it uses Chromium or WebView2:

- **UI**: WinUI 3 / Windows App SDK (Mica, tabs in the title bar like Edge).
- **Playback**: Windows Media Foundation (`MediaPlayerElement`). YouTube serves HD video and audio as
  separate streams, so the app plays both on two `MediaPlayer`s locked to one `MediaTimelineController`
  clock. A custom chunked HTTP stream feeds them (YouTube cuts off long open-ended downloads).
  VP9/WebM is preferred because Media Foundation plays it reliably; up to 4K is available.
- **Public data** (search, video info, channels, playlists, streams): [YoutubeExplode](https://github.com/Tyrrrz/YoutubeExplode).
- **Your account** (subscriptions, liked videos, playlists, comments, like/subscribe): the official
  YouTube Data API v3 with Google sign-in.

## Run

```powershell
dotnet build YouTubeApp -c Release -p:Platform=x64
```

```powershell
& ".\YouTubeApp\bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\YouTubeApp.exe"
```

Requires the .NET 10 SDK to build. The Windows App SDK runtime is bundled (self-contained), so nothing else
needs to be installed.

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
the refresh token is stored encrypted with Windows DPAPI in `%LOCALAPPDATA%\YouTubeApp\auth`.

## Using it

| Action | How |
|---|---|
| New tab | `Ctrl+T` or the **+** button |
| Close tab | `Ctrl+W`, middle-click the tab |
| Open video/channel in a background tab | `Ctrl+click` or middle-click it, or right-click → Open in new tab |
| Switch tabs | `Ctrl+Tab`, `Ctrl+Shift+Tab`, `Ctrl+1…9` |
| Back / forward | `Alt+←/→`, mouse side buttons |
| Search or open a link | `Ctrl+L`, then type a search or paste any YouTube URL (video, shorts, playlist, channel, @handle) |
| Play / pause | `Space` or `K`, or click the video |
| Seek | `J` / `L` (±10 s), `←` / `→` (±5 s) |
| Full screen | `F` or double-click the video; `Esc` to leave |
| Mute | `M` |

Open tabs, including each video's playback position, are restored the next time you start the app.
Default video quality, playback speed and per-video quality are in the player and account menus.

## Limits

- YouTube's personal home recommendations and watch history aren't available through the official API.
  The home page instead shows the latest uploads from your subscriptions, plus Trending.
- Watch Later can't be read through the API (Google removed it).
- Age-restricted or members-only videos may not play, since playback doesn't use your Google cookies.
- The Data API's free quota is 10,000 units a day, plenty for personal use. Search and playback don't use it.

Logs: `%LOCALAPPDATA%\YouTubeApp\log.txt`.

# FluentTube

A native Windows 11 YouTube client with browser-style tabs. Nothing in it uses Chromium or WebView2.

*FluentTube is an independent open-source project. It isn't affiliated with or endorsed by YouTube or Google.*

## Install

Download **`FluentTube-win-Setup.exe`** from the [latest release](https://github.com/rajeeell/youtube-winui/releases/latest)
and run it. FluentTube installs for your user account (no admin rights needed), adds itself to the Start menu
and desktop, and **updates itself** when a new version is released. Uninstall it from Settings → Apps.

> Windows SmartScreen may say "Windows protected your PC", because the installer isn't code-signed.
> Click **More info → Run anyway**.

Requires Windows 10 (19041) or Windows 11, x64. (Mica needs Windows 11; on Windows 10 the background is a solid colour.)

## What's new in 1.7.1

- **Post comments**: signed in, you can now post comments and sort them by newest. Google asks for this permission
  separately, once. If you signed in before 1.7.1, click **Allow FluentTube to post comments** under any video, or
  **Settings → Account → Posting comments**; you stay signed in if you cancel.
- **Shorts are easier to find**: the button next to the search box now says **Shorts**.

Recently added: **open YouTube links from other apps** (1.7.0, see
[Opening links from other apps](#opening-links-from-other-apps)), **search in Settings** (1.6.0), **ambient light** around the player, and memory that no longer grows with every video (1.5.0), **chapter keys** `Ctrl+←` / `Ctrl+→` (1.4.1), **Mica everywhere**, so your wallpaper's colours show softly behind every page (1.4.0), an **audio language** button for dubbed videos and much faster loading (1.3.3), and a full
**Settings** page with system tray support (1.3.1). See the [changelog](CHANGELOG.md) for everything.

## How it works

- **UI**: WinUI 3 / Windows App SDK (Mica across the whole window, tabs in the title bar like Edge).
- **Playback**: Windows Media Foundation (`MediaPlayerElement`). YouTube serves HD video and audio as
  separate streams, so the app plays both on two `MediaPlayer`s locked to one `MediaTimelineController`
  clock. A custom chunked HTTP stream feeds them (YouTube cuts off long open-ended downloads).
  VP9/WebM is preferred because Media Foundation plays it reliably; up to 4K is available.
- **Public data** (search, video info, channels, playlists, streams): [YoutubeExplode](https://github.com/Tyrrrz/YoutubeExplode).
- **Your account** (subscriptions, liked videos, playlists, like/subscribe): the official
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

Add the version's section to [`CHANGELOG.md`](CHANGELOG.md) (it becomes the release notes), update
[What's new](#whats-new-in-171), then push a version tag: GitHub Actions builds the installer and publishes the release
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
- **Audio language**: dubbed videos always start in their original language. The globe button in the player switches
  language, and Settings → Playback can prefer one (say, Hindi) whenever a video has it.
- **Watch page**: Up next (YouTube's related videos), playlist queue with loop and shuffle, like/dislike, subscribe,
  share at the current time, save to Watch later or your playlists, clickable timestamps, chapter chips,
  comments with replies.
- **Library**: watch history (resume where you left off, red progress bars on thumbnails, search, pause, clear),
  Watch later, liked videos, your playlists.
- **Channels**: banner, Videos / Playlists / About.
- **Search**: YouTube's suggestions as you type (can be turned off in Settings), views and upload dates on results, YouTube's filters (upload date, duration, live, 4K, HD,
  subtitles, Creative Commons, sort by), Shorts in results.
- **Shorts**: the **Shorts** button next to the search box opens a vertical player with an endless feed. Scroll, use ↑/↓ or the arrow buttons; `/shorts/` links open here.
- **Live streams**: live playback with quality choice, and the live chat (read-only).
- **Comments**: top comments with replies, no sign-in needed. Signed in, you can also post and sort by newest. That needs
  Google's permission to manage your YouTube comments, which also covers your videos, ratings and captions; FluentTube
  only reads and posts comments with it.
- **Ambient light**: the video's colours glow around the player, frame by frame. It decodes a tiny second copy of the
  video (a few MB), only while you can see it.
- **Mica**: the Windows 11 Mica effect behind every page, following your wallpaper and light/dark theme.
- **Seek bar previews**: hover the seek bar for YouTube's thumbnail preview and chapter name.
- **Notifications**: a bell with new uploads from your subscriptions and Windows desktop notifications that
  open the video when clicked. Optionally starts with Windows and keeps running in the system tray, so
  notifications arrive without the window open.
- **For you**: personal recommendations on the Home page, built from what you watch and like.
- **Links from other apps**: YouTube links clicked in WhatsApp, mail and so on can open here. Off until you turn it on.
- **Tabs**: browser-style, with restore of every tab and its playback position.
- **Settings** (`Ctrl+,` or account menu → Settings): theme (light / dark / Windows), Home section, search
  suggestions; default quality, speed, autoplay, resume and theater mode; caption language, size and lines
  with a live preview; notification check interval, sound, bell badge and a test notification; start with
  Windows and run in the tray; history, Watch later and "Not interested" controls; account, API credentials
  and updates.

## Opening links from other apps

1. **Settings → Links → Open YouTube links in FluentTube**: switch it on.
2. Windows' Default apps opens. Choose **FluentTube** for **HTTP** and **HTTPS**. Windows only lets you make this choice
   yourself, and it can't give an app just the YouTube links, so FluentTube is listed like a browser there.
3. Click a YouTube link in another app. The first time, FluentTube asks where to open it; tick **Always do this** to stop asking.

A small helper (`FluentTubeLink.exe`) receives the links. Videos, Shorts, live streams, playlists, channels, searches and the
home page can open in FluentTube, at the time in the link. Everything else goes to your browser unchanged, including YouTube
Music, YouTube Studio, community posts, clips, your private Watch Later and Liked lists, and channels whose handle isn't in
Latin letters. If FluentTube is missing or updating, YouTube links go to the browser too. The helper keeps no record of links.

Links you click *inside* a browser stay in that browser: browsers don't ask Windows about those. To undo it, choose your
browser again in Windows' Default apps and switch the setting off.

## Bring your YouTube history & Watch Later

YouTube doesn't let other apps read your watch history or Watch Later list, but Google lets you download them
yourself with **Google Takeout**. Do it once and FluentTube imports both:

1. In FluentTube, go to **Library** (books icon) → **Import from Google Takeout** → **Open Google Takeout**.
   (Or open [takeout.google.com with YouTube pre-selected](https://takeout.google.com/settings/takeout/custom/youtube).)
2. Click **All YouTube data included** and tick only **history** and **playlists**, then **OK**.
   This skips videos you've uploaded, so the file stays small (usually a few MB).
3. Click **Next step** → **Create export**. Google emails you a download link, usually within minutes
   (a very long history can take a few hours). The link works for a week.
4. Download the `.zip`, then in FluentTube click **Import from Google Takeout** → **I have the file** and pick it.

You get your recent watch history (up to 10,000 videos, with "watched" marks on thumbnails), your whole Watch
Later list, and much better **For you** recommendations. Ads YouTube showed you are left out. It's a one-time copy,
not a live sync: import a newer export whenever you like, and nothing gets duplicated.

## For you recommendations

YouTube keeps its own personal recommendations to itself, so FluentTube builds its own on **Home → For you**:

- It starts from the videos you've watched (in FluentTube, plus any Takeout import) and the videos you've liked,
  collects YouTube's related videos for each, and ranks them by how many of your videos point to them, how much
  you watch each channel, and whether you're subscribed. Fresh uploads from channels you watch are mixed in.
- Videos you've already watched are left out, and no single channel takes over the feed.
- Right-click any video → **Not interested** or **Don't recommend channel** to tune it. Undo those choices from
  the account menu → **Reset "Not interested" choices**.
- It refreshes every 30 minutes; press **F5** on Home to rebuild it now.

The related-video lookups are made anonymously (not tied to your Google account), and everything it learns from
stays on your PC.

## Keyboard

| Action | How |
|---|---|
| New tab / close tab | `Ctrl+T` / `Ctrl+W` (or middle-click the tab) |
| Open in a background tab | `Ctrl+click` or middle-click any video, or right-click → Open in new tab |
| Switch tabs | `Ctrl+Tab`, `Ctrl+Shift+Tab`, `Ctrl+1…9` |
| Back / forward | `Alt+←/→`, mouse side buttons |
| Search or open a link | `Ctrl+L`, then type or paste any YouTube URL (video, shorts, playlist, channel, @handle); `Ctrl+Enter` opens it in a new tab |
| Settings, search in settings | `Ctrl+,`, then `Ctrl+F` |
| Play / pause | `Space` or `K`, or click the video |
| Previous / next chapter | `Ctrl+←` / `Ctrl+→` |
| Seek | `J` / `L` (±10 s), `←` / `→` (±5 s), `0`–`9` (jump to 0–90%), `,` / `.` (frame step) |
| Speed | `Shift+,` / `Shift+.` |
| Captions on/off, bigger, smaller | `C`, `+`, `-` (size and lines shown are also in the gear menu → Subtitles/CC) |
| Theater / miniplayer / full screen | `T` / `I` / `F` (or double-click); `Esc` to leave |
| Next / previous video | `Shift+N` / `Shift+P`, or your keyboard's media keys |
| Mute | `M` |

## Limits

- YouTube's own personal recommendations aren't available to other apps, so **For you** is FluentTube's own
  (see above), next to your subscriptions feed and Trending.
- Your account's YouTube watch history and Watch Later can't be read live by other apps. FluentTube keeps its own
  history and Watch Later on your PC, and can import YouTube's through Google Takeout (see above).
- Sending live chat messages, and YouTube's own notification inbox (mentions, replies), need youtube.com's
  browser sign-in, which other apps can't use. The bell instead tracks new uploads from your subscriptions.
- Not built: community posts.
- Age-restricted or members-only videos may not play, since playback doesn't use your Google cookies.
- The Data API's free quota is 10,000 units a day, plenty for personal use. Search and playback don't use it.

Logs: `%LOCALAPPDATA%\FluentTube.Data\log.txt`.

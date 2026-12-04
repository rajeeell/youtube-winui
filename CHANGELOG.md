# Changelog

What changed in each version of FluentTube, newest first. Each version's section is also used as its
[release notes](https://github.com/rajeeell/youtube-winui/releases).

## 1.7.1 (2026-12-04)

### New
- **Post comments**: signed in, you can post comments and sort them by newest. Google asks for this permission separately.
  If you signed in before this version, click **Allow FluentTube to post comments** under any video, or **Settings →
  Account → Posting comments**. You stay signed in if you cancel, and FluentTube says so if the box for comments is left
  unticked on Google's page.

### Changed
- The Shorts button in the top bar, next to the search box, now says **Shorts** instead of being an icon alone.

### Fixed
- Signed in without that permission, every video first asked Google for its comments and was refused, then read them from
  youtube.com. It now reads them from youtube.com straight away.

## 1.7.0 (2026-12-01)

### New
- **Open YouTube links from other apps**: YouTube links clicked in WhatsApp, mail, Discord and other apps can open in
  FluentTube. It's off until you turn it on in Settings → Links and choose FluentTube in Windows' Default apps. It asks where
  to open each link until you tick "Always do this". Videos, Shorts, live streams, playlists, channels and searches open in a
  new tab at the time in the link; every other link goes to your browser unchanged. Links clicked inside a browser aren't
  affected.
- Pasting a YouTube search or home page link in the search box opens it, instead of searching for its text.

### Fixed
- Pasted links of these kinds weren't recognised: `/v/` and `youtube-nocookie.com` embeds, addresses in capital letters,
  videos with the time after a `#`, and embedded playlists.
- Anything that launched FluentTube again while it was still starting, like a click on a notification, was ignored.

## 1.6.0 (2026-11-30)

### New
- **Search in Settings**: a search bar that stays at the top of Settings and filters as you type (`Ctrl+F` to reach it, `Esc`
  to clear it). It looks through names, descriptions, the choices in dropdowns and everyday words: "quit" finds the
  system tray setting, "subs" finds captions, "dark mode" finds the theme.

## 1.5.0 (2026-11-30)

### New
- **Ambient light**: a glow in the video's colours around the player, changing with every frame, so flashes and cuts light
  up with the picture. Works on videos, Shorts and live streams, and finds the picture inside black bars. Set it to Off,
  Soft, Normal or Strong in the gear menu or Settings → Appearance. Flashing videos make it flash too, and it's off while
  Windows' animation effects are off.

### Fixed
- **Memory leak**: no video was ever fully released after you left it, so memory kept growing with every video watched.
  It now stays level.
- Starting at a saved position, or changing quality or audio language, could fail and reconnect a moment later (about
  one time in five on some PCs).
- Seeking while a download was still running could hand the decoder data from the wrong place.

## 1.4.1 (2026-11-30)

### New
- **Chapter keys**: `Ctrl+←` and `Ctrl+→` jump to the previous or next chapter, like on YouTube.

## 1.4.0 (2026-11-30)

### New
- **Mica everywhere**: the Windows 11 Mica effect now fills the whole window, so your wallpaper's colours show softly
  behind every page. Before, only the tab strip had it and the rest was solid grey. Works in light and dark.
- A changelog, and release notes on every release.

### Changed
- The selected tab is a light tint over the Mica instead of a grey block.
- Full screen and the miniplayer have a black background around the video.

## 1.3.3 (2026-11-30)

### New
- **Audio language button** (globe) in the player for dubbed videos, and a preferred audio language in Settings → Playback.

### Fixed
- Videos with many dubs took up to a minute to load. They now start in about 2 seconds.
- Dubbed videos could play in a random language. They start in their original language unless you choose otherwise.
- "Comments are turned off" on videos whose comments are on.
- The Google Takeout import stopped before saving Watch later.
- Reconnecting after a playback error lost your place and picked quality; needless reconnects after a slow load.
- Videos that failed to load, or that were only restored in a tab, changed your history and resume points.
- Playlists stopped in background tabs, and videos could start playing after hiding the app to the tray.
- A temporary Google error could sign you out.
- Damaged settings or history files were overwritten. A copy is now kept.

## 1.3.1 (2026-11-28)

### New
- **Settings page** (`Ctrl+,`): appearance, playback, captions, notifications, startup, privacy, account and updates.
- Start with Windows, and keep running in the system tray so notifications arrive with the window closed.
- Audio track choice in the gear menu.

## 1.2.4 (2026-11-28)

### New
- Caption size and number of lines, in the gear menu and with `+` / `-`.

### Fixed
- Takeout import: ads are left out of the watch history.

## 1.2.1 (2026-11-27)

### New
- Import your YouTube watch history and Watch later from Google Takeout.

### Fixed
- Player buttons that didn't respond, endless loading, and decoder errors.

## 1.1.0 (2026-11-27)

### New
- **For you** recommendations, built on your PC from what you watch and like.
- Only one copy of FluentTube runs at a time, and Google credentials are stored encrypted.

## 1.0.0 (2026-11-27)

First release: browser-style tabs, native playback up to 4K, Google sign-in, search with filters, channels, playlists,
comments, Shorts, live streams and chat, notifications, seek previews, installer and automatic updates.

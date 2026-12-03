# DownStream

DownStream is a browser extension that lets you download online videos in any codec the source makes available.

Pick the format you want, use a quality preset, or convert a video to ProRes for editing. You can also save just the audio as WAV or MP3.

## Screenshots

| Light mode | Dark mode |
| :---: | :---: |
| ![DownStream popup in Amber light mode showing video options and a completed download](docs/screenshots/downstream-light.png) | ![DownStream popup in Graphite dark mode showing video options and a completed download](docs/screenshots/downstream-dark.png) |

Example thumbnail courtesy of NASA Johnson Space Center. [The Blue Marble](https://science.nasa.gov/resource/the-blue-marble/)

## Download a video

1. Open DownStream and choose the video you want to save.
2. Open **Options** and choose a preset, or select **Check formats** to see the available resolutions, frame rates, codecs, and file types.
3. Select **Download video**. When it finishes, you can play the file or open its folder.

When DownStream detects a direct file, **Original file** saves it as delivered, even if the filename has an unfamiliar extension or none at all. Use **Download file** to save it, or choose a different preset under **Options**.

The **Source codecs** presets keep the original video codec. Choose H.264 with AAC in MP4, or H.265, AV1, or VP9 with audio in MKV. The **Video editing** preset converts video to ProRes 422 in MOV and saves PCM audio when available. The **Quality presets** let you set a resolution limit from 360p to 4K.

## Install on Windows

Requires Windows 10 or 11 x64. Download and extract the Windows ZIP from [Releases](https://github.com/technicallyalex/DownStream/releases), or [build it from source](#build-from-source). The first run needs internet access to download yt-dlp, FFmpeg, FFprobe, and Deno. Setup runs per user and leaves Windows PATH alone.

### Chrome, Edge, and Vivaldi

1. Open PowerShell in the extracted folder. Run `powershell -NoProfile -ExecutionPolicy Bypass -File .\Install.ps1 -Browser Chrome`. Use `Edge` or `Vivaldi` for those browsers. Omitting `-Browser` registers all supported browsers.
2. Open `chrome://extensions`, `edge://extensions`, or `vivaldi://extensions`. Turn on **Developer mode**, select **Load unpacked**, and choose the Chromium extension folder printed by setup. A fresh install uses `%LOCALAPPDATA%\StreamDock\extensions\chromium`.

### Firefox

**Firefox loads this as a temporary add-on.** Repeat step 2 after each browser restart. Persistent installation on release Firefox requires a signed build.

1. In PowerShell, run `powershell -NoProfile -ExecutionPolicy Bypass -File .\Install.ps1 -Browser Firefox` from the extracted folder.
2. Open `about:debugging#/runtime/this-firefox`, select **Load Temporary Add-on**, and open the Firefox manifest printed by setup.

Open the extension and check that its footer says **Companion connected** before trying a download.

Setup uses private copies of the tools by default and saves videos to your Windows Downloads folder. It preserves the registered download location and update feed when upgrading an existing install. You can pass `-YtDlp`, `-Ffmpeg`, or `-DownloadFolder`. See [Third-party notices](THIRD_PARTY_NOTICES.md) for the pinned builds, licenses, and source links.

### Use your own tools

Run the following commands from the extracted folder to use yt-dlp and FFmpeg from Windows PATH.

```powershell
$ytDlpPath = (Get-Command yt-dlp.exe -CommandType Application).Source
$ffmpegPath = (Get-Command ffmpeg.exe -CommandType Application).Source
powershell -NoProfile -ExecutionPolicy Bypass -File .\Install.ps1 -Browser Vivaldi -YtDlp $ytDlpPath -Ffmpeg $ffmpegPath
```

For merged downloads and post-processing, use an FFmpeg install that includes `ffprobe.exe` alongside `ffmpeg.exe`. DownStream remembers the selected paths and still installs its own Deno. Pass an empty value to either override to switch that tool back to DownStream's managed copy.

## Uninstall

Remove DownStream from your browser's extensions page, then run this command in PowerShell.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File "$env:LOCALAPPDATA\StreamDock\Uninstall.ps1"
```

The script removes the companion registrations, managed browser extension files, dependencies, and caches. It keeps your videos, external configuration, and any extension files you loaded from outside DownStream's install folder. Use `-Browser` to remove a specific registration, or `-KeepFiles` to unregister without cleaning the install folder. Chrome and Vivaldi share a companion registration. Uninstall keeps the shared files while another registration still uses them.

## Appearance and updates

- In **Settings**, choose **System**, **Light**, or **Dark**. The popup and toolbar icon follow that selection.
- Use **Check for updates** in **Settings**, or enable **Check automatically** for a daily check while the browser is running. The toolbar marks available updates. **Install update** verifies the package and updates the existing unpacked extension. In Chromium browsers, follow **Open Extensions** and click **Reload** on the DownStream card. Firefox reloads automatically. Browser settings, download paths, and local downloader configuration carry over.
- Run the installer from the newer ZIP when a release changes the dependency pins. The in-browser updater replaces the companion and extension files while retaining the installed tool paths.

## Troubleshooting downloads

- If a codec is unavailable, choose **Best available** or select a different format.
- If a download fails because its link or a segment is unavailable, use **Refresh source and retry**. If you picked an exact format, use **Refresh formats** and choose again. Restart playback and rescan if the source is still unavailable.
- If a video is missing, turn on **Stream detection** in **Settings**, then restart playback and rescan. This can find direct downloads and unprotected HLS or DASH streams. DownStream keeps detected links in the browser session and skips network detection in private windows.
- If a site requires sign-in, turn on **Use browser cookies on supported sites** and grant access for that site if prompted. DownStream uses matching cookies for format checks and downloads on the same HTTPS site. The companion removes its temporary cookie file after each operation.
- You can close the popup while a download runs. Keep the browser open until the queue finishes. When given a playlist link, DownStream downloads the first video. DownStream supports downloadable streams without DRM.

## Build from source

From the source directory, run `powershell -NoProfile -ExecutionPolicy Bypass -File .\Build.ps1`. It uses the Windows .NET Framework compiler and writes the companion, development extensions, and ZIP under `dist`.

To host updates, put `dist\DownStream-update.json` and the versioned ZIP at a location the companion can access, such as a public GitHub Release. Pass the feed URL to `Install.ps1 -UpdateFeed` when setting up the companion. For an extension loaded from a custom folder, pass that folder with `-ChromiumFolder` or `-FirefoxFolder` and keep it in place for future updates.

The Chromium package embeds a public key for a stable unpacked ID. For a future store build, register the actual store-assigned ID using `Install.ps1 -ChromiumId <id>`. Review each store's permissions and media policies before submitting. The included package is a local developer build. The host and browser extensions are unsigned.

[Release preparation guide](docs/releasing.md)

- [Chrome Native Messaging](https://developer.chrome.com/docs/extensions/develop/concepts/native-messaging)
- [Edge Native Messaging](https://learn.microsoft.com/en-us/microsoft-edge/extensions-chromium/developer-guide/native-messaging)
- [Firefox Native Messaging](https://developer.mozilla.org/en-US/docs/Mozilla/Add-ons/WebExtensions/Native_messaging)
- [yt-dlp documentation](https://github.com/yt-dlp/yt-dlp)

## Licensing

DownStream’s source is available for review on GitHub. A project license is pending. Setup obtains yt-dlp, FFmpeg, and Deno from their upstream publishers and saves their license files. [Third-party notices](THIRD_PARTY_NOTICES.md)

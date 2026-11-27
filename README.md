# DownStream

Download videos from the current browser tab with DownStream's local Windows companion. DownStream shows media sources, available formats, download progress, and finished file paths.

## Install on Windows

1. On x64 Windows 10 or 11, extract `DownStream-Windows.zip`.
2. Open PowerShell in the extracted folder. Run `powershell -NoProfile -ExecutionPolicy Bypass -File .\Install.ps1 -Browser Vivaldi`, or select `Chrome`, `Edge`, or `Firefox`. Omitting `-Browser` registers all supported browsers. The first run needs internet access to download yt-dlp, FFmpeg, FFprobe, and Deno into `%LOCALAPPDATA%\StreamDock\tools`. Setup works per user and leaves Windows PATH alone.
3. In Vivaldi, Chrome, or Edge, open `vivaldi://extensions`, `chrome://extensions`, or `edge://extensions`, turn on **Developer mode**, select **Load unpacked**, and use the Chromium extension path printed by setup. A fresh install uses `%LOCALAPPDATA%\StreamDock\extensions\chromium`. In Firefox, open `about:debugging#/runtime/this-firefox`, select **Load Temporary Add-on**, and use the Firefox manifest path printed by setup. Firefox's temporary add-on must be loaded again after restarting Firefox. A signed build is needed for persistent installation on release Firefox.
4. Open a video page and click the DownStream toolbar button. Choose a source card in **Video**, and select its thumbnail to enlarge it. Open **Options** to choose a preset or populate the **Formats** dropdown. Select **Download video** when ready. Completed downloads offer **Play** and **Show in folder**. Open **Settings** from the bottom bar.

Setup uses private copies of the tools by default and saves videos to your Windows Downloads folder. It preserves the registered download location and update feed when upgrading an existing install. You can pass `-YtDlp`, `-Ffmpeg`, or `-DownloadFolder`. See [Third-party notices](THIRD_PARTY_NOTICES.md) for the pinned builds, licenses, and source links.

To use executables already available on PATH, run this from the extracted folder:

```powershell
$ytDlpPath = (Get-Command yt-dlp.exe -CommandType Application).Source
$ffmpegPath = (Get-Command ffmpeg.exe -CommandType Application).Source
powershell -NoProfile -ExecutionPolicy Bypass -File .\Install.ps1 -Browser Vivaldi -YtDlp $ytDlpPath -Ffmpeg $ffmpegPath
```

For merged downloads and post-processing, use an FFmpeg install that includes `ffprobe.exe` alongside `ffmpeg.exe`. DownStream remembers the selected paths and still installs its own Deno. Pass an empty value to either override to switch that tool back to DownStream's managed copy.

## Uninstall

Remove DownStream from your browser's extensions page, then run:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File "$env:LOCALAPPDATA\StreamDock\Uninstall.ps1"
```

The script removes the companion registrations, managed browser extension files, dependencies, and caches. It keeps your videos, external configuration, and any extension files you loaded from outside DownStream's install folder. Use `-Browser` to remove a specific registration, or `-KeepFiles` to unregister without cleaning the install folder. Chrome and Vivaldi share a companion registration. Uninstall keeps the shared files while another registration still uses them.

## Appearance and updates

- In **Settings**, choose **System**, **Light**, or **Dark**. The popup and toolbar icon follow that selection.
- Use **Check for updates** in **Settings**, or enable **Check automatically** for a daily check while the browser is running. The toolbar marks available updates. **Install update** verifies the package and updates the existing unpacked extension. In Chromium browsers, follow **Open Extensions** and click **Reload** on the DownStream card. Firefox reloads automatically. Browser settings, download paths, and local downloader configuration carry over.
- Build.ps1 creates `dist\DownStream-update.json` and a versioned package beside it. For GitHub hosting, attach both files to a GitHub Release and configure `-UpdateFeed` at companion setup using the release asset URL, such as `https://github.com/OWNER/REPO/releases/latest/download/DownStream-update.json`. Builds do not publish releases.
- Keep the unpacked extension folder in the same location. When registering a companion for an extension loaded from a different directory, use `-ChromiumFolder` or `-FirefoxFolder` to pass that directory to Install.ps1. Use `-UpdateFeed` to configure an initial release manifest during setup.
- Run the installer from the newer ZIP when a release changes the dependency pins. The in-browser updater replaces the companion and extension files while retaining the installed tool paths.

## Sources and downloads

- **Video editing** converts the source to ProRes 422 in a MOV file with PCM audio when available. It requires FFmpeg and usually creates a larger file.
- **Source codecs** selects H.264 with AAC in MP4, or H.265, AV1, or VP9 with audio in MKV. These presets copy the available streams without re-encoding. If the selected codec is unavailable, choose **Best available** or check the source's formats.
- **Quality presets** cap video resolution from 360p to 4K. **Audio only** offers best available audio, WAV, and MP3.
- Start with **Current page** on sites yt-dlp supports. DownStream also checks HTML video elements for direct media URLs. The selected source shows a frame or poster when the browser can identify and display one.
- For native Reddit videos, DownStream selects the post’s media stream when it can match it. The download uses the post title and media ID.
- Open **Settings** and turn on **Stream detection** to find unprotected HLS and DASH manifests and direct media on third-party CDNs. This optional permission covers HTTP and HTTPS sites. Reload or restart the player if the manifest loaded before the permission was granted. DownStream keeps up to 30 recent media URLs per tab in browser-session storage and clears them on navigation, tab close, or permission removal. It ignores private-window network observations.
- Choose the detected manifest, the embedded player page, or the current page if a direct URL fails. Signed URLs can expire. For sites that require a signed-in session, turn on **Use browser cookies on supported sites** in **Settings**. This preference applies across sites. Choose **Allow on this site** if browser permission is still needed. DownStream retrieves matching cookies from the active tab's cookie store during format checks and downloads for sources on the current HTTPS origin. The Windows companion removes its temporary cookie file after each operation. DRM playback and screen recording are outside scope.
- A job downloads one video, or the first video for a playlist-only URL. Jobs run one at a time per connected browser. You can close the popup during a download. Closing the browser, disabling the extension, or reloading the extension stops its queue. Canceling a job can leave a partial file for yt-dlp to resume.
- The companion exchanges JSON with the extension through browser Native Messaging. It launches the selected local yt-dlp executable directly and does not listen on a local HTTP port. Media requests go from yt-dlp to the applicable site or CDN.

## Build from source

From the source directory, run `powershell -NoProfile -ExecutionPolicy Bypass -File .\Build.ps1`. It uses the Windows .NET Framework compiler and writes the companion, development extensions, and ZIP under `dist`.

The Chromium package embeds a public key for a stable unpacked ID. For a future store build, register the actual store-assigned ID using `Install.ps1 -ChromiumId <id>`. Review each store's permissions and media policies before submitting. The included package is a local developer build. The host and browser extensions are unsigned.

- [Chrome Native Messaging](https://developer.chrome.com/docs/extensions/develop/concepts/native-messaging)
- [Edge Native Messaging](https://learn.microsoft.com/en-us/microsoft-edge/extensions-chromium/developer-guide/native-messaging)
- [Firefox Native Messaging](https://developer.mozilla.org/en-US/docs/Mozilla/Add-ons/WebExtensions/Native_messaging)
- [yt-dlp documentation](https://github.com/yt-dlp/yt-dlp)

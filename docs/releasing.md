# Preparing a DownStream release

Build from a clean checkout on x64 Windows with Windows PowerShell 5.1. The release version comes from `extension/manifest.json`.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Build.ps1 -OutputDirectory .\dist\release
```

The build produces `DownStream-<version>-Windows.zip` and `DownStream-update.json`. The feed references the exact ZIP filename and its SHA-256 digest. Keep the two files together.

1. Extract the ZIP in a fresh Windows user profile or test VM. Run the installer, load the unpacked extension, and make a test download. Confirm that the installer verifies the dependencies and saves their notices. Check that uninstall preserves the downloaded file.
2. Draft a GitHub Release for the matching `v<version>` tag. Attach the versioned ZIP and update feed. The separate `DownStream-Windows.zip` file is a local convenience copy.
3. Before publishing, confirm the project's distribution terms and agree on whether the release should be marked as a prerelease. The package contains the extension, companion, and installer. The installer fetches third-party tools from their upstream publishers. [Third-party notices](../THIRD_PARTY_NOTICES.md)
4. After publication, verify that the ZIP and feed can be downloaded without signing in. Compare the downloaded ZIP's SHA-256 digest with the feed.

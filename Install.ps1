[CmdletBinding()]
param(
    [ValidateSet('Chrome', 'Edge', 'Vivaldi', 'Firefox')]
    [string[]] $Browser = @('Chrome', 'Edge', 'Vivaldi', 'Firefox'),
    [string] $YtDlp,
    [string] $Ffmpeg,
    [string] $ConfigPath,
    [string] $DownloadFolder,
    [string] $UpdateFeed,
    [string] $ChromiumFolder,
    [string] $FirefoxFolder,
    [ValidatePattern('^[a-p]{32}$')]
    [string] $ChromiumId = 'ljiafecndbjopeokpifmnlgahfcjjpoa'
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Setup.Common.ps1')
. (Join-Path $PSScriptRoot 'Setup.Dependencies.ps1')

$architecture = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
if ($architecture -ne 'AMD64') { throw 'This DownStream installer supports x64 Windows.' }

$package = $PSScriptRoot
$binary = Join-Path $package 'companion\StreamDock.Host.exe'
if (-not (Test-Path -LiteralPath $binary -PathType Leaf)) {
    $package = Join-Path $PSScriptRoot 'dist\package'
    $binary = Join-Path $package 'companion\StreamDock.Host.exe'
}
if (-not (Test-Path -LiteralPath $binary -PathType Leaf)) { throw 'Run Build.ps1 or extract the complete Windows ZIP first.' }
foreach ($family in 'chromium', 'firefox') {
    if (-not (Test-Path -LiteralPath (Join-Path $package "$family\manifest.json") -PathType Leaf)) {
        throw "The Windows ZIP is missing its $family extension."
    }
}

function Resolve-SetupFile([string] $Path, [string] $Parameter) {
    $file = Get-Item -LiteralPath $Path
    if ($file.PSIsContainer) { throw "Supply a file for -$Parameter." }
    return $file.FullName
}

function Get-RegisteredSettings {
    foreach ($target in $targets) {
        $manifest = (Get-Item -LiteralPath $registry[$target] -ErrorAction SilentlyContinue)
        if (-not $manifest) { continue }
        $manifestPath = $manifest.GetValue('')
        if (-not (Test-DownStreamChild $root $manifestPath)) { continue }
        $directory = Split-Path -Parent $manifestPath
        if ((Split-Path -Parent $directory) -ne $root -or (Split-Path -Leaf $directory) -notmatch '^[0-9a-f]{16}$') { continue }
        Assert-NoReparsePoint $directory
        $settings = Join-Path $directory 'settings.json'
        Assert-NoReparsePoint $settings
        if (Test-Path -LiteralPath $settings -PathType Leaf) {
            return Get-Content -LiteralPath $settings -Raw | ConvertFrom-Json
        }
    }
}

function Install-BrowserFiles([string] $Family, [string] $Path) {
    $source = Join-Path $package $Family
    $explicitFolder = [bool] $Path
    if (-not $Path) {
        $Path = $previous.("${Family}Folder")
        if (-not $Path -or -not (Test-Path -LiteralPath (Join-Path $Path 'manifest.json') -PathType Leaf)) {
            $Path = Join-Path $root "extensions\$Family"
        }
    }
    $Path = [IO.Path]::GetFullPath($Path)
    $managed = $Path -eq (Join-Path $root "extensions\$Family")
    if ($managed) {
        Assert-NoReparsePoint (Join-Path $root 'extensions')
        Assert-NoReparsePoint $Path
        New-Item -ItemType Directory -Path $Path -Force | Out-Null
        $files = Get-ChildItem -LiteralPath $source -File
        foreach ($file in $files) { Assert-NoReparsePoint (Join-Path $Path $file.Name) }
        $files | Copy-Item -Destination $Path -Force
    } elseif ($explicitFolder -and -not (Test-Path -LiteralPath (Join-Path $Path 'manifest.json') -PathType Leaf)) {
        throw "No extension manifest found in $Path."
    }
    return $Path
}

$root = Get-DownStreamRoot
Assert-NoReparsePoint $root
New-Item -ItemType Directory -Path $root -Force | Out-Null
$registry = Get-DownStreamRegistrations
$targets = @(Get-DownStreamTargets $Browser)
$lock = Open-DownStreamLock $root
try {
    $previous = Get-RegisteredSettings
    if (-not $PSBoundParameters.ContainsKey('UpdateFeed')) { $UpdateFeed = $previous.updateFeed }
    if (-not $PSBoundParameters.ContainsKey('ConfigPath')) { $ConfigPath = $previous.config }
    if (-not $PSBoundParameters.ContainsKey('YtDlp')) { $YtDlp = $previous.ytDlpOverride }
    if (-not $PSBoundParameters.ContainsKey('Ffmpeg')) { $Ffmpeg = $previous.ffmpegOverride }
    if (-not $PSBoundParameters.ContainsKey('ChromiumId') -and $previous.chromiumId -match '^[a-p]{32}$') {
        $ChromiumId = $previous.chromiumId
    }
    if (-not $DownloadFolder) { $DownloadFolder = $previous.outputFolder }
    if (-not $DownloadFolder) {
        $shellFolders = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders'
        $DownloadFolder = Get-ItemPropertyValue -LiteralPath $shellFolders -Name '{374DE290-123F-4565-9164-39C4925E467B}' -ErrorAction SilentlyContinue
        if (-not $DownloadFolder) { $DownloadFolder = Join-Path ([Environment]::GetFolderPath('UserProfile')) 'Downloads' }
    }
    $DownloadFolder = [IO.Path]::GetFullPath([Environment]::ExpandEnvironmentVariables($DownloadFolder))
    if ($DownloadFolder.TrimEnd('\') -eq $root -or (Test-DownStreamChild $root $DownloadFolder)) {
        throw 'Choose a download folder outside DownStream installation files.'
    }
    if ($YtDlp) { $YtDlp = Resolve-SetupFile $YtDlp 'YtDlp' }
    if ($Ffmpeg) { $Ffmpeg = Resolve-SetupFile $Ffmpeg 'Ffmpeg' }
    if ($ConfigPath) { $ConfigPath = Resolve-SetupFile $ConfigPath 'ConfigPath' }

    $tools = Join-Path $root 'tools'
    Assert-NoReparsePoint $tools
    New-Item -ItemType Directory -Path $tools -Force | Out-Null
    $dependencies = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'dependencies.json') -Raw | ConvertFrom-Json
    $toolsByName = @{}
    if ($YtDlp) { $toolsByName['yt-dlp'] = $YtDlp }
    if ($Ffmpeg) { $toolsByName['ffmpeg'] = $Ffmpeg }
    foreach ($dependency in $dependencies) {
        if (-not $toolsByName.ContainsKey($dependency.name)) {
            $toolsByName[$dependency.name] = Get-ManagedTool $tools $dependency
        }
    }

    $hash = (Get-FileHash -LiteralPath $binary -Algorithm SHA256).Hash
    $install = Join-Path $root $hash.Substring(0, 16)
    Assert-NoReparsePoint $install
    New-Item -ItemType Directory -Path $install -Force | Out-Null
    $exe = Join-Path $install 'StreamDock.Host.exe'
    Assert-NoReparsePoint $exe
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { Copy-Item -LiteralPath $binary -Destination $exe }
    if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -ne $hash) { throw 'Companion checksum mismatch.' }
    $ChromiumFolder = Install-BrowserFiles 'chromium' $ChromiumFolder
    $FirefoxFolder = Install-BrowserFiles 'firefox' $FirefoxFolder
    foreach ($name in 'Uninstall.ps1', 'Setup.Common.ps1', 'THIRD_PARTY_NOTICES.md') {
        $destination = Join-Path $root $name
        Assert-NoReparsePoint $destination
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $destination -Force
    }

    Write-SetupJson (Join-Path $install 'settings.json') @{
        ytDlp = $toolsByName['yt-dlp']
        ffmpeg = $toolsByName['ffmpeg']
        ytDlpOverride = $YtDlp
        ffmpegOverride = $Ffmpeg
        deno = $toolsByName['deno']
        cache = Join-Path $root 'cache'
        config = $ConfigPath
        outputFolder = $DownloadFolder
        installerPath = $PSCommandPath
        updateFeed = $UpdateFeed
        chromiumFolder = $ChromiumFolder
        chromiumId = $ChromiumId
        firefoxFolder = $FirefoxFolder
    }

    foreach ($target in $targets) {
        $manifest = @{
            name = 'com.streamdock.downloader'
            description = 'DownStream local yt-dlp companion'
            path = $exe
            type = 'stdio'
        }
        if ($target -eq 'Firefox') { $manifest.allowed_extensions = @('streamdock@local.media') }
        else { $manifest.allowed_origins = @("chrome-extension://$ChromiumId/") }
        $manifestPath = Join-Path $install "$target.json"
        Write-SetupJson $manifestPath $manifest
        $key = $registry[$target]
        New-Item -Path $key -Force | Out-Null
        Set-Item -LiteralPath $key -Value $manifestPath
        if ($target -eq 'Chrome') { Write-Host 'Registered Chrome and Vivaldi' }
        else { Write-Host "Registered $target" }
    }
} finally {
    $lock.Dispose()
}
Write-Host "Chromium extension: $ChromiumFolder"
Write-Host "Firefox manifest: $(Join-Path $FirefoxFolder 'manifest.json')"
Write-Host "Download folder: $DownloadFolder"
Write-Host "Uninstaller: $(Join-Path $root 'Uninstall.ps1')"

function Get-DownStreamRoot {
    return [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'StreamDock'))
}

function Test-DownStreamChild([string] $Root, [string] $Path) {
    return $Path -and [IO.Path]::IsPathRooted($Path) -and
        [IO.Path]::GetFullPath($Path).StartsWith($Root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)
}

function Assert-NoReparsePoint([string] $Path) {
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "DownStream setup cannot manage a linked path: $Path"
    }
}

function Assert-RegularTree([string] $Path) {
    Assert-NoReparsePoint $Path
    foreach ($item in (Get-ChildItem -LiteralPath $Path -Force)) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "DownStream setup cannot manage a linked path: $($item.FullName)"
        }
        if ($item.PSIsContainer) { Assert-RegularTree $item.FullName }
    }
}

function Get-DownStreamRegistrations {
    return [ordered]@{
        Chrome = 'HKCU:\Software\Google\Chrome\NativeMessagingHosts\com.streamdock.downloader'
        Edge = 'HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\com.streamdock.downloader'
        Firefox = 'HKCU:\Software\Mozilla\NativeMessagingHosts\com.streamdock.downloader'
    }
}

function Get-DownStreamTargets([string[]] $Browser) {
    $Browser | ForEach-Object { if ($_ -eq 'Vivaldi') { 'Chrome' } else { $_ } } | Select-Object -Unique
}

function Open-DownStreamLock([string] $Root) {
    $path = Join-Path $Root '.update-lock'
    Assert-NoReparsePoint $path
    try {
        return [IO.File]::Open($path, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::Write, [IO.FileShare]::None)
    } catch [IO.IOException] {
        throw 'Another DownStream install, update, or uninstall is in progress.'
    }
}

function Write-SetupJson([string] $Path, $Value) {
    $temp = "$Path.$([guid]::NewGuid()).tmp"
    $backup = "$temp.bak"
    Assert-NoReparsePoint $Path
    try {
        [IO.File]::WriteAllText($temp, ($Value | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding($false)))
        if ([IO.File]::Exists($Path)) { [IO.File]::Replace($temp, $Path, $backup) }
        else { [IO.File]::Move($temp, $Path) }
    } finally {
        [IO.File]::Delete($temp)
        [IO.File]::Delete($backup)
    }
}

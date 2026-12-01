[CmdletBinding()]
param([string] $OutputDirectory = (Join-Path $PSScriptRoot 'dist'))

$ErrorActionPreference = 'Stop'
$output = [IO.Path]::GetFullPath($OutputDirectory)
$dist = Join-Path $output 'package'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) {
    throw 'The Windows .NET Framework 4.x C# compiler is required.'
}
foreach ($name in 'companion', 'chromium', 'firefox') {
    New-Item -ItemType Directory -Path (Join-Path $dist $name) -Force | Out-Null
}

$executable = Join-Path $dist 'companion\StreamDock.Host.exe'
$archiveFiles = [ordered]@{ 'companion/StreamDock.Host.exe' = $executable }
$compilerArgs = @('/nologo', '/target:exe', '/optimize+', '/platform:anycpu', '/reference:System.Web.Extensions.dll',
    '/reference:System.IO.Compression.dll', '/reference:System.Net.Http.dll', "/out:$executable")
$compilerArgs += (Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'native') -Filter '*.cs' -File).FullName
& $compiler @compilerArgs
if ($LASTEXITCODE -ne 0) { throw 'The companion failed to compile.' }

Add-Type -AssemblyName System.Drawing
$source = Join-Path $PSScriptRoot 'extension'
$encoding = New-Object Text.UTF8Encoding($false)
foreach ($name in 'chromium', 'firefox') {
    $folder = Join-Path $dist $name
    $browserFiles = Get-ChildItem -LiteralPath $source -File |
        Where-Object { $_.Name -ne 'manifest.json' -and ($name -eq 'chromium' -or $_.Name -notin 'theme.html', 'theme.js') }
    foreach ($file in $browserFiles) {
        $destination = Join-Path $folder $file.Name
        Copy-Item -LiteralPath $file.FullName -Destination $destination -Force
        $archiveFiles["$name/$($file.Name)"] = $destination
    }
    $manifest = Get-Content -LiteralPath (Join-Path $source 'manifest.json') -Raw | ConvertFrom-Json
    if ($name -eq 'chromium') {
        $manifest | Add-Member -NotePropertyName key -NotePropertyValue 'MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEApJIlNKX88txiY3ggwXcIDQ2nfHzfB3OGreIqB42QDBul6d8lQguqV0LAc0mCrTp+7+w1s9H888ciyUwnLRIB6TP473GcCn9auS/+ecwc3Y8xk/+3i991HXjO1FSe+kr0XbZ/JXCth88GfNjrLLBpk0QhXqagb060416agKkAnQZJEoj80DWsyfTNkzkwpSQmYimZQ0a8QckJNwCyM95C6vDgVL4AXmzUlqqb2y0XhB7y7WJiI1GTo7yHBgfw6fIsR1ToGxIaia0OyGEXpC3EYNkyIUdLwxYjJW303Tcp17t2WaHPVfQ36Xw1pyiyuqqKeD1mfHta9xyLZHjlWA69rwIDAQAB'
        $manifest | Add-Member -NotePropertyName minimum_chrome_version -NotePropertyValue '109'
        $manifest.permissions = @($manifest.permissions) + 'offscreen'
    } else {
        $manifest.background = @{ scripts = @('detection.js', 'updates.js', 'background.js') }
        $manifest | Add-Member -NotePropertyName browser_specific_settings -NotePropertyValue @{
            gecko = @{
                id = 'streamdock@local.media'
                strict_min_version = '128.0'
                data_collection_permissions = @{ required = @('none') }
            }
        }
    }
    $icons = @{}
    foreach ($size in 16, 32, 48, 128) {
        $icons[[string]$size] = "icon-$size.png"
    }
    $variants = @(
        @{ Prefix = 'icon-'; Source = 'downstream-glass-graphite.png' },
        @{ Prefix = 'icon-amber-'; Source = 'downstream-glass-amber.png' }
    )
    foreach ($variant in $variants) {
        $artwork = [Drawing.Image]::FromFile((Join-Path $PSScriptRoot "design\$($variant.Source)"))
        try {
            foreach ($size in 16, 32, 48, 128) {
                $iconName = "$($variant.Prefix)$size.png"
                $bitmap = New-Object Drawing.Bitmap($size, $size)
                $graphics = [Drawing.Graphics]::FromImage($bitmap)
                try {
                    $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                    $graphics.CompositingMode = [Drawing.Drawing2D.CompositingMode]::SourceCopy
                    $graphics.DrawImage($artwork, 0, 0, $size, $size)
                    $iconPath = Join-Path $folder $iconName
                    $bitmap.Save($iconPath, [Drawing.Imaging.ImageFormat]::Png)
                    $archiveFiles["$name/$iconName"] = $iconPath
                } finally {
                    $graphics.Dispose()
                    $bitmap.Dispose()
                }
            }
        } finally {
            $artwork.Dispose()
        }
    }
    $manifest | Add-Member -NotePropertyName icons -NotePropertyValue $icons
    $manifest.action | Add-Member -NotePropertyName default_icon -NotePropertyValue $icons
    if ($name -eq 'firefox') {
        # Firefox's dark/light keys describe toolbar text color.
        $themeIcons = @(16, 32 | ForEach-Object { @{ size = $_; dark = "icon-amber-$_.png"; light = "icon-$_.png" } })
        $manifest.action | Add-Member -NotePropertyName theme_icons -NotePropertyValue $themeIcons
    }
    $manifestPath = Join-Path $folder 'manifest.json'
    [IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 8), $encoding)
    $archiveFiles["$name/manifest.json"] = $manifestPath
}

$setupFiles = @('Install.ps1', 'Uninstall.ps1', 'Setup.Common.ps1', 'Setup.Dependencies.ps1',
    'dependencies.json', 'README.md', 'THIRD_PARTY_NOTICES.md')
foreach ($name in $setupFiles) {
    $destination = Join-Path $dist $name
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $destination -Force
    $archiveFiles[$name] = $destination
}
$screenshots = Join-Path $dist 'docs\screenshots'
New-Item -ItemType Directory -Path $screenshots -Force | Out-Null
foreach ($name in 'downstream-light.png', 'downstream-dark.png') {
    $destination = Join-Path $screenshots $name
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "docs\screenshots\$name") -Destination $destination -Force
    $archiveFiles["docs/screenshots/$name"] = $destination
}
$releaseGuide = Join-Path $dist 'docs\releasing.md'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'docs\releasing.md') -Destination $releaseGuide -Force
$archiveFiles['docs/releasing.md'] = $releaseGuide
$version = (Get-Content -LiteralPath (Join-Path $source 'manifest.json') -Raw | ConvertFrom-Json).version
$archiveName = "DownStream-$version-Windows.zip"
$package = Join-Path $output $archiveName
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$temporaryPackage = "$package.$([guid]::NewGuid()).tmp"
try {
    $zip = [IO.Compression.ZipFile]::Open($temporaryPackage, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($entry in $archiveFiles.GetEnumerator()) {
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $entry.Value, $entry.Key) | Out-Null
        }
    } finally {
        $zip.Dispose()
    }
    if ([IO.File]::Exists($package)) { [IO.File]::Replace($temporaryPackage, $package, "$temporaryPackage.bak") }
    else { [IO.File]::Move($temporaryPackage, $package) }
} finally {
    [IO.File]::Delete($temporaryPackage)
    [IO.File]::Delete("$temporaryPackage.bak")
}
Copy-Item -LiteralPath $package -Destination (Join-Path $output 'DownStream-Windows.zip') -Force
$feed = @{
    product = 'DownStream'
    version = $version
    package = $archiveName
    sha256 = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash
} | ConvertTo-Json
$feedPath = Join-Path $output 'DownStream-update.json'
$nextFeed = "$feedPath.$([guid]::NewGuid()).tmp"
try {
    [IO.File]::WriteAllText($nextFeed, $feed, $encoding)
    if ([IO.File]::Exists($feedPath)) {
        [IO.File]::Replace($nextFeed, $feedPath, "$nextFeed.bak")
    } else {
        [IO.File]::Move($nextFeed, $feedPath)
    }
} finally {
    [IO.File]::Delete($nextFeed)
    [IO.File]::Delete("$nextFeed.bak")
}
Write-Host "Built $package"

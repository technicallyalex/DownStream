[CmdletBinding(SupportsShouldProcess)]
param(
    [ValidateSet('Chrome', 'Edge', 'Vivaldi', 'Firefox')]
    [string[]] $Browser = @('Chrome', 'Edge', 'Vivaldi', 'Firefox'),
    [switch] $KeepFiles
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Setup.Common.ps1')
$root = Get-DownStreamRoot
$registry = Get-DownStreamRegistrations
$targets = @(Get-DownStreamTargets $Browser)
Assert-NoReparsePoint $root
$lock = if (-not $WhatIfPreference -and (Test-Path -LiteralPath $root -PathType Container)) {
    Open-DownStreamLock $root
}
$removedFiles = $false
try {
    $remaining = @()
    foreach ($target in $registry.Keys) {
        $key = $registry[$target]
        $registration = Get-Item -LiteralPath $key -ErrorAction SilentlyContinue
        if (-not $registration) { continue }
        $path = $registration.GetValue('')
        if ($target -in $targets -and (Test-DownStreamChild $root $path)) {
            if ($PSCmdlet.ShouldProcess($target, 'Remove DownStream registration')) {
                Remove-Item -LiteralPath $key
                continue
            }
            if ($WhatIfPreference) { continue }
        }
        $remaining += $target
    }
    if ($KeepFiles -or $remaining.Count -gt 0 -or -not (Test-Path -LiteralPath $root -PathType Container)) {
        if ($remaining.Count -gt 0) { Write-Host "Retaining shared installation files for $($remaining -join ', ')." }
        return
    }

    $directories = foreach ($name in 'tools', 'extensions', 'cache') {
        $path = Join-Path $root $name
        if (Test-Path -LiteralPath $path -PathType Container) { Get-Item -LiteralPath $path -Force }
    }
    $companions = @(Get-ChildItem -LiteralPath $root -Directory -Force | Where-Object { $_.Name -match '^[0-9a-f]{16}$' })
    $directories = @($directories | Where-Object { $_ }) + $companions
    foreach ($directory in $directories) {
        if (-not (Test-DownStreamChild $root $directory.FullName)) { throw 'Invalid uninstall path.' }
        Assert-RegularTree $directory.FullName
    }
    foreach ($companion in $companions) {
        $settingsFile = Join-Path $companion.FullName 'settings.json'
        if (-not (Test-Path -LiteralPath $settingsFile -PathType Leaf)) { continue }
        $settings = Get-Content -LiteralPath $settingsFile -Raw | ConvertFrom-Json
        if ($settings.outputFolder -and ($settings.outputFolder.TrimEnd('\') -eq $root -or
                (Test-DownStreamChild $root $settings.outputFolder))) {
            Write-Warning "Installation files were retained because downloads may be stored in $($settings.outputFolder)."
            return
        }
    }
    if ($PSCmdlet.ShouldProcess($root, 'Remove DownStream installation files')) {
        foreach ($directory in $directories) { Remove-Item -LiteralPath $directory.FullName -Recurse -Force }
        foreach ($name in 'Uninstall.ps1', 'Setup.Common.ps1', 'THIRD_PARTY_NOTICES.md') {
            $path = Join-Path $root $name
            if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path -Force }
        }
        $removedFiles = $true
    }
} finally {
    if ($lock) { $lock.Dispose() }
}
if ($removedFiles) {
    [IO.File]::Delete((Join-Path $root '.update-lock'))
    if (-not (Get-ChildItem -LiteralPath $root -Force)) { [IO.Directory]::Delete($root) }
    Write-Host 'Removed the Windows companion, managed extension files, and tools. Downloaded media is retained.'
}

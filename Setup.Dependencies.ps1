function Save-VerifiedDownload([string] $Url, [string] $Hash, [string] $Path) {
    if (([uri] $Url).Scheme -ne 'https' -or $Hash -notmatch '^[a-fA-F0-9]{64}$') {
        throw "Invalid dependency metadata for $Url"
    }
    $ProgressPreference = 'SilentlyContinue'
    $previousProtocols = [Net.ServicePointManager]::SecurityProtocol
    try {
        [Net.ServicePointManager]::SecurityProtocol = $previousProtocols -bor [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -UseBasicParsing -Uri $Url -OutFile $Path -TimeoutSec 180
    } finally {
        [Net.ServicePointManager]::SecurityProtocol = $previousProtocols
    }
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Hash) {
        throw "SHA-256 verification failed for $Url"
    }
}

function Get-ManagedTool([string] $Tools, $Dependency) {
    $name = $Dependency.name
    $version = $Dependency.version
    $destination = Join-Path $Tools "$name-$version"
    $executable = Join-Path $destination $Dependency.executable
    $inventoryFile = Join-Path $destination 'installed.json'
    $names = @($Dependency.executable)
    if ($Dependency.entries) { $names = @($Dependency.entries.PSObject.Properties.Name) }
    foreach ($notice in $Dependency.notices) { $names += $notice.file }

    if (Test-Path -LiteralPath $destination) {
        Assert-RegularTree $destination
        $inventory = if (Test-Path -LiteralPath $inventoryFile -PathType Leaf) {
            Get-Content -LiteralPath $inventoryFile -Raw | ConvertFrom-Json
        }
        if ($inventory.archiveHash -ne $Dependency.sha256) {
            throw "Cannot verify the installed $name $version. Remove $destination and rerun setup."
        }
        foreach ($file in $names) {
            $path = Join-Path $destination $file
            if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or
                (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $inventory.files.$file) {
                throw "An installed $name file is missing or changed. Remove $destination and rerun setup."
            }
        }
        return $executable
    }

    Write-Host "Installing $name $version"
    $stage = Join-Path $Tools ('.setup-' + [guid]::NewGuid().ToString('N'))
    if (-not (Test-DownStreamChild $Tools $stage) -or -not (Test-DownStreamChild $Tools $destination)) {
        throw 'Invalid dependency installation path.'
    }
    New-Item -ItemType Directory -Path $stage | Out-Null
    try {
        if ($Dependency.entries) {
            Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
            $archive = Join-Path $stage 'upstream.zip'
            Save-VerifiedDownload $Dependency.url $Dependency.sha256 $archive
            $zip = [IO.Compression.ZipFile]::OpenRead($archive)
            try {
                foreach ($entry in $Dependency.entries.PSObject.Properties) {
                    $asset = $zip.GetEntry($entry.Value)
                    if (-not $asset -or $asset.Length -eq 0) { throw "Missing $($entry.Value) in the $name archive." }
                    [IO.Compression.ZipFileExtensions]::ExtractToFile($asset, (Join-Path $stage $entry.Name))
                }
            } finally {
                $zip.Dispose()
            }
            [IO.File]::Delete($archive)
        } else {
            Save-VerifiedDownload $Dependency.url $Dependency.sha256 (Join-Path $stage $Dependency.executable)
        }
        foreach ($notice in $Dependency.notices) {
            Save-VerifiedDownload $notice.url $notice.sha256 (Join-Path $stage $notice.file)
        }
        $files = @{}
        foreach ($file in $names) {
            $files[$file] = (Get-FileHash -LiteralPath (Join-Path $stage $file) -Algorithm SHA256).Hash
        }
        Write-SetupJson (Join-Path $stage 'installed.json') @{ archiveHash = $Dependency.sha256; files = $files }
        # Antivirus can briefly hold newly extracted binaries open on Windows.
        for ($attempt = 1; $attempt -le 5; $attempt++) {
            try {
                [IO.Directory]::Move($stage, $destination)
                break
            } catch [IO.IOException], [UnauthorizedAccessException] {
                if ($attempt -eq 5) { throw }
                Start-Sleep -Milliseconds (250 * $attempt)
            }
        }
        return $executable
    } finally {
        if (Test-Path -LiteralPath $stage) {
            Assert-RegularTree $stage
            Remove-Item -LiteralPath $stage -Recurse -Force
        }
    }
}

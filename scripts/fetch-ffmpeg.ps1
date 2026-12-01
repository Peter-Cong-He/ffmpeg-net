#requires -Version 5.1
<#
.SYNOPSIS
    Fetches prebuilt FFmpeg "shared" builds into third_party/ (Windows x64, Linux x64, Linux ARM64).

.DESCRIPTION
    A *shared* build is required: it ships the avcodec/avformat/... libraries plus the headers the ABI
    generator reads. A static ffmpeg binary is useless for P/Invoke.

    Asset names are resolved through the GitHub API instead of being assembled from a template, because
    release "latest" only keeps the two or three newest FFmpeg lines (9.0 was rotated out while this
    project was written, which broke CI until the lookup was made dynamic).

    Package layout differs per platform:
      * win64        -> bin/*.dll  (+ include/, lib/)
      * linux64/arm64 -> lib/libav*.so*  (+ bin/ CLI tools, include/)
    The runtime loader probes both `bin`/`lib`, so point FFMPEG_NATIVE_DIR at the package root or at the
    library folder.

.PARAMETER Version
    FFmpeg line to fetch: 9.1 (default), 8.1, master, or any line still present in the release.

.PARAMETER Os
    Target build. Aliases are accepted:
      win64      = win-x64, windows
      linux64    = linux-x64, linux-amd64, amd64, x64      (Linux x86_64)
      linuxarm64 = linux-arm64, arm64, aarch64             (Linux ARM64)
    Defaults to the current platform.

.PARAMETER All
    Fetch win64 + linux64 + linuxarm64 into one directory each (missing targets are skipped with a warning).
    Typical use: populate every platform a release ships, ready for CI or packaging.

.PARAMETER List
    Print the FFmpeg lines and targets available in the release, then exit.

.PARAMETER Variant
    gpl (default: includes x264/x265, forces GPL on the product) or lgpl (permissive linking, fewer codecs).
    Use -List to see which sizes are available for each variant.

.PARAMETER DryRun
    Resolve and print what would be downloaded/extracted, without touching the network for the payload.

.PARAMETER Tag
    Release tag to resolve against; "latest" (default) or a dated autobuild tag for pinning.

.PARAMETER Destination
    Target directory. Defaults to third_party/ffmpeg-<version>-<os>; with -All it must be omitted
    (one directory per target is created automatically).

.EXAMPLE
    ./scripts/fetch-ffmpeg.ps1                       # current platform, latest 9.x
    ./scripts/fetch-ffmpeg.ps1 -Os linux-amd64       # Linux x86_64
    ./scripts/fetch-ffmpeg.ps1 -Os linux-arm64       # Linux ARM64
    ./scripts/fetch-ffmpeg.ps1 -All                  # all three, into third_party/ffmpeg-<ver>-<os>
    ./scripts/fetch-ffmpeg.ps1 -List                 # what is available right now
    ./scripts/fetch-ffmpeg.ps1 -Os linux-arm64 -DryRun
    ./scripts/fetch-ffmpeg.ps1 -Version 8.1 -Tag autobuild-2026-11-30-12-34
#>
[CmdletBinding()]
param(
    [string]$Version = '9.1',
    [string]$Os,
    [string]$Tag = 'latest',
    [string]$Destination,
    [ValidateSet('gpl', 'lgpl')]
    [string]$Variant = 'gpl',
    [switch]$All,
    [switch]$List,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$resolver = Join-Path $root 'tools/download_ffmpeg.py'
$downloads = Join-Path $root 'third_party/downloads'

# Platform detection stays compatible with Windows PowerShell 5.1, which has neither $IsWindows
# nor a reliable RuntimeInformation type: the OS environment variable and uname are enough.
$onWindows = ($env:OS -eq 'Windows_NT')

function Resolve-Target([string]$value) {
    switch ($value.ToLowerInvariant()) {
        { $_ -in @('win64', 'win-x64', 'win32', 'windows', 'win') } { return 'win64' }
        { $_ -in @('linux64', 'linux-x64', 'linux-amd64', 'amd64', 'x64', 'linux') } { return 'linux64' }
        { $_ -in @('linuxarm64', 'linux-arm64', 'arm64', 'aarch64') } { return 'linuxarm64' }
        { $_ -in @('osx64', 'macos', 'darwin') } { return 'osx64' }
        default {
            throw "Unknown -Os '$value'. Use win64, linux64 (aliases: linux-amd64 / linux-x64 / amd64) " +
                  "or linuxarm64 (aliases: linux-arm64 / arm64)."
        }
    }
}

function Get-DefaultTarget {
    if ($onWindows) { return 'win64' }
    $machine = (& uname -m 2>$null)
    if ($machine -match 'aarch64|arm64') { return 'linuxarm64' }
    return 'linux64'
}

function Get-Release([string]$tag) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    return Invoke-RestMethod -Uri "https://api.github.com/repos/FFmpeg-Builds/FFmpeg-Builds/releases/tags/$tag" `
        -Headers @{ 'User-Agent' = 'ffmpeg-net-fetch' }
}

function Resolve-AssetUrl([string]$version, [string]$target, [string]$tag, [string]$variant, [object]$python) {
    if ($python) {
        $resolved = & python $resolver --resolve $version --tag $tag --os $target --variant $variant 2>$null
        if ($LASTEXITCODE -eq 0 -and $resolved) {
            return ($resolved | Select-Object -First 1).Trim()
        }
    }

    Write-Host "Resolving $target through the GitHub API..." -ForegroundColor Cyan
    $release = Get-Release $tag
    $stem = if ($version -eq 'master') { 'ffmpeg-master-latest' } else { "ffmpeg-n$([regex]::Escape($version))-latest" }
    $extension = if ($target -eq 'win64') { '\.zip$' } else { '\.tar\.xz$' }
    $asset = $release.assets |
        Where-Object { $_.name -match "^$stem-.*$([regex]::Escape($target)).*-$variant-shared" -and $_.name -match $extension } |
        Select-Object -First 1
    if (-not $asset) { return $null }
    return $asset.browser_download_url
}

function Install-Build([string]$version, [string]$target, [string]$tag, [string]$destination, [string]$variant, [object]$python) {
    if (-not $destination) {
        $destination = Join-Path $root "third_party/ffmpeg-$version-$target"
    }

    $url = Resolve-AssetUrl $version $target $tag $variant $python
    if (-not $url) {
        Write-Warning "No $target $variant-shared asset for FFmpeg '$version' in release '$tag'; skipped."
        return $false
    }

    $assetName = Split-Path $url -Leaf
    $archive = Join-Path $downloads $assetName

    if ($DryRun) {
        Write-Host "[dry-run] $target -> $assetName" -ForegroundColor Yellow
        Write-Host "          dest: $destination"
        Write-Host "          url : $url"
        return $true
    }

    New-Item -ItemType Directory -Force -Path $downloads, $destination | Out-Null

    if (Test-Path $archive) {
        Write-Host "Using cached $assetName" -ForegroundColor DarkGray
    }
    else {
        Write-Host "Downloading $assetName" -ForegroundColor Cyan
        $downloaded = $false
        if ($python) {
            & python $resolver $url $archive
            $downloaded = ($LASTEXITCODE -eq 0)
        }

        if (-not $downloaded) {
            Write-Host "Falling back to Invoke-WebRequest (may fail if Schannel is broken)" -ForegroundColor Yellow
            [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
            Invoke-WebRequest -Uri $url -OutFile $archive -UseBasicParsing
        }
    }

    Write-Host "Extracting $assetName -> $destination" -ForegroundColor Cyan
    & tar -xf $archive -C $destination
    if ($LASTEXITCODE -ne 0) { throw "Extraction failed for $assetName" }

    $library = if ($target -eq 'win64') {
        Get-ChildItem -Path $destination -Recurse -Filter 'avcodec-*.dll' | Select-Object -First 1
    }
    else {
        Get-ChildItem -Path $destination -Recurse -Filter 'libavcodec.so*' | Select-Object -First 1
    }

    if (-not $library) { throw "No FFmpeg shared library found under $destination" }

    Write-Host "FFmpeg $version ($target) ready:" -ForegroundColor Green
    Write-Host "  libraries : $($library.DirectoryName)"
    if ($target -eq 'win64') {
        Write-Host "  `$env:FFMPEG_NATIVE_DIR = '$($library.DirectoryName)'"
    }
    else {
        Write-Host "  export LD_LIBRARY_PATH='$($library.DirectoryName):`$LD_LIBRARY_PATH'"
    }

    return $true
}

$python = Get-Command python -ErrorAction SilentlyContinue

# ---------------------------------------------------------------------------------------------
# -List: what does the release actually contain?
# ---------------------------------------------------------------------------------------------
if ($List) {
    Write-Host "Release: $Tag" -ForegroundColor Cyan

    # Prefer the Python client: it uses its own TLS stack, which matters on machines where the
    # Windows certificate store is unusable (Invoke-RestMethod then fails with a TLS error).
    if ($python) {
        $table = & python $resolver --list --tag $Tag 2>$null
        if ($LASTEXITCODE -eq 0 -and $table) {
            $table | ConvertFrom-Csv -Delimiter "`t" | Format-Table -AutoSize
            Write-Host "Examples:" -ForegroundColor Cyan
            Write-Host "  ./scripts/fetch-ffmpeg.ps1 -Version $Version -Os win64"
            Write-Host "  ./scripts/fetch-ffmpeg.ps1 -Version $Version -Os linux-amd64"
            Write-Host "  ./scripts/fetch-ffmpeg.ps1 -Version $Version -Os linux-arm64"
            return
        }
    }

    $release = Get-Release $Tag
    $rows = foreach ($asset in $release.assets) {
        if ($asset.name -notmatch 'gpl-shared' -or $asset.name -notmatch '\.(zip|tar\.xz)$') { continue }
        $line = if ($asset.name -match '^ffmpeg-master-latest') {
            'master'
        }
        elseif ($asset.name -match '^ffmpeg-n([0-9.]+)-latest') {
            $Matches[1]
        }
        else { '?' }

        $target = if ($asset.name -match 'win64') { 'win64' }
                  elseif ($asset.name -match 'linuxarm64') { 'linuxarm64' }
                  elseif ($asset.name -match 'linux64') { 'linux64' }
                  elseif ($asset.name -match 'osx64') { 'osx64' }
                  else { 'other' }

        [pscustomobject]@{
            Version = $line
            Target  = $target
            SizeMB  = [math]::Round($asset.size / 1MB, 1)
            Asset   = $asset.name
        }
    }

    $rows | Where-Object { $_.Target -ne 'other' } |
        Sort-Object Version, Target |
        Format-Table -AutoSize

    Write-Host "Examples:" -ForegroundColor Cyan
    Write-Host "  ./scripts/fetch-ffmpeg.ps1 -Version $Version -Os win64"
    Write-Host "  ./scripts/fetch-ffmpeg.ps1 -Version $Version -Os linux-amd64"
    Write-Host "  ./scripts/fetch-ffmpeg.ps1 -Version $Version -Os linux-arm64"
    return
}

# ---------------------------------------------------------------------------------------------
# Fetch one target, or all three with -All
# ---------------------------------------------------------------------------------------------
if ($All) {
    if ($Destination) {
        throw "-All writes each target to third_party/ffmpeg-<version>-<os>; do not combine it with -Destination."
    }

    $results = @{}
    foreach ($target in @('win64', 'linux64', 'linuxarm64')) {
        Write-Host ""
        Write-Host "=== $target ===" -ForegroundColor Cyan
        $results[$target] = Install-Build $Version $target $Tag '' $Variant $python
    }

    Write-Host ""
    Write-Host "Summary:" -ForegroundColor Cyan
    foreach ($target in $results.Keys) {
        $ok = $results[$target]
        Write-Host ("  {0,-11} {1}" -f $target, $(if ($ok) { 'ok' } else { 'skipped (no asset)' }))
    }

    return
}

$target = if ($Os) { Resolve-Target $Os } else { Get-DefaultTarget }
$null = Install-Build $Version $target $Tag $Destination $Variant $python

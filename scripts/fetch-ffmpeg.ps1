#requires -Version 5.1
<#
.SYNOPSIS
    Downloads a prebuilt FFmpeg "shared" build into third_party/ (Windows or Linux).

.DESCRIPTION
    A shared build is required: it ships the avcodec/avformat/... libraries together with the headers the ABI
    generator needs. A static ffmpeg binary is useless for P/Invoke.

    The asset name is resolved through the GitHub API instead of being assembled from a template.
    Release "latest" only keeps the two or three most recent FFmpeg lines (9.0 was rotated out while this
    project was being written), so a hard-coded file name breaks CI without notice.

    On Linux the shared objects land in lib/ and the command line tools in bin/; the runtime loader probes
    both, so point FFMPEG_NATIVE_DIR at the package root (or at lib/).

    Downloads prefer Python's TLS stack, because some Windows machines have a broken Schannel credential
    store (SEC_E_NO_CREDENTIALS) where curl and .NET fail while Python and git still work.

.PARAMETER Version
    FFmpeg line to fetch: 9.1 (default), 8.1, master, or any line still present in the release.
    Run `python tools/download_ffmpeg.py --resolve <version>` to see what is available.

.PARAMETER Os
    win64 (default on Windows), linuxarm64, linux64. Auto-detected from the current platform when omitted.

.PARAMETER Tag
    Release tag to resolve against; "latest" (default) or a dated autobuild tag for pinning.

.PARAMETER Destination
    Target directory; defaults to third_party/ffmpeg-<version>-<os>.

.EXAMPLE
    ./scripts/fetch-ffmpeg.ps1
    ./scripts/fetch-ffmpeg.ps1 -Version 9.1
    ./scripts/fetch-ffmpeg.ps1 -Version 9.1 -Os linuxarm64
#>
[CmdletBinding()]
param(
    [string]$Version = '9.1',
    [string]$Os,
    [string]$Tag = 'latest',
    [string]$Destination
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$resolver = Join-Path $root 'tools/download_ffmpeg.py'

# Platform detection stays compatible with Windows PowerShell 5.1, which has neither $IsWindows
# nor a reliable RuntimeInformation type: the OS environment variable and uname are enough.
$onWindows = ($env:OS -eq 'Windows_NT')

if (-not $Os) {
    if ($onWindows) {
        $Os = 'win64'
    }
    else {
        $machine = (& uname -m 2>$null)
        $Os = if ($machine -match 'aarch64|arm64') { 'linuxarm64' } else { 'linux64' }
    }
}

if (-not $Destination) {
    $Destination = Join-Path $root "third_party/ffmpeg-$Version-$Os"
}

$downloads = Join-Path $root 'third_party/downloads'
New-Item -ItemType Directory -Force -Path $downloads, $Destination | Out-Null

$python = Get-Command python -ErrorAction SilentlyContinue
$archivePattern = if ($Os -eq 'win64') { '\.zip$' } else { '\.tar\.xz$' }

# ---------------------------------------------------------------------------------------------
# 1) Resolve the asset URL
# ---------------------------------------------------------------------------------------------
$url = $null
if ($python) {
    $resolved = & python $resolver --resolve $Version --tag $Tag --os $Os 2>$null
    if ($LASTEXITCODE -eq 0 -and $resolved) {
        $url = ($resolved | Select-Object -First 1).Trim()
    }
}

if (-not $url) {
    Write-Host "Resolving the release asset through the GitHub API..." -ForegroundColor Cyan
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/FFmpeg-Builds/FFmpeg-Builds/releases/tags/$Tag" -Headers @{ 'User-Agent' = 'ffmpeg-net-fetch' }
    $stem = if ($Version -eq 'master') { 'ffmpeg-master-latest' } else { "ffmpeg-n$([regex]::Escape($Version))-latest" }
    $asset = $release.assets |
        Where-Object { $_.name -match "^$stem-.*$([regex]::Escape($Os)).*gpl-shared" -and $_.name -match $archivePattern } |
        Select-Object -First 1
    if (-not $asset) {
        $available = ($release.assets | Where-Object { $_.name -match "gpl-shared" } | ForEach-Object { $_.name }) -join ', '
        throw "No $Os gpl-shared asset for FFmpeg '$Version' in release '$Tag'. Available: $available"
    }

    $url = $asset.browser_download_url
}

$assetName = Split-Path $url -Leaf
$archive = Join-Path $downloads $assetName
Write-Host "asset : $assetName" -ForegroundColor Cyan
Write-Host "target: $Destination" -ForegroundColor Cyan

# ---------------------------------------------------------------------------------------------
# 2) Download (reuse a cached archive)
# ---------------------------------------------------------------------------------------------
if (Test-Path $archive) {
    Write-Host "Using cached $assetName" -ForegroundColor DarkGray
}
else {
    Write-Host "Downloading $url" -ForegroundColor Cyan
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

# ---------------------------------------------------------------------------------------------
# 3) Extract and verify
# ---------------------------------------------------------------------------------------------
Write-Host "Extracting $assetName" -ForegroundColor Cyan
& tar -xf $archive -C $Destination
if ($LASTEXITCODE -ne 0) { throw "Extraction failed" }

$library = if ($onWindows) {
    Get-ChildItem -Path $Destination -Recurse -Filter 'avcodec-*.dll' | Select-Object -First 1
}
else {
    Get-ChildItem -Path $Destination -Recurse -Filter 'libavcodec.so*' | Select-Object -First 1
}
if (-not $library) { throw "No FFmpeg shared library found under $Destination" }

$header = Get-ChildItem -Path $Destination -Recurse -Filter 'version_major.h' |
    Where-Object { $_.FullName -match 'libavcodec' } | Select-Object -First 1
if (-not $header) {
    Write-Warning "Headers not found next to the libraries; tools/gen_abi.py needs include/libav*/."
}

$libraryDir = $library.DirectoryName
Write-Host "FFmpeg $Version ($Os) is ready:" -ForegroundColor Green
Write-Host "  libraries : $libraryDir"
Write-Host ""
Write-Host "Point the runtime at it, for example:" -ForegroundColor Cyan
Write-Host "  `$env:FFMPEG_NATIVE_DIR = '$libraryDir'"
if ($onWindows) {
    Write-Host "  ./scripts/test.ps1 -SkipBuild"
}
else {
    Write-Host "  export LD_LIBRARY_PATH='$libraryDir`:$LD_LIBRARY_PATH'"
    Write-Host "  dotnet test/... (or ./scripts/test.ps1 -SkipBuild under pwsh)"
}

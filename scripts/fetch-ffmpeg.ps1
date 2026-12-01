#requires -Version 5.1
<#
.SYNOPSIS
    Downloads a prebuilt FFmpeg "shared" build for Windows x64 into third_party/.

.DESCRIPTION
    A shared build is required: it ships avcodec-*.dll / avformat-*.dll / ... together with the
    headers the ABI generator needs. A static ffmpeg.exe is useless for P/Invoke.

    The asset name is resolved through the GitHub API instead of being assembled from a template.
    Release "latest" only keeps the two or three most recent FFmpeg lines (9.0 was rotated out
    while this project was being written), so a hard-coded file name breaks CI without notice.

    Downloads use Python's TLS stack when available, because some Windows machines have a broken
    Schannel credential store (SEC_E_NO_CREDENTIALS): curl and .NET fail, Python and git still work.

.PARAMETER Version
    FFmpeg line to fetch: 9.1 (default), 8.1, master, or any version still present in the release.
    Run `python tools/download_ffmpeg.py --resolve <version>` to see what is available.

.PARAMETER Tag
    Release tag to resolve against; "latest" (default) or a dated autobuild tag for pinning.

.PARAMETER Destination
    Target directory; defaults to third_party/ffmpeg-<version>-win64.

.EXAMPLE
    ./scripts/fetch-ffmpeg.ps1
    ./scripts/fetch-ffmpeg.ps1 -Version 8.1
    ./scripts/fetch-ffmpeg.ps1 -Version 9.1 -Tag autobuild-2026-11-30-12-34
#>
[CmdletBinding()]
param(
    [string]$Version = '9.1',
    [string]$Tag = 'latest',
    [string]$Destination
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$resolver = Join-Path $root 'tools/download_ffmpeg.py'

if (-not $Destination) {
    $Destination = Join-Path $root "third_party/ffmpeg-$Version-win64"
}

$downloads = Join-Path $root 'third_party/downloads'
New-Item -ItemType Directory -Force -Path $downloads, $Destination | Out-Null

$python = Get-Command python -ErrorAction SilentlyContinue

# ---------------------------------------------------------------------------------------------
# 1) Resolve the asset URL
# ---------------------------------------------------------------------------------------------
$url = $null
if ($python) {
    $resolved = & python $resolver --resolve $Version --tag $Tag 2>$null
    if ($LASTEXITCODE -eq 0 -and $resolved) {
        $url = ($resolved | Select-Object -First 1).Trim()
    }
}

if (-not $url) {
    Write-Host "Resolving the release asset through the GitHub API..." -ForegroundColor Cyan
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/FFmpeg-Builds/FFmpeg-Builds/releases/tags/$Tag" -Headers @{ 'User-Agent' = 'ffmpeg-net-fetch' }
    $pattern = if ($Version -eq 'master') { '^ffmpeg-master-latest-.*win64.*gpl-shared.*\.zip$' } else { "^ffmpeg-n$([regex]::Escape($Version))-latest-.*win64.*gpl-shared.*\.zip$" }
    $asset = $release.assets | Where-Object { $_.name -match $pattern } | Select-Object -First 1
    if (-not $asset) {
        $available = ($release.assets | Where-Object { $_.name -match 'win64.*gpl-shared.*\.zip$' } | ForEach-Object { $_.name }) -join ', '
        throw "No win64 gpl-shared asset for FFmpeg '$Version' in release '$Tag'. Available: $available"
    }

    $url = $asset.browser_download_url
}

$assetName = Split-Path $url -Leaf
$zip = Join-Path $downloads $assetName
Write-Host "asset : $assetName" -ForegroundColor Cyan
Write-Host "target: $Destination" -ForegroundColor Cyan

# ---------------------------------------------------------------------------------------------
# 2) Download (reuse a cached archive)
# ---------------------------------------------------------------------------------------------
if (Test-Path $zip) {
    Write-Host "Using cached $assetName" -ForegroundColor DarkGray
}
else {
    Write-Host "Downloading $url" -ForegroundColor Cyan
    $downloaded = $false

    if ($python) {
        & python $resolver $url $zip
        $downloaded = ($LASTEXITCODE -eq 0)
    }

    if (-not $downloaded) {
        Write-Host "Falling back to Invoke-WebRequest (may fail if Schannel is broken)" -ForegroundColor Yellow
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing
    }
}

# ---------------------------------------------------------------------------------------------
# 3) Extract and verify
# ---------------------------------------------------------------------------------------------
Write-Host "Extracting $assetName" -ForegroundColor Cyan
& tar -xf $zip -C $Destination
if ($LASTEXITCODE -ne 0) { throw "Extraction failed" }

$dll = Get-ChildItem -Path $Destination -Recurse -Filter 'avcodec-*.dll' | Select-Object -First 1
if (-not $dll) { throw "No avcodec-*.dll found under $Destination" }

$header = Get-ChildItem -Path $Destination -Recurse -Filter 'version_major.h' | Where-Object { $_.FullName -match 'libavcodec' } | Select-Object -First 1
if (-not $header) {
    Write-Warning "Headers not found next to the DLLs; tools/gen_abi.py needs include/libav*/."
}

Write-Host "FFmpeg $Version is ready:" -ForegroundColor Green
Write-Host "  bin : $($dll.DirectoryName)"
Write-Host ""
Write-Host "Point the runtime at it, for example:" -ForegroundColor Cyan
Write-Host "  `$env:FFMPEG_NATIVE_DIR = '$($dll.DirectoryName)'"
Write-Host "  ./scripts/test.ps1 -SkipBuild"

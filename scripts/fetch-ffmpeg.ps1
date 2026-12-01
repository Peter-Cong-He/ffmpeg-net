#requires -Version 5.1
<#
.SYNOPSIS
    Downloads a prebuilt FFmpeg "shared" build for Windows x64 into third_party/.

.DESCRIPTION
    A shared build is required: it ships avcodec-*.dll / avformat-*.dll / ... together with the
    headers the ABI generator needs. A static ffmpeg.exe is useless for P/Invoke.

    The download uses Python's TLS stack when available, because the Windows Schannel
    credential store is broken in some locked-down environments (curl and .NET then fail with
    SEC_E_NO_CREDENTIALS while Python and git still work).

.PARAMETER Version
    9.0 (default), 8.1 or 7.1 release line, or "master".

.PARAMETER Destination
    Target directory; defaults to third_party/ffmpeg-<version>-win64.

.EXAMPLE
    ./scripts/fetch-ffmpeg.ps1 -Version 9.0
#>
[CmdletBinding()]
param(
    [string]$Version = '9.0',
    [string]$Destination
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Destination) {
    $Destination = Join-Path $root "third_party/ffmpeg-$Version-win64"
}

$asset = if ($Version -eq 'master') {
    'ffmpeg-master-latest-win64-gpl-shared.zip'
}
else {
    "ffmpeg-n$Version-latest-win64-gpl-shared-$Version.zip"
}

$url = "https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/latest/$asset"
$downloads = Join-Path $root 'third_party/downloads'
$zip = Join-Path $downloads $asset

New-Item -ItemType Directory -Force -Path $downloads, $Destination | Out-Null

if (-not (Test-Path $zip)) {
    Write-Host "Downloading $url" -ForegroundColor Cyan
    $downloaded = $false

    $python = Get-Command python -ErrorAction SilentlyContinue
    if ($python) {
        & python (Join-Path $root 'tools/download_ffmpeg.py') $url $zip
        $downloaded = ($LASTEXITCODE -eq 0)
    }

    if (-not $downloaded) {
        Write-Host "Falling back to Invoke-WebRequest (may fail if Schannel is broken)" -ForegroundColor Yellow
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing
    }
}

Write-Host "Extracting $zip" -ForegroundColor Cyan
& tar -xf $zip -C $Destination
if ($LASTEXITCODE -ne 0) { throw "Extraction failed" }

$dll = Get-ChildItem -Path $Destination -Recurse -Filter 'avcodec-*.dll' | Select-Object -First 1
if (-not $dll) { throw "No avcodec-*.dll found under $Destination" }

Write-Host "FFmpeg $Version is ready:" -ForegroundColor Green
Write-Host "  bin : $($dll.DirectoryName)"
Write-Host ""
Write-Host "Point the runtime at it, for example:" -ForegroundColor Cyan
Write-Host "  `$env:FFMPEG_NATIVE_DIR = '$($dll.DirectoryName)'"
Write-Host "  ./scripts/test.ps1 -SkipBuild"

#requires -Version 5.1
<#
.SYNOPSIS
    Builds and runs the FFmpegNet test suite.

.DESCRIPTION
    The suite is a self-contained console runner (no xunit/NUnit, because the solution has no
    NuGet dependencies). It covers probing, decoding, scaling, resampling, filtering, encoding,
    muxing, transcoding, cancellation, disposal and concurrency, and it is safe to run against
    two different FFmpeg builds to prove the ABI layer adapts.

.PARAMETER NativeDir
    Directory containing avcodec-*.dll. Defaults to FFMPEG_NATIVE_DIR, then the newest
    third_party/ffmpeg-* build.

.PARAMETER Filter
    Only run tests whose name contains this substring (e.g. "decode/").

.EXAMPLE
    ./scripts/test.ps1
    ./scripts/test.ps1 -Filter concurrency/
    ./scripts/test.ps1 -NativeDir third_party/ffmpeg-7.1.1-win64/bin
#>
[CmdletBinding()]
param(
    [string]$NativeDir,
    [string]$Filter,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    if (-not $SkipBuild) {
        & (Join-Path $PSScriptRoot 'build.ps1') -Configuration $Configuration
        if ($LASTEXITCODE -ne 0) { throw "Build failed" }
    }

    if (-not $NativeDir) {
        if ($env:FFMPEG_NATIVE_DIR) {
            $NativeDir = $env:FFMPEG_NATIVE_DIR
        }
        else {
            # @(...) keeps this an array even when a single build is present: without it PowerShell
            # collapses to a scalar string and $candidates[0] would return the first *character*
            # ('D'), which is exactly how CI failed with "Cannot find path ...\D".
            $candidates = @(
                Get-ChildItem -Path (Join-Path $root 'third_party') -Directory -Filter 'ffmpeg-*' -ErrorAction SilentlyContinue |
                    ForEach-Object {
                        $bin = Join-Path $_.FullName 'bin'
                        if (Test-Path $bin) { $bin }
                        Get-ChildItem -Path $_.FullName -Directory -Filter 'ffmpeg-*' -ErrorAction SilentlyContinue |
                            ForEach-Object { Join-Path $_.FullName 'bin' }
                    } |
                    Where-Object { Test-Path $_ } |
                    Sort-Object -Descending
            )

            if ($candidates.Count -eq 0) {
                throw "No FFmpeg build found under third_party/. Run scripts/fetch-ffmpeg.ps1 first."
            }

            $NativeDir = $candidates[0]
        }
    }

    $resolved = Resolve-Path -LiteralPath $NativeDir -ErrorAction Stop
    $NativeDir = $resolved.Path
    $env:FFMPEG_NATIVE_DIR = $NativeDir
    Write-Host "FFMPEG_NATIVE_DIR=$NativeDir" -ForegroundColor Cyan

    $dll = Join-Path $root "tests/FFmpegNet.Tests/bin/$Configuration/net10.0/FFmpegNet.Tests.dll"
    if (-not (Test-Path $dll)) {
        throw "Test assembly not found: $dll (build the $Configuration configuration first, or drop -SkipBuild)"
    }

    $testArgs = @($dll)
    if ($Filter) { $testArgs += $Filter }

    & dotnet @testArgs
    exit $LASTEXITCODE
}
finally {
    Pop-Location
}

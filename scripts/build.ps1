#requires -Version 5.1
<#
.SYNOPSIS
    Builds the FFmpegNet solution.

.DESCRIPTION
    Two details matter on Windows:

    * `-m:1` and `-nodeReuse:false` keep MSBuild from spawning worker nodes. In restricted
      environments (containers, sandboxes, CI runners that block named pipes) a worker node
      fails to connect and the build dies with "0 errors" which is very hard to diagnose.
    * `-p:UseSharedCompilation=false` runs the C# compiler in-process for the same reason.

.PARAMETER Configuration
    Debug (default) or Release.

.PARAMETER NoRestore
    Skip NuGet restore (the solution has no package dependencies).

.EXAMPLE
    ./scripts/build.ps1 -Configuration Release
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    $arguments = @(
        'build', 'FFmpegNet.sln',
        '-c', $Configuration,
        '-m:1',
        '-nodeReuse:false',
        '-p:UseSharedCompilation=false',
        '--nologo',
        '-v', 'minimal'
    )

    if ($NoRestore) { $arguments += '--no-restore' }

    Write-Host "dotnet $($arguments -join ' ')" -ForegroundColor Cyan
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Build failed with exit code $LASTEXITCODE"
    }

    Write-Host "Build succeeded ($Configuration)" -ForegroundColor Green
}
finally {
    Pop-Location
}

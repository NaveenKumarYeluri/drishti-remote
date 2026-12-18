#requires -Version 5.1
<#
.SYNOPSIS
    Resource-capped local build for Drishti Remote.

.DESCRIPTION
    The owner's PC has limited RAM/CPU and other apps running. This script caps
    MSBuild at 2 workers, disables shared compiler/MSBuild servers and telemetry.
    The authoritative full build runs on GitHub Actions (.github/workflows/ci.yml).

.PARAMETER Target
    build (default), test, or clean.

.PARAMETER Configuration
    Debug (default) or Release.

.PARAMETER Project
    Optional project path to build/test instead of the whole solution.
#>
param(
    [ValidateSet('build', 'test', 'clean')]
    [string]$Target = 'build',
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [string]$Project = '',
    [int]$MaxCpuCount = 2
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dotnet = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { $dotnet = $cmd.Source } else { throw "dotnet SDK not found. Install .NET 11 SDK or run from a machine with dotnet." }
}

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = '1'
$env:DOTNET_gcServer = '0'
$env:NUGET_XMLDOC_MODE = 'skip'
$env:MSBUILDDISABLENODEREUSE = '1'

$solution = Join-Path $root 'DrishtiRemote.slnx'
$targetPath = if ($Project) { Join-Path $root $Project } else { $solution }
$common = @(('-m:' + $MaxCpuCount), '-p:UseSharedCompilation=false', '-nologo', '-v:minimal', '-clp:ErrorsOnly;Summary')

Push-Location $root
try {
    switch ($Target) {
        'build' {
            & $dotnet build $targetPath -c $Configuration @common
        }
        'test' {
            # .NET 11 runs tests through Microsoft.Testing.Platform, which does not accept MSBuild
            # switches; build with the capped MSBuild settings first, then run the built test app.
            & $dotnet build $targetPath -c $Configuration @common
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            if ($Project) {
                & $dotnet test --project $targetPath -c $Configuration --no-build --no-restore --no-banner
            } else {
                & $dotnet test --solution $solution -c $Configuration --no-build --no-restore --no-banner
            }
        }
        'clean' {
            & $dotnet clean $targetPath -c $Configuration @common
        }
    }
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
finally {
    Pop-Location
}

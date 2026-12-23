#requires -Version 5.1
<#
.SYNOPSIS
    Build and run the Drishti Remote relay server locally.

.DESCRIPTION
    Runs the self-hosted relay/rendezvous server for testing on this PC.
    By default it runs in the foreground; press Ctrl+C to stop.
    Use -Background to start it hidden and return to the prompt, -Status to
    check /healthz, and -Stop to stop the background server.

.PARAMETER Port
    Listen port (default 47800). The server listens on 0.0.0.0 so phones and
    other PCs on the same network can reach it.

.PARAMETER Background
    Start the relay hidden in the background and wait until /healthz responds.

.PARAMETER Stop
    Stop the relay started with -Background.

.PARAMETER Status
    Show whether the relay is running and print /healthz details.

.PARAMETER Build
    Rebuild the relay before starting (otherwise it is built only if missing).

.PARAMETER Configuration
    Debug (default) or Release.
#>
param(
    [ValidateRange(1, 65535)]
    [int]$Port = 47800,
    [switch]$Background,
    [switch]$Stop,
    [switch]$Status,
    [switch]$Build,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dotnet = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { $dotnet = $cmd.Source } else { throw 'dotnet not found. Install the .NET 11 SDK or the ASP.NET Core 11 runtime.' }
}

$stateDir = if ($env:LOCALAPPDATA) { Join-Path $env:LOCALAPPDATA 'DrishtiRemote' } else { $env:TEMP }
if (-not (Test-Path $stateDir)) {
    New-Item -ItemType Directory -Path $stateDir -Force | Out-Null
}
$pidFile = Join-Path $stateDir 'relay.pid'
$outLog = Join-Path $stateDir 'relay.log'
$errLog = Join-Path $stateDir 'relay.err.log'
$healthUrl = "http://127.0.0.1:$Port/healthz"

function Get-BackgroundRelay {
    if (-not (Test-Path $pidFile)) { return $null }
    $raw = Get-Content $pidFile -ErrorAction SilentlyContinue | Select-Object -First 1
    $relayPid = 0
    if (-not [int]::TryParse($raw, [ref]$relayPid)) {
        Remove-Item $pidFile -Force -ErrorAction SilentlyContinue
        return $null
    }

    $proc = Get-Process -Id $relayPid -ErrorAction SilentlyContinue
    if (-not $proc) {
        Remove-Item $pidFile -Force -ErrorAction SilentlyContinue
        return $null
    }

    # Guard against a reused PID: only treat it as our relay if the command line matches.
    try {
        $cim = Get-CimInstance Win32_Process -Filter "ProcessId = $relayPid" -ErrorAction Stop
        if ($cim.CommandLine -and $cim.CommandLine -notmatch 'DrishtiRemote\.Server') {
            Remove-Item $pidFile -Force -ErrorAction SilentlyContinue
            return $null
        }
    } catch {
        # CIM unavailable; process existence is the best signal we have.
    }

    return $proc
}

function Get-RelayHealth {
    try {
        $response = Invoke-WebRequest -Uri $healthUrl -TimeoutSec 2 -UseBasicParsing -ErrorAction Stop
        return ($response.Content | ConvertFrom-Json)
    } catch {
        return $null
    }
}

if ($Stop) {
    $proc = Get-BackgroundRelay
    if (-not $proc) {
        Remove-Item $pidFile -Force -ErrorAction SilentlyContinue
        Write-Host 'No background relay is running.'
        exit 0
    }

    Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
    Remove-Item $pidFile -Force -ErrorAction SilentlyContinue
    Write-Host "Stopped background relay (PID $($proc.Id))."
    exit 0
}

if ($Status) {
    $health = Get-RelayHealth
    $proc = Get-BackgroundRelay
    if (-not $health) {
        if ($proc) {
            Write-Host "Background relay PID $($proc.Id) is running but $healthUrl did not respond." -ForegroundColor Yellow
        } else {
            Write-Host "Relay is not running on port $Port."
        }
        exit 1
    }

    $pidText = if ($proc) { " (background PID $($proc.Id))" } else { '' }
    Write-Host "Relay online at http://127.0.0.1:$Port$pidText"
    Write-Host "  Version: $($health.version)  Online hosts: $($health.onlineHosts)  Active sessions: $($health.activeSessions)"
    Write-Host "  Relay URL: ws://127.0.0.1:$Port"
    exit 0
}

# Already running in the background: report it instead of starting a second copy.
$existing = Get-BackgroundRelay
if ($existing -and (Get-RelayHealth)) {
    Write-Host "Relay is already running in the background (PID $($existing.Id))."
    Write-Host "  Health: $healthUrl"
    Write-Host "  Stop with: powershell -ExecutionPolicy Bypass -File scripts/relay.ps1 -Stop"
    exit 0
}

$serverDll = Join-Path (Join-Path $root "src\DrishtiRemote.Server\bin\$Configuration\net11.0") 'DrishtiRemote.Server.dll'
if ($Build -or -not (Test-Path $serverDll)) {
    Write-Host "Building relay server ($Configuration)..."
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = '1'
    $env:DOTNET_gcServer = '0'
    $env:NUGET_XMLDOC_MODE = 'skip'
    $env:MSBUILDDISABLENODEREUSE = '1'
    $project = Join-Path $root 'src\DrishtiRemote.Server\DrishtiRemote.Server.csproj'
    Push-Location $root
    try {
        & $dotnet build $project -c $Configuration -m:2 -p:UseSharedCompilation=false -nologo -v:minimal '-clp:ErrorsOnly;Summary'
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    } finally {
        Pop-Location
    }
}
if (-not (Test-Path $serverDll)) {
    throw "Relay server build output was not found at $serverDll"
}

$previousUrls = $env:DRISHTI_URLS
$env:DRISHTI_URLS = "http://0.0.0.0:$Port"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

try {
    Write-Host 'Drishti Relay'
    Write-Host "  Local page:  http://127.0.0.1:$Port/"
    Write-Host "  Health:      $healthUrl"
    Write-Host "  Relay URL:   ws://127.0.0.1:$Port  (from a phone on the same network: ws://<this-PC-IP>:$Port)"

    if ($Background) {
        $proc = Start-Process -FilePath $dotnet -ArgumentList @("`"$serverDll`"") `
            -WorkingDirectory (Split-Path $serverDll) -WindowStyle Hidden `
            -RedirectStandardOutput $outLog -RedirectStandardError $errLog -PassThru
        Set-Content -Path $pidFile -Value $proc.Id -Encoding ASCII

        $ready = $false
        for ($i = 0; $i -lt 30; $i++) {
            Start-Sleep -Milliseconds 300
            if ($proc.HasExited) { break }
            if (Get-RelayHealth) { $ready = $true; break }
        }

        if (-not $ready) {
            if (-not $proc.HasExited) {
                Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
            }
            Remove-Item $pidFile -Force -ErrorAction SilentlyContinue
            Write-Host "Relay failed to start. Error log: $errLog" -ForegroundColor Red
            if (Test-Path $errLog) {
                Get-Content $errLog -Tail 25 | ForEach-Object { Write-Host $_ }
            }
            if (Test-Path $outLog) {
                Get-Content $outLog -Tail 25 | ForEach-Object { Write-Host $_ }
            }
            exit 1
        }

        Write-Host "Relay started in background (PID $($proc.Id)). Logs: $outLog / $errLog"
        Write-Host 'Stop with: powershell -ExecutionPolicy Bypass -File scripts/relay.ps1 -Stop'
        exit 0
    }

    Write-Host 'Press Ctrl+C to stop.'
    & $dotnet $serverDll
    exit $LASTEXITCODE
} finally {
    $env:DRISHTI_URLS = $previousUrls
}

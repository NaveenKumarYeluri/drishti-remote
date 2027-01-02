#requires -Version 5.1
<#
.SYNOPSIS
    Installs, removes, starts, stops, or checks the Drishti Remote Windows service.

.DESCRIPTION
    The Windows service runs as LocalSystem and supervises one headless host helper per active
    interactive Windows logon session. It avoids session-0 capture limitations because capture
    and input happen in the user's interactive session. Configure an unattended password in the
    Drishti Remote desktop app before relying on the service. Install/uninstall/start/stop require
    an elevated (Administrator) PowerShell window.

.PARAMETER Action
    Install (default), Uninstall, Start, Stop, or Status.

.PARAMETER ServiceName
    Windows service name, default DrishtiRemoteHost.

.PARAMETER ExecutablePath
    Optional path to DrishtiRemote.exe. By default the script looks beside itself (release zip),
    then in src\DrishtiRemote.App\bin\Release or Debug for a repository checkout.
#>
[CmdletBinding()]
param(
    [ValidateSet('Install', 'Uninstall', 'Start', 'Stop', 'Status')]
    [string]$Action = 'Status',
    [string]$ServiceName = 'DrishtiRemoteHost',
    [string]$ExecutablePath = ''
)

$ErrorActionPreference = 'Stop'

function Test-IsAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function ConvertTo-QuotedArgument([string]$Value) {
    if ($Value -notmatch '[\s"]') { return $Value }
    $builder = New-Object System.Text.StringBuilder
    [void]$builder.Append('"')
    $backslashes = 0
    foreach ($ch in $Value.ToCharArray()) {
        if ($ch -eq '\') {
            $backslashes++
            continue
        }
        if ($ch -eq '"') {
            [void]$builder.Append('\', $backslashes * 2 + 1)
            [void]$builder.Append('"')
            $backslashes = 0
            continue
        }
        if ($backslashes -gt 0) {
            [void]$builder.Append('\', $backslashes)
            $backslashes = 0
        }
        [void]$builder.Append($ch)
    }
    if ($backslashes -gt 0) { [void]$builder.Append('\', $backslashes * 2) }
    [void]$builder.Append('"')
    return $builder.ToString()
}

function Resolve-DrishtiExecutable {
    if ($ExecutablePath) {
        if (-not (Test-Path -LiteralPath $ExecutablePath)) {
            throw "DrishtiRemote.exe not found at: $ExecutablePath"
        }
        return (Resolve-Path -LiteralPath $ExecutablePath).Path
    }

    $candidates = @(
        (Join-Path $PSScriptRoot 'DrishtiRemote.exe'),
        (Join-Path $PSScriptRoot '..\src\DrishtiRemote.App\bin\Release\net11.0-windows\DrishtiRemote.exe'),
        (Join-Path $PSScriptRoot '..\src\DrishtiRemote.App\bin\Debug\net11.0-windows\DrishtiRemote.exe')
    )
    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
    }

    throw "DrishtiRemote.exe was not found beside this script or in the repository build output. Pass -ExecutablePath."
}

function Assert-Administrator {
    if (-not (Test-IsAdministrator)) {
        throw "This action requires an elevated (Administrator) PowerShell window."
    }
}

switch ($Action) {
    'Status' {
        $service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
        if (-not $service) {
            Write-Host "Service '$ServiceName' is not installed."
            exit 0
        }
        $service | Format-List Name, DisplayName, Status, StartType
        $escapedServiceName = $ServiceName.Replace('\', '\\').Replace("'", "''")
        $config = Get-CimInstance Win32_Service -Filter "Name='$escapedServiceName'" -ErrorAction SilentlyContinue
        if ($config) {
            Write-Host ("Binary: " + $config.PathName)
            Write-Host ("State:  " + $config.State)
        }
        exit 0
    }

    'Install' {
        Assert-Administrator
        $exe = Resolve-DrishtiExecutable
        if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
            throw "Service '$ServiceName' already exists. Run -Action Uninstall first, or use -Action Status."
        }
        $binaryPath = (ConvertTo-QuotedArgument $exe) + ' --service'
        New-Service -Name $ServiceName `
            -BinaryPathName $binaryPath `
            -DisplayName 'Drishti Remote Host' `
            -Description 'Drishti Remote unattended host supervisor; launches the interactive host per signed-in Windows session.' `
            -StartupType Automatic
        & sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/10000/restart/30000 | Out-Null
        Start-Service -Name $ServiceName
        Write-Host "Installed and started service '$ServiceName' ($binaryPath)."
        Write-Host "Logs: $env:ProgramData\DrishtiRemote\logs"
        Write-Host "Sign in to a desktop session (if not already) and check the user log at %APPDATA%\DrishtiRemote\logs."
        exit 0
    }

    'Uninstall' {
        Assert-Administrator
        $service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
        if (-not $service) {
            Write-Host "Service '$ServiceName' is not installed."
            exit 0
        }
        if ($service.Status -ne 'Stopped') {
            Stop-Service -Name $ServiceName -Force
        }
        & sc.exe delete $ServiceName | Out-Null
        Write-Host "Uninstalled service '$ServiceName'."
        exit 0
    }

    'Start' {
        Assert-Administrator
        Start-Service -Name $ServiceName
        Write-Host "Started service '$ServiceName'."
        exit 0
    }

    'Stop' {
        Assert-Administrator
        Stop-Service -Name $ServiceName
        Write-Host "Stopped service '$ServiceName'."
        exit 0
    }
}

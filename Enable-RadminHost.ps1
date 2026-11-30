param([string]$Executable = (Join-Path $PSScriptRoot 'TwinPlay.exe'))

$ErrorActionPreference = 'Stop'
$principal = New-Object Security.Principal.WindowsPrincipal ([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script from an administrator PowerShell.'
}

$app = Get-Item -LiteralPath $Executable
if ($app.PSIsContainer -or $app.Name -ne 'TwinPlay.exe' -or $app.VersionInfo.ProductName -ne 'TwinPlay') {
    throw 'Specify the TwinPlay.exe from the preview package.'
}

$adapter = Get-NetAdapter | Where-Object {
    $_.Name -eq 'Radmin VPN' -or $_.InterfaceDescription -like '*Radmin VPN*'
} | Where-Object Status -eq 'Up' | Select-Object -First 1
if (-not $adapter) { throw 'Start Radmin VPN before enabling TwinPlay inbound traffic.' }

$program = $app.FullName
$sha = [Security.Cryptography.SHA256]::Create()
try {
    $hash = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($program.ToUpperInvariant()))
    $pathId = ([BitConverter]::ToString($hash, 0, 8)).Replace('-', '')
} finally { $sha.Dispose() }
$ruleName = "TwinPlay-Radmin-TCP-49383-$pathId"

if (-not (Get-NetFirewallRule -PolicyStore PersistentStore -Name $ruleName -ErrorAction SilentlyContinue)) {
    $null = New-NetFirewallRule -PolicyStore PersistentStore -Name $ruleName -DisplayName 'TwinPlay room (Radmin VPN)' `
        -Direction Inbound -Action Allow -Program $program -Protocol TCP -LocalPort 49383 -Profile Any `
        -InterfaceAlias $adapter.Name -LocalAddress '26.0.0.0/8' -RemoteAddress '26.0.0.0/8' -EdgeTraversalPolicy Block
}

# Windows can create a per-program query block when the first listen prompt is dismissed.
# A matching explicit block wins over an allow rule. Leave every other app and protocol alone.
Get-NetFirewallRule -PolicyStore PersistentStore -Direction Inbound -Action Block -Enabled True |
    Where-Object Name -like 'TCP Query User{*' | ForEach-Object {
        if (($_ | Get-NetFirewallApplicationFilter).Program -eq $program) {
            Disable-NetFirewallRule -InputObject $_
        }
    }

Get-NetFirewallRule -PolicyStore ActiveStore -Name $ruleName |
    Select-Object Name, DisplayName, Enabled, Direction, Action

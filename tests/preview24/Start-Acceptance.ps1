param(
    [Parameter(Mandatory)][string]$PackageManifest,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateRange(1024,65535)][int]$Port = 49624,
    [string[]]$Roles = @('host','guest','existing')
)

$ErrorActionPreference = 'Stop'
$package = Get-Content -Raw -LiteralPath $PackageManifest | ConvertFrom-Json
$exe = (Get-Item -LiteralPath $package.executable.path).FullName
if ((Get-FileHash -LiteralPath $exe).Hash -ne $package.executable.sha256 -or
    [Diagnostics.FileVersionInfo]::GetVersionInfo($exe).ProductVersion -ne $package.version) {
    throw 'Expected the exact packaged TwinPlay candidate'
}
$addresses = @(Get-NetIPAddress -AddressFamily IPv4 | Where-Object InterfaceAlias -Like '*Radmin*')
if ($addresses.Count -ne 1) { throw 'Expected one Radmin IPv4 interface' }
if (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue) { throw "Port $Port in use" }
$output = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$profiles = Join-Path $output 'profiles'
$logDir = (New-Item -ItemType Directory -Path (Join-Path $output 'logs')).FullName
$vars = @('TWINPLAY_ROOM_PORT','TWINPLAY_WEBVIEW_DATA','TWINPLAY_VLC_HOME','TWINPLAY_LOG_DIR')
$previous = @{}
foreach ($name in $vars) { $previous[$name] = [Environment]::GetEnvironmentVariable($name) }
$record = [ordered]@{
    startedUtc=[DateTimeOffset]::UtcNow.ToString('o'); version=$package.version
    exe=$exe; exeSha256=$package.executable.sha256; address=$addresses[0].IPAddress; port=$Port
    profileRoot=$profiles; logDirectory=$logDir
    existingProcessIds=@(Get-Process TwinPlay -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)
    processes=[ordered]@{}
}
$started = @()
try {
    $env:TWINPLAY_ROOM_PORT = [string]$Port
    $env:TWINPLAY_VLC_HOME = Join-Path (Split-Path -Parent $exe) 'libvlc/win-x64'
    $env:TWINPLAY_LOG_DIR = $logDir
    foreach ($role in $Roles) {
        $env:TWINPLAY_WEBVIEW_DATA = Join-Path $profiles $role
        $process = Start-Process -FilePath $exe -WorkingDirectory (Split-Path -Parent $exe) -PassThru
        $started += $process
        if (-not $process.WaitForInputIdle(12000) -or $process.HasExited -or $process.Path -ne $exe) {
            throw "Expected $role to open a window from the candidate"
        }
        $record.processes[$role] = [ordered]@{id=$process.Id; profile=$env:TWINPLAY_WEBVIEW_DATA}
    }
    $sessionFile = Join-Path $output 'sessions.json'
    $record | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $sessionFile -Encoding utf8
    $sessionFile
} catch {
    foreach ($p in $started) {
        if (!$p.HasExited -and $p.Path -eq $exe) { $null = $p.CloseMainWindow() }
    }
    throw
} finally {
    foreach ($name in $vars) { [Environment]::SetEnvironmentVariable($name, $previous[$name]) }
}

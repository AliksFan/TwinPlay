param(
    [Parameter(Mandatory)][string]$PackageManifest,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$FixtureDirectory,
    [Parameter(Mandatory)][string]$ScenarioScript,
    [string]$PriorRelease = (Join-Path $PSScriptRoot '../../dist/TwinPlay-0.1.0-preview.27'),
    [string]$BaselineRoot = (Join-Path $PSScriptRoot '../..'),
    [string]$Case = 'Room',
    [string[]]$Roles = @('host','guest','observer'),
    [ValidateSet('0.1.0-preview.28','0.1.0-preview.29','0.1.0-preview.30','0.1.0-preview.31','0.1.0','0.2.0')][string]$ExpectedVersion = '0.1.0-preview.28',
    [ValidateSet('Radmin','Relay','RoomCode')][string]$Network = 'Radmin',
    [string]$VlcDirectory,
    [ValidateRange(20,900)][int]$TimeoutSeconds = 230,
    [switch]$PhysicalInput,
    [switch]$Child,
    [int]$ExpectedProtocol
)

$ErrorActionPreference = 'Stop'
$PackageManifest = (Resolve-Path -LiteralPath $PackageManifest).Path
$FixtureDirectory = (Resolve-Path -LiteralPath $FixtureDirectory).Path
$ScenarioScript = (Resolve-Path -LiteralPath $ScenarioScript).Path
$package = Get-Content -Raw -LiteralPath $PackageManifest | ConvertFrom-Json
$exe = (Get-Item -LiteralPath $package.executable.path).FullName
$version = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe).ProductVersion
if (!$ExpectedProtocol -and $ExpectedVersion -in '0.1.0-preview.28','0.1.0-preview.29','0.2.0') {
    $ExpectedProtocol = 10
}
if ($version -ne $ExpectedVersion -or $version -ne $package.version -or
    (Get-FileHash -LiteralPath $exe).Hash -ne $package.executable.sha256 -or
    ($ExpectedProtocol -and $package.protocol -ne $ExpectedProtocol)) {
    throw "Expected the exact packaged $ExpectedVersion executable."
}
if ($VlcDirectory) { $VlcDirectory = (Resolve-Path -LiteralPath $VlcDirectory).Path }

if (!$Child) {
    $output = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
    $vars = [ordered]@{
        PackageManifest = $PackageManifest; OutputDirectory = $output; FixtureDirectory = $FixtureDirectory
        ScenarioScript = $ScenarioScript; PriorRelease = $PriorRelease; BaselineRoot = $BaselineRoot
        Roles = $Roles; Case = $Case; ExpectedVersion = $ExpectedVersion; Child = $true; Network = $Network
    }
    if ($ExpectedProtocol) { $vars.ExpectedProtocol = $ExpectedProtocol }
    if ($VlcDirectory) { $vars.VlcDirectory = $VlcDirectory }
    $requestFile = Join-Path $output 'request.json'
    $vars | ConvertTo-Json | Set-Content -LiteralPath $requestFile -Encoding UTF8
    Add-Type -Path (Join-Path $PSScriptRoot 'IsolatedDesktop.cs')
    $shell = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
    if ($env:TWINPLAY_ISOLATED_RUNNER) {
        $shell = (Get-Item -LiteralPath $env:TWINPLAY_ISOLATED_RUNNER).FullName
    }
    $quote = { param([string]$s) "'" + $s.Replace("'", "''") + "'" }
    $request = & $quote $requestFile
    $trace = & $quote (Join-Path $output 'trace.txt')
    $script = & $quote $PSCommandPath
    $template = @'
$env:PSModulePath = "$PSHOME\Modules"
if (!$env:TWINPLAY_ISOLATED_RUNNER) { Start-Transcript -Path @@TRACE@@ | Out-Null }
try {
    $ErrorActionPreference = 'Stop'
    $request = Get-Content -Raw -LiteralPath @@REQUEST@@ | ConvertFrom-Json
    $parameters = @{}
    foreach ($item in $request.PSObject.Properties) { $parameters[$item.Name] = $item.Value }
    & @@SCRIPT@@ @parameters
} catch {
    Write-Host ($_ | Out-String)
    exit 1
} finally {
    if (!$env:TWINPLAY_ISOLATED_RUNNER) { Stop-Transcript | Out-Null }
}
'@
    $runner = $template.Replace('@@TRACE@@',$trace).Replace('@@REQUEST@@',$request).Replace('@@SCRIPT@@',$script)
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($runner))
    try {
        $code = [TwinPlayPreview28Desktop]::Run($shell, ('"{0}" -NoProfile -STA -ExecutionPolicy Bypass -EncodedCommand {1}' -f $shell,$encoded),
            [uint32]($TimeoutSeconds * 1000), $PhysicalInput.IsPresent)
    } finally {
        $sessionPath = Join-Path $output 'sessions.json'
        if (Test-Path -LiteralPath $sessionPath) {
            $saved = Get-Content -Raw -LiteralPath $sessionPath | ConvertFrom-Json
            foreach ($entry in $saved.processes.PSObject.Properties) {
                $identity = $entry.Value
                $running = Get-Process -Id $identity.id -ErrorAction SilentlyContinue
                if ($running -and $running.Path -eq $identity.exe -and
                    $running.StartTime.ToUniversalTime().Ticks.ToString() -eq $identity.startTicks) {
                    $running.Kill()
                    $null = $running.WaitForExit(5000)
                }
            }
        }
    }
    $resultFile = Join-Path $output 'result.json'
    if (Test-Path -LiteralPath $resultFile) { Get-Content -Raw -LiteralPath $resultFile }
    if ($code -ne 0) {
        if (Test-Path -LiteralPath (Join-Path $output 'trace.txt')) {
            Get-Content -LiteralPath (Join-Path $output 'trace.txt') -Tail 22 | Where-Object { $_.Length -lt 500 }
        }
        throw "Isolated $ExpectedVersion acceptance exited with code $code."
    }
    return
}

$OutputDirectory = (Resolve-Path -LiteralPath $OutputDirectory).Path
$address = $null
$port = $null
if ($Network -eq 'Radmin') {
    $interfaces = @([Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces() |
        Where-Object { $_.OperationalStatus -eq 'Up' -and ($_.Name -eq 'Radmin VPN' -or $_.Description -like '*Radmin VPN*') } |
        ForEach-Object { $_.GetIPProperties().UnicastAddresses } |
        Where-Object { $_.Address.AddressFamily -eq [Net.Sockets.AddressFamily]::InterNetwork -and $_.Address.GetAddressBytes()[0] -eq 26 })
    if (!$interfaces) { throw 'No active Radmin IPv4 for the same-machine room tests.' }
    $address = $interfaces[0].Address.ToString()
    $reservation = [Net.Sockets.TcpListener]::new($interfaces[0].Address, 0)
    try { $reservation.Start(); $port = $reservation.LocalEndpoint.Port } finally { $reservation.Stop() }
} elseif ($Network -eq 'RoomCode') {
    $reservation = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try { $reservation.Start(); $port = $reservation.LocalEndpoint.Port } finally { $reservation.Stop() }
}
$logs = (New-Item -ItemType Directory -Path (Join-Path $OutputDirectory 'logs')).FullName
$SessionFile = Join-Path $OutputDirectory 'sessions.json'
$record = [ordered]@{
    version=$version; exe=$exe; exeSha256=$package.executable.sha256
    address=$address; port=$port; logDirectory=$logs
    processes=[ordered]@{}
}

function Write-Preview28Sessions {
    $temp = "$SessionFile.new"
    $record | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $temp -Encoding UTF8
    if (Test-Path -LiteralPath $SessionFile) {
        [IO.File]::Replace($temp, $SessionFile, [NullString]::Value)
    } else {
        [IO.File]::Move($temp, $SessionFile)
    }
}

function Stop-Preview28Role([string]$Role) {
    $identity = $record.processes[$Role]
    if (!$identity) { return }
    $process = Get-Process -Id $identity.id -ErrorAction SilentlyContinue
    if ($process -and $process.Path -eq $identity.exe -and
        $process.StartTime.ToUniversalTime().Ticks.ToString() -eq $identity.startTicks) {
        if (!$process.CloseMainWindow() -or !$process.WaitForExit(1800)) {
            $process.Kill()
            $null = $process.WaitForExit(5000)
        }
    }
}

function Start-Preview28Role([string]$Role, [string]$Executable = $exe) {
    Stop-Preview28Role $Role
    $appFile = (Get-Item -LiteralPath $Executable).FullName
    $profile = Join-Path $OutputDirectory "profiles\$Role"
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $appFile
    $start.WorkingDirectory = Split-Path -Parent $appFile
    $start.UseShellExecute = $false
    if ($port) { $start.EnvironmentVariables['TWINPLAY_ROOM_PORT'] = [string]$port }
    $start.EnvironmentVariables['TWINPLAY_LOG_DIR'] = $logs
    $start.EnvironmentVariables['TWINPLAY_PLAYLIST_DATA'] = Join-Path $profile 'playlist'
    $start.EnvironmentVariables['TWINPLAY_WEBVIEW_DATA'] = Join-Path $profile 'webview'
    $start.EnvironmentVariables['TWINPLAY_DOUYIN_WEBVIEW_DATA'] = Join-Path $profile 'douyin-webview'
    if ($Role -eq 'host') {
        if ($env:TP_VIEWING_HOST_BILI_PROFILE) {
            $start.EnvironmentVariables['TWINPLAY_WEBVIEW_DATA'] = $env:TP_VIEWING_HOST_BILI_PROFILE
        }
        if ($env:TP_VIEWING_HOST_DOUYIN_PROFILE) {
            $start.EnvironmentVariables['TWINPLAY_DOUYIN_WEBVIEW_DATA'] = $env:TP_VIEWING_HOST_DOUYIN_PROFILE
        }
    }
    $start.EnvironmentVariables['TWINPLAY_CHAT_DATA'] = Join-Path $profile 'chat'
    $start.EnvironmentVariables['TWINPLAY_SHORT_DATA'] = Join-Path $profile 'short'
    $start.EnvironmentVariables['TWINPLAY_SHORTCUT_DATA'] = Join-Path $profile 'shortcuts'
    if ($VlcDirectory) {
        $start.EnvironmentVariables['TWINPLAY_VLC_HOME'] = $VlcDirectory
    } else { $start.EnvironmentVariables.Remove('TWINPLAY_VLC_HOME') }
    $process = [Diagnostics.Process]::Start($start)
    $record.processes[$Role] = [ordered]@{
        id=$process.Id; startTicks=$process.StartTime.ToUniversalTime().Ticks.ToString()
        exe=$appFile; sha256=(Get-FileHash -LiteralPath $appFile).Hash; profile=$profile
    }
    Write-Preview28Sessions
    if (!$process.WaitForInputIdle(15000) -or $process.HasExited -or $process.MainModule.FileName -ne $appFile) {
        throw "Expected the assigned $Role window."
    }
    if (Get-Variable session -ErrorAction SilentlyContinue) {
        $property = [PSNoteProperty]::new($Role, [PSCustomObject]$record.processes[$Role])
        $session.processes.PSObject.Properties.Remove($Role)
        $session.processes.PSObject.Properties.Add($property)
    }
}

$result = [ordered]@{
    scenario=(Split-Path -Leaf $ScenarioScript); case=$Case; executable=$exe; sha256=$record.exeSha256
    fixtureDirectory=$FixtureDirectory; network=$Network; port=$port
    checks=[Collections.Generic.List[object]]::new(); passed=$false
}
try {
    $commonUi = Join-Path $PSScriptRoot 'Preview28Ui.ps1'
    . $ScenarioScript
    . $commonUi
    if (Get-Command Initialize-Preview28Scenario -CommandType Function -ErrorAction SilentlyContinue) {
        Initialize-Preview28Scenario
    }
    $roleExecutable = Get-Command Get-Preview28RoleExecutable -CommandType Function -ErrorAction SilentlyContinue
    foreach ($role in $Roles) {
        if ($roleExecutable) {
            Start-Preview28Role $role (& $roleExecutable $role)
        } else {
            Start-Preview28Role $role
        }
    }
    . (Join-Path $PSScriptRoot '../preview24/AcceptanceUi.ps1') -SessionFile $SessionFile -BaselineRoot $BaselineRoot
    . $commonUi
    Test-Preview28Scenario
    $result.passed = $true
} catch {
    $result.error = $_.ToString()
    $result.position = $_.InvocationInfo.PositionMessage
    throw
} finally {
    try {
        $result | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'result.json') -Encoding UTF8
    } finally {
        foreach ($role in @($record.processes.Keys)) { Stop-Preview28Role $role }
    }
}

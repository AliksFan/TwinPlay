param(
    [Parameter(Mandatory)][string]$PackageManifest,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$FixtureDirectory,
    [ValidateSet('RelayLocal','RelayBilibili','RelayPublic','Radmin','RoomCodeLocal','RoomCodeBilibili','RoomCodeRoutes','RoomCodeRouteCompatibility','RoomCodeWan','RoomCodeEcsFirst')][string]$Case = 'RelayLocal',
    [string]$Python,
    [string]$OpenSsl,
    [string]$VlcDirectory,
    [string]$BaselineRoot = (Join-Path $PSScriptRoot '../..'),
    [string]$ExpectedVersion,
    [string]$DirectoryServer,
    [string]$LegacyClient
)

$ErrorActionPreference = 'Stop'
$roomCode = $Case -like 'RoomCode*'
$mixedRoom = $roomCode -and $Case -notin 'RoomCodeBilibili','RoomCodeWan','RoomCodeEcsFirst'
$environment = @{}
$variables = 'TWINPLAY_RELAY_HOST','TWINPLAY_RELAY_PORT','TWINPLAY_RELAY_CERT_SHA256',
    'TP30_TEST_PYTHON','TP30_TEST_CERT','TP30_TEST_KEY','TP31_TEST_DIRECTORY_SERVER','TP31_TEST_LEGACY_CLIENT'
foreach ($name in $variables) { $environment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }
$tls = $null
try {
    $env:TP31_TEST_LEGACY_CLIENT = if ($LegacyClient) { (Get-Item -LiteralPath $LegacyClient).FullName }
    $env:TP31_TEST_DIRECTORY_SERVER = if ($DirectoryServer) {
        $serverFile = Get-Item -LiteralPath $DirectoryServer
        if ($serverFile.PSIsContainer -or $serverFile.Name -cne 'server.py') { throw 'Pass the path to the comparison server.py.' }
        $serverFile.FullName
    }
    if (!$ExpectedVersion) {
        $ExpectedVersion = if ($roomCode) { '0.2.0' } else { '0.1.0-preview.30' }
    }
    if ($roomCode -or $Case -in 'RelayLocal','RelayBilibili') {
        if (!$Python -or !$OpenSsl) { throw 'Pass Python and OpenSSL executable paths for the loopback relay.' }
        $tls = (New-Item -ItemType Directory -Path "$OutputDirectory-tls").FullName
        $env:TP30_TEST_PYTHON = (Resolve-Path -LiteralPath $Python).Path
        $env:TP30_TEST_CERT = Join-Path $tls 'cert.pem'
        $env:TP30_TEST_KEY = Join-Path $tls 'key.pem'
        $opensslExe = (Resolve-Path -LiteralPath $OpenSsl).Path
        $null = & $opensslExe req -x509 -newkey rsa:2048 -sha256 -nodes -days 1 -subj '/CN=localhost' -keyout $env:TP30_TEST_KEY -out $env:TP30_TEST_CERT -quiet
        if ($LASTEXITCODE) { throw 'Could not generate the isolated loopback relay certificate.' }
        $der = Join-Path $tls 'cert.der'
        & $opensslExe x509 -in $env:TP30_TEST_CERT -outform DER -out $der
        if ($LASTEXITCODE) { throw 'Could not read the isolated loopback certificate.' }
        $env:TWINPLAY_RELAY_CERT_SHA256 = (Get-FileHash -LiteralPath $der).Hash
        $env:TWINPLAY_RELAY_HOST = '127.0.0.1'
        $reserve = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
        try {
            $reserve.Start()
            $env:TWINPLAY_RELAY_PORT = [string]$reserve.LocalEndpoint.Port
        } finally { $reserve.Stop() }
    }
    if ($Case -eq 'RelayPublic' -and (!$env:TWINPLAY_RELAY_HOST -or !$env:TWINPLAY_RELAY_PORT)) {
        throw 'Set the public relay configuration in the isolated process environment.'
    }
    $scenario = switch ($Case) {
        'RoomCodeEcsFirst' { Join-Path $PSScriptRoot '../room-code/Test-EcsFirst.ps1'; break }
        { $roomCode } { Join-Path $PSScriptRoot '../room-code/Test-RoomCode.ps1' }
        default { Join-Path $PSScriptRoot 'Test-RelayRoom.ps1' }
    }
    $spec = @{
        PackageManifest=$PackageManifest; OutputDirectory=$OutputDirectory; FixtureDirectory=$FixtureDirectory
        ScenarioScript=$scenario
        BaselineRoot=$BaselineRoot; Case=$Case
        ExpectedVersion=$ExpectedVersion
        TimeoutSeconds=$(if ($Case -eq 'RoomCodeLocal' -or $LegacyClient) { 410 } else { 260 })
        Roles=$(if ($mixedRoom) { @('host','guest','observer','newcomer') } elseif ($Case -in 'RelayLocal','RoomCodeWan','RoomCodeEcsFirst') { @('host','guest','observer') } else { @('host','guest') })
        Network=$(if ($roomCode) { 'RoomCode' } elseif ($Case -eq 'Radmin') { 'Radmin' } else { 'Relay' })
    }
    if ($VlcDirectory) { $spec.VlcDirectory = $VlcDirectory }
    & (Join-Path $PSScriptRoot '../preview28/Invoke-IsolatedPreview28.ps1') @spec
} finally {
    $identityFile = Join-Path $OutputDirectory 'relay-process.json'
    if (Test-Path -LiteralPath $identityFile) {
        $identity = Get-Content -LiteralPath $identityFile -Raw | ConvertFrom-Json
        $relay = Get-Process -Id $identity.id -ErrorAction SilentlyContinue
        if ($relay -and $relay.Path -eq $identity.path -and
            $relay.StartTime.ToUniversalTime().Ticks.ToString() -eq $identity.startTicks) {
            $relay.Kill()
            $null = $relay.WaitForExit(5000)
        }
    }
    if ($tls) {
        foreach ($name in 'key.pem','cert.pem','cert.der') {
            $artifact = Join-Path $tls $name
            if (Test-Path -LiteralPath $artifact) { Remove-Item -LiteralPath $artifact }
        }
    }
    foreach ($name in $variables) {
        if ($null -eq $environment[$name]) {
            Remove-Item -LiteralPath "Env:\$name" -ErrorAction SilentlyContinue
        } else {
            [Environment]::SetEnvironmentVariable($name, $environment[$name], 'Process')
        }
    }
}

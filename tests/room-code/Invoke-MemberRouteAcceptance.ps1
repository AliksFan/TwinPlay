param(
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][string]$FixtureDirectory,
    [Parameter(Mandatory)][string]$VlcDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$Python,
    [Parameter(Mandatory)][string]$OpenSsl,
    [string]$BaselineServer,
    [switch]$LegacyRelay,
    [ValidateSet('reject','lose-ack','terminal')][string]$FaultMode = 'reject',
    [ValidateSet('cancel-first','cancel-second','direct-fallback')][string]$ProbeBoundary,
    [switch]$ExpectPrematureOutcome
)

$ErrorActionPreference = 'Stop'
$Candidate = (Get-Item -LiteralPath $Candidate).FullName
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$setup = (New-Item -ItemType Directory -Path "$OutputDirectory-setup").FullName
$manifest = Join-Path $setup 'candidate.json'
[ordered]@{ version='0.2.0'; protocol=10; executable=@{ path=$Candidate; sha256=(Get-FileHash -LiteralPath $Candidate).Hash } } |
    ConvertTo-Json | Set-Content -LiteralPath $manifest -Encoding UTF8
$variables = 'TWINPLAY_RELAY_HOST','TWINPLAY_RELAY_PORT','TWINPLAY_RELAY_CERT_SHA256',
    'TWINPLAY_TEST_RADMIN_LOOPBACK','TP30_TEST_PYTHON','TP30_TEST_CERT','TP30_TEST_KEY','TP31_TEST_DIRECTORY_SERVER',
    'TP31_MEMBER_ROUTE_FAULT','TP31_PROBE_BOUNDARY'
$saved = @{}
foreach ($name in $variables) { $saved[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }
try {
    if ($LegacyRelay -and !$BaselineServer) { throw 'Legacy relay acceptance requires the baseline server source.' }
    if ($BaselineServer) {
        $env:TP31_TEST_DIRECTORY_SERVER = (Get-Item -LiteralPath $BaselineServer).FullName
    } else {
        $env:TP31_TEST_DIRECTORY_SERVER = $null
    }
    $env:TP30_TEST_PYTHON = (Get-Item -LiteralPath $Python).FullName
    $env:TP30_TEST_CERT = Join-Path $setup 'cert.pem'
    $env:TP30_TEST_KEY = Join-Path $setup 'key.pem'
    $der = Join-Path $setup 'cert.der'
    & $OpenSsl req -x509 -newkey rsa:2048 -sha256 -nodes -days 1 -subj '/CN=localhost' -keyout $env:TP30_TEST_KEY -out $env:TP30_TEST_CERT -quiet
    if ($LASTEXITCODE) { throw 'Could not generate the isolated relay certificate.' }
    & $OpenSsl x509 -in $env:TP30_TEST_CERT -outform DER -out $der
    if ($LASTEXITCODE) { throw 'Could not read the isolated relay certificate.' }
    $env:TWINPLAY_RELAY_CERT_SHA256 = (Get-FileHash -LiteralPath $der).Hash
    $env:TWINPLAY_RELAY_HOST = '127.0.0.1'
    $env:TWINPLAY_TEST_RADMIN_LOOPBACK = '1'
    $env:TP31_MEMBER_ROUTE_FAULT = $FaultMode
    $env:TP31_PROBE_BOUNDARY = $ProbeBoundary
    $reserve = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
    try { $reserve.Start(); $env:TWINPLAY_RELAY_PORT = [string]$reserve.LocalEndpoint.Port }
    finally { $reserve.Stop() }

    $scenario = if ($LegacyRelay) { 'MemberRoutesLegacyRelay' } elseif ($BaselineServer) { 'MemberRoutesBaseline' } else { 'MemberRoutes' }
    $scriptName = 'Test-MemberRoutes.ps1'
    $roles = @('host','guest','observer')
    if ($ProbeBoundary) {
        $scenario = if ($ExpectPrematureOutcome) { 'ProbeBoundaryBaseline' } else { 'ProbeBoundary' }
        $scriptName = 'Test-ProbeBoundary.ps1'
        $roles = @('host','guest')
    }
    & (Join-Path $PSScriptRoot '../preview28/Invoke-IsolatedPreview28.ps1') `
        -PackageManifest $manifest -OutputDirectory $OutputDirectory -FixtureDirectory $FixtureDirectory `
        -ScenarioScript (Join-Path $PSScriptRoot $scriptName) -Roles $roles `
        -Case $scenario -ExpectedVersion '0.2.0' -Network RoomCode -VlcDirectory $VlcDirectory -TimeoutSeconds 230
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
    foreach ($name in 'key.pem','cert.pem','cert.der') {
        $file = Join-Path $setup $name
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
    }
    foreach ($name in $variables) { [Environment]::SetEnvironmentVariable($name, $saved[$name], 'Process') }
}

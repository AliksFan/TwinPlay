param(
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][string]$FixtureDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$VlcDirectory,
    [Parameter(Mandatory)][string]$Python,
    [Parameter(Mandatory)][string]$OpenSsl,
    [ValidateSet('ChatLocal','ChatMixed','ChatOldGuest','ChatOldHost','ChatLayout','ChatIdle','ChatPlacement','ChatEcsDrop','ChatEcsDelay','ChatEcsLeave')][string]$Case = 'ChatLocal',
    [string]$PriorRelease,
    [string]$BaselineRoot = (Join-Path $PSScriptRoot '../..')
)

$ErrorActionPreference = 'Stop'
$Candidate = (Get-Item -LiteralPath $Candidate).FullName
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$setup = (New-Item -ItemType Directory -Path "$OutputDirectory-setup").FullName
$manifest = Join-Path $setup 'candidate.json'
[ordered]@{ version='0.2.0'; protocol=10; executable=@{ path=$Candidate; sha256=(Get-FileHash -LiteralPath $Candidate).Hash } } |
    ConvertTo-Json | Set-Content -LiteralPath $manifest -Encoding UTF8
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
$references = @('WPF/WindowsBase.dll','WPF/PresentationCore.dll','WPF/PresentationFramework.dll',
    'WPF/UIAutomationTypes.dll','System.Xaml.dll') | ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$driver = Join-Path $setup 'ChatInputDriver.exe'
& (Join-Path $framework csc.exe) /nologo /target:winexe /platform:x64 /warnaserror+ /codepage:65001 `
    "/out:$driver" @references (Join-Path $PSScriptRoot 'ChatInputDriver.cs') (Join-Path $PSScriptRoot 'ChatWpfPointer.cs')
if ($LASTEXITCODE) { throw 'Could not compile the isolated input driver.' }

$variables = 'TWINPLAY_RELAY_HOST','TWINPLAY_RELAY_PORT','TWINPLAY_RELAY_CERT_SHA256',
    'TP30_TEST_PYTHON','TP30_TEST_CERT','TP30_TEST_KEY','TP_CHAT_TEST_CANDIDATE','TP_CHAT_TEST_DRIVER'
$saved = @{}
foreach ($name in $variables) { $saved[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }
try {
    $env:TP_CHAT_TEST_CANDIDATE = $Candidate
    $env:TP_CHAT_TEST_DRIVER = $driver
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
    $reserve = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
    try { $reserve.Start(); $env:TWINPLAY_RELAY_PORT = [string]$reserve.LocalEndpoint.Port }
    finally { $reserve.Stop() }

    $roles = switch ($Case) {
        { $_ -in 'ChatLayout','ChatIdle','ChatPlacement' } { @('host'); break }
        { $_ -like 'ChatOld*' } { @('host','guest'); break }
        default { @('host','guest','observer') }
    }
    & (Join-Path $PSScriptRoot '../preview28/Invoke-IsolatedPreview28.ps1') `
        -PackageManifest $manifest -OutputDirectory $OutputDirectory -FixtureDirectory $FixtureDirectory `
        -ScenarioScript (Join-Path $PSScriptRoot 'Test-RoomChat.ps1') -PriorRelease $PriorRelease `
        -BaselineRoot $BaselineRoot -Case $Case -Roles $roles -ExpectedVersion '0.2.0' -Network RoomCode `
        -VlcDirectory $VlcDirectory -TimeoutSeconds 330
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

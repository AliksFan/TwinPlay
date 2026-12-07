param(
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][string]$FixtureDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$VlcDirectory,
    [Parameter(Mandatory)][string]$Python,
    [Parameter(Mandatory)][string]$OpenSsl,
    [ValidateSet('DefaultOff','DefaultOn','CinemaTools','CinemaSave','ShortOff','ShortOn','PublicPlayback','SignedRotation','AccountUi','Shortcuts','ShortSocial','ShortPreloadPublic','ShortPreloadSources','ShortPreloadHandoff')][string]$Case = 'DefaultOff',
    [string]$HostBilibiliProfileDirectory,
    [string]$HostDouyinProfileDirectory,
    [string]$BaselineRoot = (Join-Path $PSScriptRoot '../..')
)

$ErrorActionPreference = 'Stop'
$Candidate = (Get-Item -LiteralPath $Candidate).FullName
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$setup = (New-Item -ItemType Directory -Path "$OutputDirectory-setup").FullName
$manifest = Join-Path $setup 'candidate.json'
[ordered]@{ version='0.2.0'; protocol=13; executable=@{
    path=$Candidate; sha256=(Get-FileHash -LiteralPath $Candidate).Hash
} } | ConvertTo-Json | Set-Content -LiteralPath $manifest -Encoding UTF8

$names = 'TWINPLAY_RELAY_HOST','TWINPLAY_RELAY_PORT','TWINPLAY_RELAY_CERT_SHA256',
    'TP30_TEST_PYTHON','TP30_TEST_CERT','TP30_TEST_KEY','TP_VIEWING_PUBLIC_DRIVER',
    'TP_VIEWING_HOST_BILI_PROFILE','TP_VIEWING_HOST_DOUYIN_PROFILE'
$saved = @{}
foreach ($name in $names) { $saved[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }
try {
    if ($Case -in 'SignedRotation','ShortPreloadSources') {
        if ($Case -eq 'SignedRotation' -and (!$HostBilibiliProfileDirectory -or !$HostDouyinProfileDirectory) -or
            $Case -eq 'ShortPreloadSources' -and !$HostBilibiliProfileDirectory -and !$HostDouyinProfileDirectory) {
            throw 'Signed rotation requires both existing, authorized host profile directories.'
        }
        $activeWebViews = Get-CimInstance Win32_Process -Filter "Name='msedgewebview2.exe'"
        $testProfiles = @{ TP_VIEWING_HOST_BILI_PROFILE=$HostBilibiliProfileDirectory
            TP_VIEWING_HOST_DOUYIN_PROFILE=$HostDouyinProfileDirectory }
        foreach ($variable in $testProfiles.Keys) {
            $entry = $testProfiles[$variable]
            if (!$entry) { [Environment]::SetEnvironmentVariable($variable, $null, 'Process'); continue }
            $profile = Get-Item -LiteralPath $entry
            if (!$profile.PSIsContainer) { throw 'The requested platform profiles must be directories.' }
            if ($activeWebViews | Where-Object { $_.CommandLine -like ('*' + [WildcardPattern]::Escape($profile.FullName) + '*') }) {
                throw 'One of the requested profile folders is in use by another WebView2 process.'
            }
            [Environment]::SetEnvironmentVariable($variable, $profile.FullName, 'Process')
        }
    }
    $env:TP30_TEST_PYTHON = (Get-Item -LiteralPath $Python).FullName
    $env:TP30_TEST_CERT = Join-Path $setup 'cert.pem'
    $env:TP30_TEST_KEY = Join-Path $setup 'key.pem'
    $der = Join-Path $setup 'cert.der'
    & $OpenSsl req -x509 -newkey rsa:2048 -sha256 -nodes -days 1 -subj '/CN=localhost' -keyout $env:TP30_TEST_KEY -out $env:TP30_TEST_CERT -quiet
    if ($LASTEXITCODE) { throw 'Could not generate the temporary TLS certificate.' }
    & $OpenSsl x509 -in $env:TP30_TEST_CERT -outform DER -out $der
    if ($LASTEXITCODE) { throw 'Could not calculate the TLS pin.' }
    $env:TWINPLAY_RELAY_CERT_SHA256 = (Get-FileHash -LiteralPath $der).Hash
    $env:TWINPLAY_RELAY_HOST = '127.0.0.1'
    $reserve = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
    try { $reserve.Start(); $env:TWINPLAY_RELAY_PORT = [string]$reserve.LocalEndpoint.Port }
    finally { $reserve.Stop() }

    $roles = @('host','guest','observer')
    $scenario = if ($Case -like 'Short*') { 'Test-ShortViewing.ps1' } else { 'Test-ViewingModes.ps1' }
    if ($Case -in 'CinemaTools','CinemaSave') { $scenario = 'Test-CinemaTools.ps1' }
    if ($Case -eq 'AccountUi') { $scenario = 'Test-AccountUi.ps1' }
    if ($Case -eq 'Shortcuts') {
        $scenario = 'Test-Shortcuts.ps1'
        $roles = @('host')
    }
    $publicScenarios = @{ PublicPlayback='Test-PublicShortPlayback.ps1'; ShortSocial='Test-ShortSocial.ps1';
        ShortPreloadPublic='Test-ShortPreloadPublic.ps1'; ShortPreloadHandoff='Test-ShortPreloadPublic.ps1' }
    if ($publicScenarios.ContainsKey($Case)) {
        $scenario = $publicScenarios[$Case]
        $roles = if ($Case -eq 'ShortPreloadHandoff') { @('guest') } else { @('guest','observer') }
        $package = Split-Path -Parent $Candidate
        $framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
        $references = @('WPF/PresentationFramework.dll','WPF/PresentationCore.dll','WPF/WindowsBase.dll',
            'System.Xaml.dll','System.Drawing.dll','System.Web.dll','System.Web.Extensions.dll','WPF/UIAutomationTypes.dll') |
            ForEach-Object { '/reference:' + (Join-Path $framework $_) }
        $references += (Get-ChildItem -LiteralPath $package -Filter '*.dll' -File |
            Where-Object Name -ne 'WebView2Loader.dll').FullName | ForEach-Object { '/reference:' + $_ }
        $sources = (Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot '../../src') -Filter '*.cs' -File).FullName
        $env:TP_VIEWING_PUBLIC_DRIVER = Join-Path $setup 'PublicShortRoomDriver.exe'
        $compiler = Join-Path $framework 'csc.exe'
        $arguments = @('/nologo','/codepage:65001','/target:exe','/platform:x64','/main:TwinPlay.PublicShortRoomDriver',
            "/out:$env:TP_VIEWING_PUBLIC_DRIVER")
        & $compiler @arguments @references @sources (Join-Path $PSScriptRoot 'PublicShortRoomDriver.cs')
        if ($LASTEXITCODE) { throw 'Could not compile the local public replay driver.' }
    }
    $timeout = 420
    if ($Case -eq 'ShortPreloadPublic') { $timeout = 530 }
    if ($Case -eq 'ShortPreloadSources') {
        $scenario = 'Test-ShortPreloadSources.ps1'
        $timeout = 580
    }
    if ($Case -eq 'SignedRotation') {
        $scenario = 'Test-SignedRotation.ps1'
        $timeout = 600
    }
    & (Join-Path $PSScriptRoot '../preview28/Invoke-IsolatedPreview28.ps1') `
        -PackageManifest $manifest -OutputDirectory $OutputDirectory -FixtureDirectory $FixtureDirectory `
        -ScenarioScript (Join-Path $PSScriptRoot $scenario) -Case $Case `
        -BaselineRoot $BaselineRoot -ExpectedVersion '0.2.0' -ExpectedProtocol 13 -Network RoomCode -Roles $roles `
        -VlcDirectory $VlcDirectory -TimeoutSeconds $timeout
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
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $saved[$name], 'Process') }
}

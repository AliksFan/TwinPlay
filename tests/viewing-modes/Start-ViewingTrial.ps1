param(
    [string]$Python = 'python.exe',
    [string]$OpenSsl = (Join-Path $env:ProgramFiles 'Git/usr/bin/openssl.exe'),
    [string]$HostBilibiliProfileDirectory,
    [string]$HostDouyinProfileDirectory
)

$ErrorActionPreference = 'Stop'
$app = (Get-Item -LiteralPath (Join-Path $PSScriptRoot 'app/TwinPlay.exe')).FullName
$server = (Get-Item -LiteralPath (Join-Path $PSScriptRoot 'relay/server.py')).FullName
if ($HostBilibiliProfileDirectory) {
    $item = Get-Item -LiteralPath $HostBilibiliProfileDirectory
    if (!$item.PSIsContainer) { throw 'The Bilibili profile path must be a directory.' }
    $HostBilibiliProfileDirectory = $item.FullName
}
if ($HostDouyinProfileDirectory) {
    $item = Get-Item -LiteralPath $HostDouyinProfileDirectory
    if (!$item.PSIsContainer) { throw 'The Douyin profile path must be a directory.' }
    $HostDouyinProfileDirectory = $item.FullName
}
$pythonExe = (Get-Command $Python -CommandType Application -ErrorAction Stop).Source
$session = (New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot ('trial-state/' + [guid]::NewGuid().ToString('N')))).FullName
$profileRoot = (New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot 'trial-profiles') -Force).FullName
$trialLock = [IO.File]::Open((Join-Path $profileRoot 'launcher.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
$cert = Join-Path $session 'cert.pem'
$key = Join-Path $session 'key.pem'
$der = Join-Path $session 'cert.der'
$database = Join-Path $session 'rooms.sqlite3'
$players = [Collections.Generic.List[Diagnostics.Process]]::new()
$relay = $null
try {
    & $OpenSsl req -x509 -newkey rsa:2048 -sha256 -nodes -days 1 -subj '/CN=localhost' -keyout $key -out $cert -quiet
    if ($LASTEXITCODE) { throw 'Could not generate a local trial certificate.' }
    & $OpenSsl x509 -in $cert -outform DER -out $der
    if ($LASTEXITCODE) { throw 'Could not read the local trial certificate.' }
    $sha256 = [Security.Cryptography.SHA256]::Create()
    try { $pin = [BitConverter]::ToString($sha256.ComputeHash([IO.File]::ReadAllBytes($der))).Replace('-', '') }
    finally { $sha256.Dispose() }
    $direct = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
    try {
        $direct.Start()
        $listener.Start()
        $roomPort = $direct.LocalEndpoint.Port
        $port = $listener.LocalEndpoint.Port
    } finally {
        $listener.Stop()
        $direct.Stop()
    }
    $arguments = '-B -u "{0}" --bind 127.0.0.1 --port {1} --cert "{2}" --key "{3}" --room-code-db "{4}"' -f $server,$port,$cert,$key,$database
    $options = @{
        FilePath=$pythonExe; ArgumentList=$arguments; WindowStyle='Hidden'; PassThru=$true
        RedirectStandardOutput=(Join-Path $session 'relay.stdout'); RedirectStandardError=(Join-Path $session 'relay.stderr')
    }
    $relay = Start-Process @options
    $ready = $false
    for ($attempt = 0; $attempt -lt 60 -and !$ready -and !$relay.HasExited; $attempt++) {
        $socket = [Net.Sockets.TcpClient]::new()
        try { $socket.Connect('127.0.0.1', $port); $ready = $true }
        catch [Net.Sockets.SocketException] { Start-Sleep -Milliseconds 150 }
        finally { $socket.Dispose() }
    }
    if (!$ready -or $relay.HasExited) { throw "The local trial relay did not open. See $session." }

    foreach ($role in 'host','guest','observer') {
        $profile = Join-Path $profileRoot $role
        $start = [Diagnostics.ProcessStartInfo]::new($app)
        $start.WorkingDirectory = Split-Path -Parent $app
        $start.UseShellExecute = $false
        $start.EnvironmentVariables['TWINPLAY_RELAY_HOST'] = '127.0.0.1'
        $start.EnvironmentVariables['TWINPLAY_RELAY_PORT'] = [string]$port
        $start.EnvironmentVariables['TWINPLAY_RELAY_CERT_SHA256'] = $pin
        $start.EnvironmentVariables['TWINPLAY_ROOM_PORT'] = [string]$roomPort
        $start.EnvironmentVariables['TWINPLAY_VLC_HOME'] = Join-Path $start.WorkingDirectory 'libvlc/win-x64'
        $start.EnvironmentVariables['TWINPLAY_LOG_DIR'] = Join-Path $session "$role-logs"
        $start.EnvironmentVariables['TWINPLAY_PLAYLIST_DATA'] = Join-Path $profile 'playlist'
        $start.EnvironmentVariables['TWINPLAY_WEBVIEW_DATA'] = Join-Path $profile 'webview'
        $start.EnvironmentVariables['TWINPLAY_DOUYIN_WEBVIEW_DATA'] = Join-Path $profile 'douyin-webview'
        if ($role -eq 'host') {
            if ($HostBilibiliProfileDirectory) { $start.EnvironmentVariables['TWINPLAY_WEBVIEW_DATA'] = $HostBilibiliProfileDirectory }
            if ($HostDouyinProfileDirectory) { $start.EnvironmentVariables['TWINPLAY_DOUYIN_WEBVIEW_DATA'] = $HostDouyinProfileDirectory }
        }
        $start.EnvironmentVariables['TWINPLAY_CHAT_DATA'] = Join-Path $profile 'chat'
        $start.EnvironmentVariables['TWINPLAY_SHORT_DATA'] = Join-Path $profile 'short'
        $start.EnvironmentVariables['TWINPLAY_SHORTCUT_DATA'] = Join-Path $profile 'shortcuts'
        $players.Add([Diagnostics.Process]::Start($start))
    }
    Write-Host "TwinPlay local trial. Logs are saved at $session. Role profiles are saved at $profileRoot."
    Write-Host 'Create a room in one window and enter its code in the other two. Close all three windows to end the trial.'
    foreach ($player in $players) { $player.WaitForExit() }
} finally {
    if ($relay -and !$relay.HasExited) {
        $relay.Kill()
        $null = $relay.WaitForExit(5000)
    }
    foreach ($file in $cert,$key,$der) {
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
    }
    $trialLock.Dispose()
}

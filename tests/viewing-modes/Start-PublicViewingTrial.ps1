param()

$ErrorActionPreference = 'Stop'
$app = Get-Item -LiteralPath (Join-Path $PSScriptRoot 'app/TwinPlay.exe')
$relayConfig = Join-Path $app.DirectoryName 'TwinPlay.relay.conf'
if (!(Test-Path -LiteralPath $relayConfig -PathType Leaf)) {
    throw 'Place the approved public relay configuration at app/TwinPlay.relay.conf on both PCs.'
}

$vlc = Join-Path $app.DirectoryName 'libvlc/win-x64'
if (!(Test-Path -LiteralPath (Join-Path $vlc 'libvlc.dll') -PathType Leaf)) {
    throw 'The trial package must include VLC at app/libvlc/win-x64.'
}

$state = Join-Path $PSScriptRoot 'public-trial-state'
$start = [Diagnostics.ProcessStartInfo]::new($app.FullName)
$start.WorkingDirectory = $app.DirectoryName
$start.UseShellExecute = $false
foreach ($name in 'TWINPLAY_RELAY_HOST','TWINPLAY_RELAY_PORT','TWINPLAY_RELAY_CERT_SHA256','TWINPLAY_ROOM_PORT') {
    $start.EnvironmentVariables.Remove($name)
}
$start.EnvironmentVariables['TWINPLAY_VLC_HOME'] = $vlc
$start.EnvironmentVariables['TWINPLAY_LOG_DIR'] = Join-Path $state 'logs'
$start.EnvironmentVariables['TWINPLAY_PLAYLIST_DATA'] = Join-Path $state 'playlist'
$start.EnvironmentVariables['TWINPLAY_WEBVIEW_DATA'] = Join-Path $state 'webview'
$start.EnvironmentVariables['TWINPLAY_DOUYIN_WEBVIEW_DATA'] = Join-Path $state 'douyin-webview'
$start.EnvironmentVariables['TWINPLAY_CHAT_DATA'] = Join-Path $state 'chat'
$start.EnvironmentVariables['TWINPLAY_SHORT_DATA'] = Join-Path $state 'short'

$player = [Diagnostics.Process]::Start($start)
$player.Dispose()

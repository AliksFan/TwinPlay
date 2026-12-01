param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [Parameter(Mandatory)][string]$LocalVideo,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$SourceDirectory = (Join-Path $PSScriptRoot '../../src')
)
$ErrorActionPreference = 'Stop'
$package = (Resolve-Path -LiteralPath $PackageDirectory).Path
$clip = (Resolve-Path -LiteralPath $LocalVideo).Path
$output = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
$compiler = Join-Path $framework csc.exe
$harness = Join-Path $output RoomProtocol.exe
$sources = (Get-ChildItem -LiteralPath $SourceDirectory -Filter '*.cs' -File).FullName
$references = @('WPF/PresentationFramework.dll', 'WPF/PresentationCore.dll', 'WPF/WindowsBase.dll',
    'System.Xaml.dll', 'System.Drawing.dll', 'System.Web.dll', 'System.Web.Extensions.dll', 'WPF/UIAutomationTypes.dll') |
    ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$references += (Get-ChildItem -LiteralPath $package -Filter '*.dll' -File |
    Where-Object Name -ne 'WebView2Loader.dll').FullName | ForEach-Object { '/reference:' + $_ }
& $compiler /nologo /utf8output /codepage:65001 /target:exe /platform:x64 /warnaserror+ '/main:TwinPlay.RoomProtocolTests' `
    "/out:$harness" @references @sources (Join-Path $PSScriptRoot RoomProtocol.cs)
if ($LASTEXITCODE) { throw 'Protocol harness failed to compile' }

$address = Get-NetIPAddress -AddressFamily IPv4 | Where-Object {
    $_.InterfaceAlias -eq 'Radmin VPN' -and $_.IPAddress -like '26.*' -and $_.AddressState -eq 'Preferred'
} | Select-Object -First 1 -ExpandProperty IPAddress
if (!$address) { throw 'A local Radmin IPv4 address is required' }
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Parse($address), 0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
$oldPort = $env:TWINPLAY_ROOM_PORT
$oldLog = $env:TWINPLAY_LOG_DIR
try {
    $env:TWINPLAY_ROOM_PORT = [string]$port
    $env:TWINPLAY_LOG_DIR = Join-Path $output logs
    & $harness $address $clip | Tee-Object -FilePath (Join-Path $output protocol.txt)
    if ($LASTEXITCODE) { throw 'Room protocol checks failed' }
} finally {
    $env:TWINPLAY_ROOM_PORT = $oldPort
    $env:TWINPLAY_LOG_DIR = $oldLog
}

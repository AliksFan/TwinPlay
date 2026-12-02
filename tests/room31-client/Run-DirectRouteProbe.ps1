param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$SourceRoot = (Join-Path $PSScriptRoot '../..'),
    [string]$PackageDirectory
)

$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath $SourceRoot).Path
$output = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
if (!$PackageDirectory) {
    $PackageDirectory = Join-Path $output 'app'
    & (Join-Path $source 'Build.ps1') -OutputDirectory $PackageDirectory | Out-Null
}
$package = (Resolve-Path -LiteralPath $PackageDirectory).Path
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
$sources = (Get-ChildItem -LiteralPath (Join-Path $source 'src') -Filter '*.cs' -File).FullName
$references = @('WPF/PresentationFramework.dll', 'WPF/PresentationCore.dll', 'WPF/WindowsBase.dll',
    'System.Xaml.dll', 'System.Drawing.dll', 'System.Web.dll', 'System.Web.Extensions.dll', 'WPF/UIAutomationTypes.dll') |
    ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$references += (Get-ChildItem -LiteralPath $package -Filter '*.dll' -File |
    Where-Object Name -ne 'WebView2Loader.dll').FullName | ForEach-Object { '/reference:' + $_ }
$harness = Join-Path $output 'DirectRouteProbe.exe'
& (Join-Path $framework 'csc.exe') /nologo /utf8output /codepage:65001 /target:exe /platform:x64 /warnaserror+ `
    /main:TwinPlay.DirectRouteProbe "/out:$harness" @references @sources (Join-Path $PSScriptRoot 'DirectRouteProbe.cs')
if ($LASTEXITCODE) { throw 'Direct route probe failed to compile.' }

$savedPort = $env:TWINPLAY_ROOM_PORT
$savedLog = $env:TWINPLAY_LOG_DIR
try {
    $reserve = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try { $reserve.Start(); $env:TWINPLAY_ROOM_PORT = [string]$reserve.LocalEndpoint.Port }
    finally { $reserve.Stop() }
    $env:TWINPLAY_LOG_DIR = Join-Path $output 'logs'
    & $harness | Tee-Object -FilePath (Join-Path $output 'direct-route-probe.txt')
    if ($LASTEXITCODE) { throw 'Direct route checks failed.' }
} finally {
    $env:TWINPLAY_ROOM_PORT = $savedPort
    $env:TWINPLAY_LOG_DIR = $savedLog
}

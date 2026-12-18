param(
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$candidatePath = (Get-Item -LiteralPath $Candidate).FullName
$package = Split-Path -Parent $candidatePath
$output = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
$references = @('WPF/PresentationFramework.dll','WPF/PresentationCore.dll','WPF/WindowsBase.dll',
    'System.Xaml.dll','System.Drawing.dll','System.Web.dll','System.Web.Extensions.dll','WPF/UIAutomationTypes.dll') |
    ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$libraries = (Get-ChildItem -LiteralPath $package -Filter '*.dll' -File |
    Where-Object Name -ne 'WebView2Loader.dll').FullName
$references += $libraries | ForEach-Object { '/reference:' + $_ }
Copy-Item -LiteralPath $libraries -Destination $output
$sources = (Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot '../../src') -Filter '*.cs' -File).FullName
$probe = Join-Path $output 'ShortChannelRotationProbe.exe'
Get-FileHash -LiteralPath $candidatePath | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'candidate.json')
$arguments = @('/nologo','/codepage:65001','/target:exe','/platform:x64','/warnaserror+',
    '/main:TwinPlay.ShortChannelRotationProbe',"/out:$probe")
& (Join-Path $framework 'csc.exe') @arguments @references @sources (Join-Path $PSScriptRoot 'ShortChannelRotationProbe.cs')
if ($LASTEXITCODE) { throw 'Short channel rotation probe compilation failed.' }
$previousLog = $env:TWINPLAY_LOG_DIR
try {
    $env:TWINPLAY_LOG_DIR = Join-Path $output 'logs'
    & $probe 2>&1 | Tee-Object -FilePath (Join-Path $output 'result.txt')
    if ($LASTEXITCODE) { throw "Short channel rotation probe exited $LASTEXITCODE." }
} finally {
    $env:TWINPLAY_LOG_DIR = $previousLog
}

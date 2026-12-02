param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$PackageDirectory,
    [string]$Python = 'python',
    [string]$OpenSsl = 'openssl'
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$output = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
if (!$PackageDirectory) {
    $PackageDirectory = Join-Path $output app
    & (Join-Path $root Build.ps1) -OutputDirectory $PackageDirectory | Out-Null
}
$package = (Resolve-Path -LiteralPath $PackageDirectory).Path
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
$compiler = Join-Path $framework csc.exe
$harness = Join-Path $output TransportProbe.exe
$sources = (Get-ChildItem -LiteralPath (Join-Path $root src) -Filter '*.cs' -File).FullName
$references = @('WPF/PresentationFramework.dll', 'WPF/PresentationCore.dll', 'WPF/WindowsBase.dll',
    'System.Xaml.dll', 'System.Drawing.dll', 'System.Web.dll', 'System.Web.Extensions.dll', 'WPF/UIAutomationTypes.dll') |
    ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$references += (Get-ChildItem -LiteralPath $package -Filter '*.dll' -File |
    Where-Object Name -ne 'WebView2Loader.dll').FullName | ForEach-Object { '/reference:' + $_ }
& $compiler /nologo /utf8output /codepage:65001 /target:exe /platform:x64 /warnaserror+ '/main:TwinPlay.TransportProbe' `
    "/out:$harness" @references @sources (Join-Path $PSScriptRoot TransportProbe.cs)
if ($LASTEXITCODE) { throw 'Transport probe failed to compile' }

& $Python -B (Join-Path $PSScriptRoot transport_probe.py) $harness $OpenSsl |
    Tee-Object -FilePath (Join-Path $output transport-probe.txt)
if ($LASTEXITCODE) { throw 'Transport checks failed' }

param(
    [Parameter(Mandatory)][string]$BuildDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$build = (Resolve-Path -LiteralPath $BuildDirectory).Path
$out = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$src = (Resolve-Path (Join-Path $PSScriptRoot '../../src')).Path
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
$references = 'WPF/WindowsBase.dll','WPF/PresentationCore.dll','WPF/PresentationFramework.dll',
    'System.Xaml.dll','System.Web.Extensions.dll' | ForEach-Object { '/reference:' + (Join-Path $framework $_) }
foreach ($name in 'Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.Wpf.dll','WebView2Loader.dll') {
    Copy-Item -LiteralPath (Join-Path $build $name) -Destination $out
    if ($name -ne 'WebView2Loader.dll') { $references += '/reference:' + (Join-Path $out $name) }
}
$probe = Join-Path $out 'WorkSocialFixture.exe'
$compiler = Join-Path $framework 'csc.exe'
& $compiler /nologo /codepage:65001 /target:winexe /platform:x64 /warnaserror+ "/out:$probe" @references (Join-Path $PSScriptRoot 'WorkSocialFixture.cs')
if ($LASTEXITCODE) { throw 'Work social fixture did not compile.' }
if (!('TwinPlayPreview28Desktop' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot '../preview28/IsolatedDesktop.cs')
}
$arguments = '"{0}" "{1}" "{2}" "{3}"' -f $probe,$out,$PSScriptRoot,$src
$exit = [TwinPlayPreview28Desktop]::Run($probe,$arguments,50000,$false)
Get-Content -LiteralPath (Join-Path $out 'fixture.ndjson') -Encoding UTF8
if ($exit) { throw "Work social fixture failed ($exit)." }

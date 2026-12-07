param(
    [Parameter(Mandatory)][string]$BuildDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$ScriptPath = (Join-Path $PSScriptRoot 'Inspect-DouyinPage.js'),
    [string]$ProfileDirectory,
    [ValidateRange(1, 8)][int]$Samples = 2,
    [ValidateSet('-','wheel','click')][string]$PageInput = '-',
    [string[]]$Url = @('https://www.douyin.com/', 'https://www.douyin.com/follow',
        'https://www.douyin.com/nearby', 'https://jingxuan.douyin.com/',
        'https://www.douyin.com/video/7516480886684568891')
)
$ErrorActionPreference = 'Stop'
$build = (Resolve-Path -LiteralPath $BuildDirectory).Path
$out = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
$references = @('WPF/WindowsBase.dll','WPF/PresentationCore.dll','WPF/PresentationFramework.dll','System.Xaml.dll','System.Web.Extensions.dll') |
    ForEach-Object { '/reference:' + (Join-Path $framework $_) }
foreach ($name in @('Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.Wpf.dll', 'WebView2Loader.dll')) {
    Copy-Item -LiteralPath (Join-Path $build $name) -Destination $out
    if ($name -ne 'WebView2Loader.dll') { $references += '/reference:' + (Join-Path $out $name) }
}
$probe = Join-Path $out 'InspectDouyinPage.exe'
& (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /target:winexe /platform:x64 /warnaserror+ "/out:$probe" @references (Join-Path $PSScriptRoot 'InspectDouyinPage.cs')
if ($LASTEXITCODE) { throw 'Douyin page probe compilation failed.' }
Add-Type -Path (Join-Path $PSScriptRoot '../preview28/IsolatedDesktop.cs')
$script = (Resolve-Path -LiteralPath $ScriptPath).Path
$profile = if ($ProfileDirectory) { (Resolve-Path -LiteralPath $ProfileDirectory).Path } else { '-' }
$arguments = ('"{0}" "{1}" "{2}" "{3}" {4} {5} {6}' -f $probe,$out,$script,$profile,$Samples,$PageInput,(($Url | ForEach-Object { '"{0}"' -f $_ }) -join ' '))
$status = [TwinPlayPreview28Desktop]::Run($probe, $arguments, ((15000 + 2400 * $Samples) * $Url.Count + 20000), $false)
Get-Content -LiteralPath (Join-Path $out 'pages.ndjson') -Encoding UTF8
if ($status) { throw "Douyin page probe exited $status." }

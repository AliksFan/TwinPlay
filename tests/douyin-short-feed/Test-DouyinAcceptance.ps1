param(
    [Parameter(Mandatory)][string]$BuildDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('source','viewer','recovery','login-refresh','gates','login')][string]$Role = 'source',
    [ValidateSet('Featured','Recommend','Following')][string]$Channel = 'Featured',
    [string]$Works,
    [string]$ProfileDirectory,
    [switch]$PrepareOnly
)
$ErrorActionPreference = 'Stop'
$build = (Resolve-Path -LiteralPath $BuildDirectory).Path
$out = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
$references = @('WPF/WindowsBase.dll','WPF/PresentationCore.dll','WPF/PresentationFramework.dll','System.Xaml.dll',
    'System.Web.Extensions.dll') | ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$probe = Join-Path $out 'DouyinAcceptance.exe'
& (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /target:winexe /platform:x64 /warnaserror+ "/out:$probe" @references (Join-Path $PSScriptRoot 'DouyinAcceptance.cs')
if ($LASTEXITCODE) { throw 'Douyin acceptance probe compilation failed.' }
$product = Join-Path $build 'TwinPlay.exe'
$digest = Get-FileHash -Algorithm SHA256 -LiteralPath $product
$digest.Hash | Set-Content -LiteralPath (Join-Path $out 'product.sha256') -Encoding Ascii
$inputPath = if ($Role -in 'viewer','recovery') { (Resolve-Path -LiteralPath $Works).Path } else { '-' }
$profile = if ($ProfileDirectory) { (Resolve-Path -LiteralPath $ProfileDirectory).Path } else { '-' }
$arguments = '"{0}" "{1}" {2} "{3}" {4} "{5}"' -f $product,$out,$Role,$inputPath,$Channel,$profile
if ($Role -eq 'login') {
    [IO.File]::WriteAllLines((Join-Path $out 'login-launch.txt'), @($product, $out, $Role, $inputPath, $Channel, $profile))
    if (-not $PrepareOnly) { Start-Process -FilePath $probe -WorkingDirectory $build }
    return
}
Add-Type -Path (Join-Path $PSScriptRoot '../preview28/IsolatedDesktop.cs')
$status = [TwinPlayPreview28Desktop]::Run($probe, ('"{0}" {1}' -f $probe,$arguments), 280000, $false)
Get-Content -LiteralPath (Join-Path $out 'result.ndjson') -Encoding UTF8
if ($status) { throw "Douyin acceptance exited $status." }

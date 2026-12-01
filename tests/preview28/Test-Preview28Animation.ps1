param(
    [Parameter(Mandatory)][string]$PackageManifest,
    [Parameter(Mandatory)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$manifest = Get-Content -Raw -LiteralPath $PackageManifest | ConvertFrom-Json
$exe = (Get-Item -LiteralPath $manifest.executable.path).FullName
$hash = (Get-FileHash -LiteralPath $exe).Hash
if ($hash -ne $manifest.executable.sha256 -or $manifest.version -ne '0.1.0-preview.28') {
    throw 'Candidate executable does not match the .28 manifest.'
}
$output = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
$references = @('WPF/WindowsBase.dll','WPF/PresentationCore.dll','WPF/PresentationFramework.dll','System.Xaml.dll') |
    ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$probe = Join-Path $output 'ControlTransitionProbe.exe'
& (Join-Path $framework 'csc.exe') /nologo /target:exe /platform:x64 /warnaserror+ "/out:$probe" @references (Join-Path $PSScriptRoot 'ControlTransitionProbe.cs')
if ($LASTEXITCODE) { throw 'Animation runtime probe failed to compile.' }
$observation = & $probe $exe
if ($LASTEXITCODE -or $observation -notmatch '^Duration=50 ms;') { throw "Candidate animation probe failed: $observation" }
[ordered]@{ executable=$exe; sha256=$hash; passed=$true; observation=$observation } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'result.json') -Encoding UTF8
$observation

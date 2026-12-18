param(
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$PublicShortLink
)

$ErrorActionPreference = 'Stop'
$exe = (Get-Item -LiteralPath $Candidate).FullName
$out = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$probe = Join-Path $out 'BilibiliShareLinkProbe.exe'
$csc = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319/csc.exe'
(Get-FileHash -LiteralPath $exe).Hash | Set-Content (Join-Path $out 'candidate-sha256.txt')
& $csc /nologo /warnaserror+ /codepage:65001 /platform:x64 "/out:$probe" (Join-Path $PSScriptRoot 'BilibiliShareLinkProbe.cs')
if ($LASTEXITCODE) { throw 'Share link probe compilation failed.' }
$arguments = @($exe)
if ($PublicShortLink) { $arguments += $PublicShortLink }
& $probe @arguments 2>&1 | Tee-Object -FilePath (Join-Path $out 'share.txt')
if ($LASTEXITCODE) { throw "Share link probe failed ($LASTEXITCODE)." }

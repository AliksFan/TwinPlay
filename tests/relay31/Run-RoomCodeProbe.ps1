param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$Python = 'python',
    [string]$OpenSsl = 'openssl',
    [string]$LegacyServer
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$output = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319/csc.exe'
$harness = Join-Path $output RoomCodeProbe.exe
$source = Join-Path $root 'src/RelayTransport.cs'
$probe = Join-Path $PSScriptRoot RoomCodeProbe.cs
& $compiler /nologo /utf8output /codepage:65001 /target:exe /platform:x64 /warnaserror+ "/out:$harness" $source $probe
if ($LASTEXITCODE) { throw 'Room code probe failed to compile' }

$arguments = @($harness, $OpenSsl)
if ($LegacyServer) { $arguments += (Resolve-Path -LiteralPath $LegacyServer).Path }
& $Python -B (Join-Path $PSScriptRoot room_code_probe.py) @arguments |
    Tee-Object -FilePath (Join-Path $output room-code-probe.txt)
if ($LASTEXITCODE) { throw 'Room code checks failed' }

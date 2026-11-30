param(
    [Parameter(Mandatory)][string]$TwinPlayExe,
    [string]$LocalVideo
)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $TwinPlayExe).Path
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$scratch = (New-Item -ItemType Directory -Path (Join-Path $root ('evidence/playlist-probe-' + [guid]::NewGuid().ToString('n')))).FullName
$harness = Join-Path $scratch 'PlaylistProtocol.exe'
$fixture = Join-Path $scratch 'ProtocolFixture.mp4'
try {
    if ($LocalVideo) {
        $clip = (Resolve-Path -LiteralPath $LocalVideo).Path
    } else {
        $clip = (New-Item -ItemType File -Path $fixture).FullName
    }
    $compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319/csc.exe'
    & $compiler /nologo /utf8output /codepage:65001 /target:exe /platform:x64 /warnaserror+ "/out:$harness" (Join-Path $PSScriptRoot 'PlaylistProtocol.cs')
    if ($LASTEXITCODE) { throw 'Protocol test failed to compile' }
    & $harness $exe $clip
    if ($LASTEXITCODE) { throw 'Protocol check failed' }
} finally {
    foreach ($file in $harness, $fixture) {
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
    }
    [IO.Directory]::Delete($scratch)
}

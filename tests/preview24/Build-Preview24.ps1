param(
    [string]$BaselineRoot = (Join-Path $PSScriptRoot '../..'),
    [string]$OutputRoot
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if (!$OutputRoot) { $OutputRoot = Join-Path $root 'dist' }
$version = '0.1.0-preview.24'
$release = Join-Path $OutputRoot "TwinPlay-$version"
$zipPath = "$release.zip"
$manifestPath = Join-Path $OutputRoot "TwinPlay-$version.json"
$dependencies = Join-Path $OutputRoot "TwinPlay-$version.dependencies.json"
foreach ($path in $release, $zipPath, $manifestPath, $dependencies) {
    if (Test-Path -LiteralPath $path) { throw "Use a fresh output location. Already exists: $path" }
}

function Artifact([string]$Path) {
    $f = Get-Item -LiteralPath $Path
    [ordered]@{path=$f.FullName; bytes=$f.Length; sha256=(Get-FileHash -LiteralPath $f.FullName).Hash}
}

$prior = Join-Path $BaselineRoot 'dist/TwinPlay-0.1.0-preview.23'
$baseline = Artifact (Join-Path $prior 'TwinPlay.exe')
if ($baseline.sha256 -ne '03E7DE0A2B1FB941D32527DE91D78BD6FBC3D4C4AB552C0EA070A2AB020D79E1') {
    throw 'Unexpected preview.23 baseline executable'
}
$vlcReference = Get-Content -Raw -LiteralPath (Join-Path $BaselineRoot 'evidence/round5-rewind-build/ready.json') |
    ConvertFrom-Json
$checksumReference = $vlcReference.vlc.checksumReference
if ((Artifact $checksumReference.path).sha256 -ne $checksumReference.sha256) { throw 'Unexpected VLC checksum reference' }
$prefix = 'dist/TwinPlay-0.1.0-preview.7/libvlc/win-x64/'
$vlcHashes = @{}
foreach ($line in Get-Content -LiteralPath $checksumReference.path) {
    if ($line -match '^([A-F0-9]{64})  (.+)$' -and $Matches[2].StartsWith($prefix)) {
        $vlcHashes.Add($Matches[2].Substring($prefix.Length), $Matches[1])
    }
}

& (Join-Path $root 'Build.ps1') -OutputDirectory $release -DependencyManifest $dependencies | Out-Host
Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination $release
$vlcParent = New-Item -ItemType Directory -Path (Join-Path $release 'libvlc')
Copy-Item -LiteralPath (Join-Path $prior 'libvlc/win-x64') -Destination $vlcParent.FullName -Recurse
$vlc = (Resolve-Path (Join-Path $vlcParent.FullName 'win-x64')).Path
$vlcFiles = @(Get-ChildItem -LiteralPath $vlc -Recurse -File)
if ($vlcFiles.Count -ne $vlcReference.vlc.verifiedFiles -or $vlcFiles.Count -ne $vlcHashes.Count) {
    throw 'Unexpected set of VLC runtime files'
}
foreach ($file in $vlcFiles) {
    $relative = $file.FullName.Substring($vlc.Length + 1).Replace('\','/')
    if ((Artifact $file.FullName).sha256 -ne $vlcHashes[$relative]) { throw "Unexpected VLC file: $relative" }
}

Add-Type -AssemblyName System.IO.Compression,System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($release, $zipPath, [IO.Compression.CompressionLevel]::Optimal, $false)
$archive = [IO.Compression.ZipFile]::OpenRead($zipPath)
try {
    $files = @($archive.Entries | Where-Object Name)
    if ($files.Count -ne @(Get-ChildItem -LiteralPath $release -Recurse -File).Count) { throw 'ZIP file count differs' }
    foreach ($file in $files) {
        $artifact = Artifact (Join-Path $release $file.FullName)
        $stream = $file.Open()
        try { $hash = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
        if ($hash -ne $artifact.sha256 -or $file.Length -ne $artifact.bytes) { throw "ZIP entry differs: $($file.FullName)" }
    }
} finally { $archive.Dispose() }

$exe = Artifact (Join-Path $release 'TwinPlay.exe')
if ([Diagnostics.FileVersionInfo]::GetVersionInfo($exe.path).ProductVersion -ne $version) { throw 'Unexpected EXE version' }
[ordered]@{
    version=$version; protocol=8; builtUtc=[DateTimeOffset]::UtcNow.ToString('o')
    gitHead=(git -C $root rev-parse HEAD); dirtySource=[bool](git -C $root status --porcelain)
    executable=$exe; distribution=(Artifact $zipPath); dependencies=(Artifact $dependencies)
    baselineExecutable=$baseline; vlc=$vlcReference.vlc.version; vlcVerifiedFiles=$vlcFiles.Count
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $manifestPath -Encoding utf8
Get-Item -LiteralPath $manifestPath

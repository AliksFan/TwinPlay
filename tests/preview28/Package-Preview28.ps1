param(
    [Parameter(Mandatory)][string]$PriorRelease,
    [Parameter(Mandatory)][string]$VlcChecksums,
    [ValidateSet(28,29)][int]$Preview = 28,
    [string]$OutputRoot
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
if (-not $OutputRoot) { $OutputRoot = Join-Path $root 'dist' }
$version = "0.1.0-preview.$Preview"
$priorVersion = $Preview - 1
$release = Join-Path $OutputRoot "TwinPlay-$version"
$zipPath = "$release.zip"
$manifestPath = "$release.json"
$dependencies = "$release.dependencies.json"
$sums = "$release.SHA256SUMS.txt"
foreach ($path in $release, $zipPath, $manifestPath, $dependencies, $sums) {
    if (Test-Path -LiteralPath $path) { throw "Use a fresh output location. Already exists: $path" }
}

function Get-Artifact([string]$Path) {
    $file = Get-Item -LiteralPath $Path
    [ordered]@{ path = $file.FullName; bytes = $file.Length; sha256 = (Get-FileHash -LiteralPath $file.FullName).Hash }
}

$baseline = Get-Artifact (Join-Path $PriorRelease 'TwinPlay.exe')
$expectedBaselineHash = if ($Preview -eq 29) { '115D54957A8219BA29880DCB1CE62EFA3A4A309882E4AEBDDD1B3EE635A17770' }
    else { '9DB85292A207BEF89C3DD09A37825E3697482A44ACCC20CE08E56D807193D471' }
if ($baseline.sha256 -ne $expectedBaselineHash) {
    throw "Unexpected preview.$priorVersion baseline executable"
}
$checksumReference = Get-Artifact $VlcChecksums
if ($checksumReference.sha256 -ne 'DABC72447F1D9EB5432860BC5E5F7BCDBD915FDCFE7D622993C47D80237F6064') {
    throw 'Unexpected VLC checksum reference'
}
$prefix = 'dist/TwinPlay-0.1.0-preview.7/libvlc/win-x64/'
$vlcHashes = @{}
foreach ($line in Get-Content -LiteralPath $checksumReference.path) {
    if ($line -match '^([A-F0-9]{64})  (.+)$' -and $Matches[2].StartsWith($prefix)) {
        $vlcHashes.Add($Matches[2].Substring($prefix.Length), $Matches[1])
    }
}
if ($vlcHashes.Count -ne 365) { throw 'Unexpected number of VLC reference checksums' }

$gitHead = git -C $root rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Could not identify the source commit' }
$dirtySource = [bool](git -C $root status --porcelain --untracked-files=no)
if ($LASTEXITCODE -ne 0) { throw 'Could not read the source status' }

& (Join-Path $root 'Build.ps1') -OutputDirectory $release -DependencyManifest $dependencies | Out-Host
$exe = Get-Artifact (Join-Path $release 'TwinPlay.exe')
if ([Diagnostics.FileVersionInfo]::GetVersionInfo($exe.path).ProductVersion -ne $version) {
    throw "Unexpected EXE version. Expected $version."
}
$wire = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($exe.path)).GetType('TwinPlay.Wire', $true)
$protocol = $wire.GetField('Version', [Reflection.BindingFlags]'NonPublic,Static').GetRawConstantValue()
if ($protocol -ne 10) { throw "Unexpected room protocol: $protocol" }
Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination $release
$vlcParent = New-Item -ItemType Directory -Path (Join-Path $release 'libvlc')
Copy-Item -LiteralPath (Join-Path $PriorRelease 'libvlc/win-x64') -Destination $vlcParent.FullName -Recurse
$vlc = (Resolve-Path -LiteralPath (Join-Path $vlcParent.FullName 'win-x64')).Path
$vlcFiles = @(Get-ChildItem -LiteralPath $vlc -Recurse -File)
if ($vlcFiles.Count -ne $vlcHashes.Count) { throw 'Unexpected set of VLC runtime files' }
foreach ($file in $vlcFiles) {
    $relative = $file.FullName.Substring($vlc.Length + 1).Replace('\', '/')
    if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne $vlcHashes[$relative]) {
        throw "Unexpected VLC file: $relative"
    }
}

Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($release, $zipPath, [IO.Compression.CompressionLevel]::Optimal, $false)
$archive = [IO.Compression.ZipFile]::OpenRead($zipPath)
try {
    $files = @($archive.Entries | Where-Object Name)
    if ($files.Count -ne @(Get-ChildItem -LiteralPath $release -Recurse -File).Count) { throw 'ZIP file count differs' }
    $verifiedEntries = @{}
    foreach ($entry in $files) {
        $name = $entry.FullName.Replace('\', '/')
        if ($verifiedEntries.ContainsKey($name)) { throw "Duplicate ZIP entry: $name" }
        $artifact = Get-Artifact (Join-Path $release $name)
        $stream = $entry.Open()
        try { $hash = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
        if ($hash -ne $artifact.sha256 -or $entry.Length -ne $artifact.bytes) { throw "ZIP entry differs: $name" }
        $verifiedEntries.Add($name, $true)
    }
} finally { $archive.Dispose() }

[ordered]@{
    version = $version; protocol = $protocol; builtUtc = [DateTimeOffset]::UtcNow.ToString('o')
    gitHead = $gitHead; dirtySource = $dirtySource
    executable = $exe; distribution = (Get-Artifact $zipPath); dependencies = (Get-Artifact $dependencies)
    baselineExecutable = $baseline; vlc = '3.0.24 Windows x64'; vlcVerifiedFiles = $vlcFiles.Count
    vlcChecksumReference = $checksumReference; zipVerifiedFiles = $verifiedEntries.Count
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
@(
    "$($exe.sha256)  $(Split-Path -Leaf $release)/TwinPlay.exe"
    "$((Get-Artifact $zipPath).sha256)  $(Split-Path -Leaf $zipPath)"
    "$((Get-Artifact $manifestPath).sha256)  $(Split-Path -Leaf $manifestPath)"
    "$((Get-Artifact $dependencies).sha256)  $(Split-Path -Leaf $dependencies)"
) | Set-Content -LiteralPath $sums -Encoding ASCII
Get-Item -LiteralPath $manifestPath

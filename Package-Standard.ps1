param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$StagingDirectory,
    [Parameter(Mandatory)][string]$BaselineZip,
    [Parameter(Mandatory)][string]$DefaultRelayConfiguration,
    [string]$CacheDirectory = (Join-Path $env:LOCALAPPDATA 'TwinPlayBuild\LibVLCSharp')
)

$ErrorActionPreference = 'Stop'
$version = '0.4.0'
$assetName = "TwinPlay-$version"
foreach ($directory in $OutputDirectory, $StagingDirectory) {
    if (Test-Path -LiteralPath $directory) { throw 'Use new output and staging directories.' }
}
$commit = git -C $PSScriptRoot rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Could not identify the source commit.' }
$changes = git -C $PSScriptRoot status --porcelain --untracked-files=all
if ($LASTEXITCODE -ne 0 -or $changes) { throw 'Package from a clean source checkout.' }

$baseline = Get-Item -LiteralPath $BaselineZip
$baselineHash = (Get-FileHash -LiteralPath $baseline.FullName).Hash
if ($baselineHash -ne 'FEFB16B20167C9DE08DF409DF1E16863A836B5897E2E975B0FCDC78BE27F3C13') {
    throw 'The VLC source must be the verified TwinPlay 0.3.0 standard ZIP.'
}

Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$output = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$stage = (New-Item -ItemType Directory -Path $StagingDirectory).FullName
$dependencyFile = Join-Path $output "$assetName.dependencies.json"
$null = & (Join-Path $PSScriptRoot 'Build.ps1') -OutputDirectory $stage -CacheDirectory $CacheDirectory `
    -DefaultRelayConfiguration $DefaultRelayConfiguration -Offline -DependencyManifest $dependencyFile -PublicDependencyManifest
$exePath = Join-Path $stage 'TwinPlay.exe'
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($exePath))
$flags = [Reflection.BindingFlags]'Static,NonPublic,Public'
$protocol = $assembly.GetType('TwinPlay.Wire', $true).GetField('Version', $flags).GetRawConstantValue()
if ($protocol -ne 13 -or 'TwinPlay.DefaultRelay' -notin $assembly.GetManifestResourceNames()) {
    throw 'The candidate must carry protocol 13 and the built-in relay configuration.'
}
$versionInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($exePath)
if ($versionInfo.ProductVersion -ne $version -or $versionInfo.FileVersion -ne "$version.0" -or
    $assembly.GetName().Version -ne [version]"$version.0") {
    throw 'The package and executable versions do not match.'
}

$vlcNotices = @('licenses/VLC-AUTHORS.txt', 'licenses/VLC-README.txt')
$archive = [IO.Compression.ZipFile]::OpenRead($baseline.FullName)
try {
    foreach ($entry in $archive.Entries) {
        $relative = $entry.FullName
        if (!$entry.Name -or ($relative -notlike 'libvlc/win-x64/*' -and $relative -notin $vlcNotices)) { continue }
        $path = [IO.Path]::GetFullPath((Join-Path $stage $relative))
        if (!$path.StartsWith($stage + '\', [StringComparison]::OrdinalIgnoreCase) -or (Test-Path -LiteralPath $path)) {
            throw 'An unexpected VLC archive path was found.'
        }
        $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $path))
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $path)
    }
} finally { $archive.Dispose() }

Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'docs/0.4.0.md') -Destination (Join-Path $stage 'README.md')
$expected = @('TwinPlay.exe','README.md','Enable-RadminHost.ps1','LibVLCSharp.dll','LibVLCSharp.WPF.dll',
    'System.Buffers.dll','System.Memory.dll','System.Numerics.Vectors.dll','System.Runtime.CompilerServices.Unsafe.dll',
    'Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.Wpf.dll','WebView2Loader.dll',
    'licenses/LibVLCSharp-LGPL-2.1.txt','licenses/libvlcsharp-3.10.2-source.tar.gz','licenses/Microsoft-MIT.txt',
    'licenses/ThirdPartyNotices.txt','licenses/WebView2-LICENSE.txt','licenses/WebView2-NOTICE.txt',
    'libvlc/win-x64/libvlc.dll','libvlc/win-x64/libvlccore.dll','libvlc/win-x64/COPYING.txt') + $vlcNotices
$files = @(Get-ChildItem -LiteralPath $stage -File -Recurse -Force | ForEach-Object {
    $name = $_.FullName.Substring($stage.Length + 1).Replace('\', '/')
    if ($name -notin $expected -and $name -notlike 'libvlc/win-x64/plugins/*') {
        throw 'An unlisted file was found in the package staging directory.'
    }
    [pscustomobject]@{ name = $name; bytes = $_.Length; sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash }
} | Sort-Object name)
if (@($expected | Where-Object { $_ -notin $files.name }).Count -or !($files.name -like 'libvlc/win-x64/plugins/*')) {
    throw 'Required dependencies are missing from the package staging directory.'
}

$zipPath = Join-Path $output "$assetName.zip"
$pendingZip = "$zipPath.partial"
$archive = [IO.Compression.ZipFile]::Open($pendingZip, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in $files) {
        $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $stage $file.name),
            $file.name, [IO.Compression.CompressionLevel]::Optimal)
    }
} finally { $archive.Dispose() }
$archive = [IO.Compression.ZipFile]::OpenRead($pendingZip)
try {
    if ($archive.Entries.Count -ne $files.Count) { throw 'ZIP file count differs from staging.' }
    foreach ($file in $files) {
        $entry = $archive.GetEntry($file.name)
        if (!$entry -or $entry.Length -ne $file.bytes) { throw "ZIP entry differs: $($file.name)" }
        $stream = $entry.Open()
        try {
            if ((Get-FileHash -InputStream $stream).Hash -ne $file.sha256) { throw "ZIP hash differs: $($file.name)" }
        } finally { $stream.Dispose() }
    }
} finally { $archive.Dispose() }

$signatures = foreach ($name in 'TwinPlay.exe','WebView2Loader.dll','Microsoft.Web.WebView2.Core.dll',
    'Microsoft.Web.WebView2.Wpf.dll','libvlc/win-x64/libvlc.dll','libvlc/win-x64/libvlccore.dll') {
    $signature = Get-AuthenticodeSignature -LiteralPath (Join-Path $stage $name)
    [ordered]@{ name = $name; status = $signature.Status.ToString() }
}
$zip = Get-Item -LiteralPath $pendingZip
$manifest = Join-Path $output "$assetName.json"
[ordered]@{
    commit = $commit; architecture = 'x64'; roomProtocol = $protocol
    productVersion = $version; dotNetFramework = '4.8'
    vlcVersion = '3.0.24'; webView2SdkVersion = '1.0.4258.31'; fixedWebView2Included = $false
    vlcSource = [ordered]@{ name = 'TwinPlay-0.3.0.zip'; sha256 = $baselineHash }
    zip = [ordered]@{ name = (Split-Path -Leaf $zipPath); bytes = $zip.Length; sha256 = (Get-FileHash -LiteralPath $pendingZip).Hash }
    authenticode = @($signatures); files = $files
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $manifest -Encoding UTF8
$checksums = @($manifest, $dependencyFile) | ForEach-Object {
    '{0}  {1}' -f (Get-FileHash -LiteralPath $_).Hash, (Split-Path -Leaf $_)
}
@('{0}  {1}' -f (Get-FileHash -LiteralPath $pendingZip).Hash, (Split-Path -Leaf $zipPath)) + $checksums |
    Set-Content -LiteralPath (Join-Path $output "$assetName.SHA256SUMS.txt") -Encoding ASCII
Move-Item -LiteralPath $pendingZip -Destination $zipPath
Get-Item -LiteralPath $zipPath

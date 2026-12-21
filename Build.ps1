param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'dist\TwinPlay-0.4.0'),
    [string]$CacheDirectory = (Join-Path $env:LOCALAPPDATA 'TwinPlayBuild\LibVLCSharp'),
    [string]$DependencyManifest,
    [switch]$PublicDependencyManifest,
    [string]$DefaultRelayConfiguration,
    [switch]$Offline
)

$ErrorActionPreference = 'Stop'
$target = [IO.Path]::GetFullPath($OutputDirectory).TrimEnd('\','/')
foreach ($version in @("0.1.0") + @(1..31 | ForEach-Object { "0.1.0-preview.$_" })) {
    $baseline = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "dist\TwinPlay-$version"))
    if ($target -eq $baseline -or $target.StartsWith($baseline + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Use a separate output directory from TwinPlay $version."
    }
}
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) { throw 'The .NET Framework 4.8 compiler is required.' }

$defaultRelay = @()
if ($DefaultRelayConfiguration) {
    $values = @{}
    foreach ($line in Get-Content -LiteralPath $DefaultRelayConfiguration -Encoding UTF8) {
        $entry = $line.Trim()
        if (!$entry -or $entry.StartsWith('#')) { continue }
        $parts = $entry -split '=', 2
        $key = $parts[0].Trim().ToLowerInvariant()
        if ($parts.Count -ne 2 -or $key -notin 'host','port','cert-sha256' -or $values.ContainsKey($key)) {
            throw 'The built-in relay input must contain only recognized, unique client settings.'
        }
        $values[$key] = $parts[1].Trim()
    }
    if ([Uri]::CheckHostName([string]$values['host']) -eq [UriHostNameType]::Unknown) {
        throw 'The built-in relay host is missing or invalid.'
    }
    $defaultRelay += 'host=' + $values['host']
    if ($values.ContainsKey('port')) {
        $port = 0
        if (![int]::TryParse($values['port'], [Globalization.NumberStyles]::None,
            [Globalization.CultureInfo]::InvariantCulture, [ref]$port) -or $port -lt 1 -or $port -gt 65535) {
            throw 'The built-in relay port is invalid.'
        }
        $defaultRelay += "port=$port"
    }
    if ($values.ContainsKey('cert-sha256')) {
        if ($values['cert-sha256'] -cnotmatch '\A[0-9A-Fa-f]{64}\z') { throw 'The built-in relay certificate pin is invalid.' }
        $defaultRelay += 'cert-sha256=' + $values['cert-sha256'].ToUpperInvariant()
    }
}

$output = Join-Path (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName 'TwinPlay.exe'
$destination = Split-Path -Parent $output
$notices = (New-Item -ItemType Directory -Path (Join-Path $destination 'licenses') -Force).FullName
$cache = (New-Item -ItemType Directory -Path $CacheDirectory -Force).FullName
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem

function Get-VerifiedFile([string]$Name, [string]$Url, [string]$Sha256) {
    $file = Join-Path $cache $Name
    if ((Test-Path -LiteralPath $file) -and (Get-FileHash -LiteralPath $file).Hash -eq $Sha256) {
        return $file
    }
    if ($Offline) { throw "Verified cached dependency required: $Name" }
    $download = "$file.$PID.download"
    try {
        & curl.exe --fail --location --silent --show-error --max-filesize 12000000 --max-time 120 --output $download $Url
        if ($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath $download).Hash -ne $Sha256) {
            throw "Could not verify download: $Name"
        }
        Move-Item -LiteralPath $download -Destination $file -Force
        return $file
    } finally {
        if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download -Force }
    }
}

$managed = @(
    @{ Id='LibVLCSharp'; Version='3.10.2'; Framework='net471'; Sha256='A7473E6D7C3595C74D3FB42BB0791053224D07B797ADCEE8C16F00E6F99BB8F9' },
    @{ Id='LibVLCSharp.WPF'; Version='3.10.2'; Framework='net461'; Sha256='CE90B276CB78D5572B3E1053F9BF41BAC3D18FDF5851332F9E0C2C057932341F' },
    @{ Id='System.Memory'; Version='4.6.0'; Framework='net462'; Sha256='3A10042B350CE9E11A1FDF4370668CCF6A452C6FEAFCDE0A556AAA881614385A' },
    @{ Id='System.Buffers'; Version='4.6.0'; Framework='net462'; Sha256='736425805075E8895F066B3960BB1308543F41E2A84BAA61D5AF6675192AFC97' },
    @{ Id='System.Numerics.Vectors'; Version='4.6.0'; Framework='net462'; Sha256='7CA4B7B964361E647AF6F3610C7A8F2D834EB77AA98E25903976431EF444D475' },
    @{ Id='System.Runtime.CompilerServices.Unsafe'; Version='6.1.0'; Framework='net462'; Sha256='372AAAA51707BA6CD2C69B2044382E0F9486C1D50D1C16E8D0E39DCCB4C8CC25' }
)
$inputs = @($compiler)
foreach ($dependency in $managed) {
    $id = $dependency.Id.ToLowerInvariant()
    $version = $dependency.Version
    $filename = "$id.$version.nupkg"
    $archivePath = Get-VerifiedFile $filename "https://api.nuget.org/v3-flatcontainer/$id/$version/$filename" $dependency.Sha256
    $inputs += $archivePath
    $assemblyName = $dependency.Id + '.dll'
    $archive = [IO.Compression.ZipFile]::OpenRead($archivePath)
    try {
        $entry = $archive.GetEntry("lib/$($dependency.Framework)/$assemblyName")
        if (-not $entry) { throw "Assembly not found in $filename" }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $destination $assemblyName), $true)
    } finally { $archive.Dispose() }
}

$webVersion = '1.0.4258.31'
$webPackage = "microsoft.web.webview2.$webVersion.nupkg"
$webHash = '56F7F4B8BF9AEE4B8EFEFBBDD4F67D5F74EBD1B100ED0806DA71BF76AF481AA9'
$localNuget = Join-Path $env:USERPROFILE ".nuget\packages\microsoft.web.webview2\$webVersion\$webPackage"
if ((Test-Path -LiteralPath $localNuget) -and (Get-FileHash -LiteralPath $localNuget).Hash -eq $webHash) {
    $webArchive = $localNuget
} else {
    $webArchive = Get-VerifiedFile $webPackage "https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/$webVersion/$webPackage" $webHash
}
$webEntries = [ordered]@{
    'lib/net462/Microsoft.Web.WebView2.Core.dll' = (Join-Path $destination 'Microsoft.Web.WebView2.Core.dll')
    'lib/net462/Microsoft.Web.WebView2.Wpf.dll' = (Join-Path $destination 'Microsoft.Web.WebView2.Wpf.dll')
    'runtimes/win-x64/native/WebView2Loader.dll' = (Join-Path $destination 'WebView2Loader.dll')
    'LICENSE.txt' = (Join-Path $notices 'WebView2-LICENSE.txt')
    'NOTICE.txt' = (Join-Path $notices 'WebView2-NOTICE.txt')
}
$archive = [IO.Compression.ZipFile]::OpenRead($webArchive)
try {
    foreach ($entry in $webEntries.GetEnumerator()) {
        [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry($entry.Key), $entry.Value, $true)
    }
} finally { $archive.Dispose() }

$vlcSharpCommit = '3082c09ca955131c705fc4767fde03e9c4a14999'
$license = Get-VerifiedFile 'LibVLCSharp-LGPL-2.1.txt' "https://raw.githubusercontent.com/videolan/libvlcsharp/$vlcSharpCommit/LICENSE" '20C17D8B8C48A600800DFD14F95D5CB9FF47066A9641DDEAB48DC54AEC96E331'
$vlcSharpSource = Get-VerifiedFile 'libvlcsharp-3.10.2-source.tar.gz' "https://codeload.github.com/videolan/libvlcsharp/tar.gz/$vlcSharpCommit" 'B9E12CBCA8038FC78B468F53DA80C0FB24F01963CB3C7205A23ABBC7F832B79F'
$microsoftLicense = Get-VerifiedFile 'Microsoft-MIT.txt' 'https://raw.githubusercontent.com/dotnet/maintenance-packages/d0c2a5a83211e271826172a6b0510c25a52dbd53/LICENSE' 'CFC21F5E8BD655AE997EEC916138B707B1D290B83272C02A95C9F821B8C87310'
Copy-Item -LiteralPath $license,$vlcSharpSource,$microsoftLicense,(Join-Path $PSScriptRoot 'ThirdPartyNotices.txt') -Destination $notices
$inputs += $webArchive, $license, $vlcSharpSource, $microsoftLicense

$src = Join-Path $PSScriptRoot 'src'
$sources = Get-ChildItem -LiteralPath $src -Filter '*.cs' -File | Sort-Object Name
$references = @('WPF\PresentationFramework.dll', 'WPF\PresentationCore.dll', 'WPF\WindowsBase.dll',
    'System.Xaml.dll', 'System.Drawing.dll', 'System.Web.dll', 'System.Web.Extensions.dll', 'WPF\UIAutomationTypes.dll') | ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$inputs += $references | ForEach-Object { $_.Substring('/reference:'.Length) }
$references += $managed | ForEach-Object { '/reference:' + (Join-Path $destination ($_.Id + '.dll')) }
$references += @('Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.Wpf.dll') |
    ForEach-Object { '/reference:' + (Join-Path $destination $_) }
$arguments = @('/nologo', '/utf8output', '/codepage:65001', '/optimize+', '/target:winexe', '/platform:x64',
    '/warnaserror+', "/out:$output", "/win32manifest:$src\app.manifest",
    "/resource:$src\MainWindow.xaml,TwinPlay.MainWindow.xaml",
    "/resource:$src\CinemaControls.xaml,TwinPlay.CinemaControls.xaml",
    "/resource:$src\BilibiliDialog.xaml,TwinPlay.BilibiliDialog.xaml",
    "/resource:$src\BilibiliLoginWindow.xaml,TwinPlay.BilibiliLoginWindow.xaml",
    "/resource:$src\FrameAlignment.xaml,TwinPlay.FrameAlignment.xaml",
    "/resource:$src\DouyinPage.js,TwinPlay.DouyinPage.js",
    "/resource:$src\BilibiliPlayer.js,TwinPlay.BilibiliPlayer.js",
    "/resource:$src\BilibiliShortFeed.js,TwinPlay.BilibiliShortFeed.js",
    "/resource:$src\BilibiliInteractions.js,TwinPlay.BilibiliInteractions.js",
    "/resource:$src\WorkSocial.js,TwinPlay.WorkSocial.js",
    "/resource:$src\WebViewerInput.js,TwinPlay.WebViewerInput.js",
    "/resource:$src\WanRoom.js,TwinPlay.WanRoom.js") + $references + $sources.FullName
$resource = $null
try {
    if ($defaultRelay.Count) {
        $resource = Join-Path $destination ('.relay-' + [Guid]::NewGuid().ToString('N') + '.tmp')
        [IO.File]::WriteAllLines($resource, [string[]]$defaultRelay, [Text.UTF8Encoding]::new($false))
        $arguments += "/resource:$resource,TwinPlay.DefaultRelay,private"
    }
    & $compiler @arguments
    if ($LASTEXITCODE -ne 0) { throw "Compilation failed ($LASTEXITCODE)." }
} finally {
    if ($resource -and (Test-Path -LiteralPath $resource)) { Remove-Item -LiteralPath $resource -Force }
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Enable-RadminHost.ps1') -Destination (Split-Path -Parent $output)
if ($DependencyManifest) {
    @($inputs | ForEach-Object {
        $file = Get-Item -LiteralPath $_
        $record = if ($PublicDependencyManifest) { [ordered]@{ name = $file.Name } } else { [ordered]@{ path = $file.FullName } }
        $record.bytes = $file.Length
        $record.sha256 = (Get-FileHash -LiteralPath $file.FullName).Hash
        $record
    }) | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $DependencyManifest -Encoding UTF8
}
Get-Item -LiteralPath $output

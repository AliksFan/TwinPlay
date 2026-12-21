param(
    [Parameter(Mandatory)][string]$BuildDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$PortableZip,
    [switch]$VerifyOfficialBootstrapper
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$out = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
$build = (Resolve-Path -LiteralPath $BuildDirectory).Path
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
$dll = @('Microsoft.Web.WebView2.Core.dll', 'WebView2Loader.dll')
foreach ($name in $dll) {
    Copy-Item -LiteralPath (Join-Path $build $name) -Destination $out
}

if ($PortableZip) {
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $PortableZip).Path)
    try {
        $count = 0
        $prefix = (Join-Path $out 'WebView2Runtime') + [IO.Path]::DirectorySeparatorChar
        foreach ($entry in $archive.Entries) {
            if (!$entry.Name -or !$entry.FullName.StartsWith('WebView2Runtime/', [StringComparison]::Ordinal)) {
                continue
            }
            $target = [IO.Path]::GetFullPath((Join-Path $out $entry.FullName))
            if (!$target.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
                throw 'Unexpected path in Portable ZIP.'
            }
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target, $false)
            $count++
        }
        if (!$count) { throw 'No fixed runtime entries found in the Portable ZIP.' }
    } finally { $archive.Dispose() }
}

$references = @(
    (Join-Path $framework 'WPF/PresentationFramework.dll'),
    (Join-Path $framework 'WPF/PresentationCore.dll'),
    (Join-Path $framework 'WPF/WindowsBase.dll'),
    (Join-Path $out $dll[0])
) | ForEach-Object { "/reference:$_" }
$units = @('WebViewRuntime', 'WebViewRuntimeService', 'WebViewRuntimeProbe', 'WebViewRuntimeInstaller',
    'AuthenticodePublisher', 'PlatformWebProfiles') | ForEach-Object { Join-Path (Join-Path $root src) "$_.cs" }
$exe = Join-Path $out 'WebViewRuntimeAcceptance.exe'
& (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /utf8output /warnaserror+ /platform:x64 "/out:$exe" @references @units (Join-Path $PSScriptRoot 'WebViewRuntimeAcceptance.cs')
if ($LASTEXITCODE -ne 0) { throw 'Test harness compilation failed.' }

$run = (New-Item -ItemType Directory -Path (Join-Path $out ('run-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff')))).FullName
$argsForProbe = @($run)
if ($VerifyOfficialBootstrapper) { $argsForProbe += 'bootstrapper' }
$oldFolderOverride = [Environment]::GetEnvironmentVariable('WEBVIEW2_BROWSER_EXECUTABLE_FOLDER')
$oldDataOverride = [Environment]::GetEnvironmentVariable('WEBVIEW2_USER_DATA_FOLDER')
try {
    Remove-Item -LiteralPath Env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER,Env:WEBVIEW2_USER_DATA_FOLDER -ErrorAction SilentlyContinue
    & $exe @argsForProbe 2>&1 | Tee-Object -FilePath (Join-Path $run 'result.txt')
    if ($LASTEXITCODE -ne 0) { throw "WebView2 acceptance failed. See $run." }
} finally {
    if ($null -ne $oldFolderOverride) {
        [Environment]::SetEnvironmentVariable('WEBVIEW2_BROWSER_EXECUTABLE_FOLDER', $oldFolderOverride)
    }
    if ($null -ne $oldDataOverride) {
        [Environment]::SetEnvironmentVariable('WEBVIEW2_USER_DATA_FOLDER', $oldDataOverride)
    }
}

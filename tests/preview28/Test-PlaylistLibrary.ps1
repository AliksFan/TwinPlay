param(
    [Parameter(Mandatory)][string]$BuildDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$build = (Resolve-Path -LiteralPath $BuildDirectory).Path
$out = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
$references = @('WPF/PresentationFramework.dll', 'WPF/PresentationCore.dll', 'WPF/WindowsBase.dll',
    'System.Xaml.dll', 'System.Drawing.dll', 'System.Web.dll', 'System.Web.Extensions.dll', 'WPF/UIAutomationTypes.dll') |
    ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$references += @('LibVLCSharp', 'LibVLCSharp.WPF', 'System.Memory', 'System.Buffers', 'System.Numerics.Vectors',
    'System.Runtime.CompilerServices.Unsafe', 'Microsoft.Web.WebView2.Core', 'Microsoft.Web.WebView2.Wpf') |
    ForEach-Object { '/reference:' + (Join-Path $build "$_.dll") }
$sources = (Get-ChildItem -LiteralPath (Join-Path $root src) -Filter '*.cs' -File).FullName
$harness = Join-Path $out 'PlaylistLibrary.exe'
$xaml = Join-Path $root 'src/MainWindow.xaml'
& (Join-Path $framework csc.exe) /nologo /utf8output /codepage:65001 /target:exe /platform:x64 /warnaserror+ `
    /main:TwinPlay.PlaylistLibraryTest "/out:$harness" "/resource:$xaml,TwinPlay.MainWindow.xaml" `
    @references @sources (Join-Path $PSScriptRoot 'PlaylistLibraryTest.cs')
if ($LASTEXITCODE) { throw 'Playlist test compilation failed.' }
& $harness $out | Tee-Object -FilePath (Join-Path $out results.txt)
if ($LASTEXITCODE) { throw 'Playlist library test failed.' }

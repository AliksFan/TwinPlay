param(
    [ValidateSet('scout','feed','play','login')]
    [string]$Mode = 'feed',
    [string]$Source,
    [string]$OutputDirectory,
    [string]$ProfileDirectory
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $root ('dist\bili-feed-probe-' + [Guid]::NewGuid().ToString('N').Substring(0,8))
}
$output = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
$result = Join-Path $output "$Mode.json"
if (Test-Path -LiteralPath $result) { throw "Use a fresh result directory for $Mode." }
if (!$ProfileDirectory) {
    $ProfileDirectory = Join-Path $output ('profile-' + [Guid]::NewGuid().ToString('N'))
}
$privateRoot = [IO.Path]::GetFullPath((Join-Path $root 'dist')) + '\'
$ProfileDirectory = [IO.Path]::GetFullPath($ProfileDirectory)
if (!$ProfileDirectory.StartsWith($privateRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Use an isolated test profile directory under this worktree dist directory.'
}
if ($Mode -eq 'scout' -and !$Source) { $Source = 'https://www.bilibili.com/' }
if ($Mode -eq 'play' -and !$Source) { throw 'The play probe needs a canonical work URL.' }

$previousProfile = $env:TWINPLAY_WEBVIEW_DATA
$previousLogs = $env:TWINPLAY_LOG_DIR
$previousFlags = $env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS
$env:TWINPLAY_WEBVIEW_DATA = $ProfileDirectory
$env:TWINPLAY_LOG_DIR = (New-Item -ItemType Directory -Path (Join-Path $output "logs-$Mode") -Force).FullName
$env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = '--mute-audio'
try {
    & (Join-Path $root 'Build.ps1') -OutputDirectory $output | Out-Null
    $src = Join-Path $root 'src'
    $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
    $references = @('WPF\PresentationFramework.dll','WPF\PresentationCore.dll','WPF\WindowsBase.dll',
        'WPF\UIAutomationTypes.dll','System.Xaml.dll','System.Web.dll','System.Web.Extensions.dll','System.Drawing.dll') |
        ForEach-Object { '/reference:' + (Join-Path $framework $_) }
    $references += @(Get-ChildItem -LiteralPath $output -Filter '*.dll' |
        Where-Object Name -NE 'WebView2Loader.dll' | ForEach-Object { '/reference:' + $_.FullName })
    $resources = @('BilibiliLoginWindow.xaml','BilibiliPlayer.js','BilibiliShortFeed.js','BilibiliInteractions.js') |
        Where-Object { Test-Path -LiteralPath (Join-Path $src $_) } |
        ForEach-Object { '/resource:' + (Join-Path $src $_) + ',TwinPlay.' + $_ }
    $exe = Join-Path $output 'BilibiliShortFeedProbe.exe'
    $files = @(Get-ChildItem -LiteralPath $src -Filter '*.cs' | Sort-Object Name | ForEach-Object FullName)
    $arguments = @('/nologo','/utf8output','/codepage:65001','/optimize+','/warnaserror+','/target:winexe',
        '/platform:x64','/main:TwinPlay.BilibiliShortFeedProbe',"/out:$exe") + $references + $resources + $files +
        (Join-Path $PSScriptRoot 'BilibiliShortFeedProbe.cs')
    & (Join-Path $framework 'csc.exe') @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Probe compilation failed.' }
    $commandLine = ('"{0}" "{1}" "{2}" "{3}"' -f $exe, $Mode, $result, $Source)
    if ($Mode -eq 'login') {
        $proc = Start-Process -FilePath $exe -ArgumentList ('"{0}" "{1}" ""' -f $Mode, $result) -PassThru -Wait
        $exit = $proc.ExitCode
    } else {
        $desktop = Join-Path $root 'tests\preview28\IsolatedDesktop.cs'
        if (!('TwinPlayPreview28Desktop' -as [type])) { Add-Type -Path $desktop }
        $exit = [TwinPlayPreview28Desktop]::Run($exe, $commandLine, 155000, $false)
    }
    [pscustomobject]@{
        exit = $exit; result = $result; profile = $env:TWINPLAY_WEBVIEW_DATA
        candidateSha256 = (Get-FileHash (Join-Path $output 'TwinPlay.exe')).Hash
        probeSha256 = (Get-FileHash $exe).Hash
    }
    if ($exit -ne 0) { throw "Bilibili $Mode exited with $exit. See $result." }
} finally {
    $env:TWINPLAY_WEBVIEW_DATA = $previousProfile
    $env:TWINPLAY_LOG_DIR = $previousLogs
    $env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = $previousFlags
}

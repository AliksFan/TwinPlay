param(
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$VlcDirectory
)

$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $Candidate).Path
if (!$VlcDirectory) { $VlcDirectory = Join-Path (Split-Path -Parent $exe) 'libvlc/win-x64' }
$vlc = (Resolve-Path -LiteralPath $VlcDirectory).Path
$output = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$probe = Join-Path $output 'CheckAccountPresentation.exe'
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
$references = 'WPF/PresentationFramework.dll','WPF/PresentationCore.dll','WPF/WindowsBase.dll','System.Xaml.dll' |
    ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$source = Join-Path $PSScriptRoot 'CheckAccountPresentation.cs'
& (Join-Path $framework csc.exe) /nologo /platform:x64 /codepage:65001 /target:exe "/out:$probe" @references $source
if ($LASTEXITCODE) { throw 'Could not compile the simulated account presentation probe.' }
if (!('TwinPlayPreview28Desktop' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot '../preview28/IsolatedDesktop.cs')
}

$shell = Join-Path $env:WINDIR 'System32/WindowsPowerShell/v1.0/powershell.exe'
$report = Join-Path $output 'result.txt'
$quote = { param([string]$s) "'" + $s.Replace("'", "''") + "'" }
$script = '& {0} {1} {2} *> {3}; exit $LASTEXITCODE' -f (& $quote $probe), (& $quote $exe), (& $quote $output), (& $quote $report)
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($script))
$previous = $env:TWINPLAY_VLC_HOME
try {
    $env:TWINPLAY_VLC_HOME = $vlc
    $code = [TwinPlayPreview28Desktop]::Run($shell, ('"{0}" -NoProfile -STA -EncodedCommand {1}' -f $shell,$encoded), 35000, $false)
} finally {
    $env:TWINPLAY_VLC_HOME = $previous
}
if (Test-Path -LiteralPath $report) { Get-Content -LiteralPath $report }
if ($code) { throw "The simulated account presentation probe exited with code $code." }

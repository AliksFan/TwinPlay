param(
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [switch]$PublicMedia,
    [switch]$PreloadHandoff,
    [switch]$HandoffStateOnly
)
$ErrorActionPreference = 'Stop'
$candidatePath = (Get-Item -LiteralPath $Candidate).FullName
$out = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $out) { throw 'Choose a fresh evidence directory for the two-process restart test.' }
New-Item -ItemType Directory -Path $out | Out-Null
Get-FileHash -LiteralPath $candidatePath | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $out 'candidate.json')
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
$references = @('WPF/WindowsBase.dll','WPF/PresentationCore.dll','WPF/PresentationFramework.dll',
    'WPF/UIAutomationTypes.dll','System.Xaml.dll','System.Web.Extensions.dll') |
    ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$probe = Join-Path $out 'ShortcutWpfProbe.exe'
& (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /target:winexe /platform:x64 /warnaserror+ "/out:$probe" @references `
    (Join-Path $PSScriptRoot 'ShortcutWpfProbe.cs') (Join-Path $PSScriptRoot 'ShortPreloadWpfProbe.cs')
if ($LASTEXITCODE) { throw 'Shortcut probe compilation failed.' }
if (!('TwinPlayPreview28Desktop' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot '../preview28/IsolatedDesktop.cs') }
$stages = @('edit','restart')
if ($HandoffStateOnly) { $stages = @('handoff') }
elseif ($PreloadHandoff) { $stages = @('handoff','handoff-public') }
elseif ($PublicMedia) { $stages += 'public-media' }
foreach ($stage in $stages) {
    $timeout = if ($stage -eq 'handoff-public') { 200000 } elseif ($stage -eq 'public-media') { 160000 } else { 40000 }
    $status = [TwinPlayPreview28Desktop]::Run($probe, ('"{0}" "{1}" "{2}" {3}' -f $probe,$candidatePath,$out,$stage), $timeout, $false)
    Get-Content -LiteralPath (Join-Path $out "$stage.txt")
    if ($status) { throw "Shortcut $stage probe exited $status." }
}

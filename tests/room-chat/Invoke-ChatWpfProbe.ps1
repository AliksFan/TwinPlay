param(
    [Parameter(Mandatory)][string]$Candidate,
    [Parameter(Mandatory)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $Candidate).Path
$out = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
$references = @('WPF/WindowsBase.dll','WPF/PresentationCore.dll','WPF/PresentationFramework.dll',
    'WPF/UIAutomationTypes.dll','System.Xaml.dll') | ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$probe = Join-Path $out 'ChatWpfProbe.exe'
& (Join-Path $framework csc.exe) /nologo /target:winexe /platform:x64 /warnaserror+ /codepage:65001 `
    "/out:$probe" @references (Join-Path $PSScriptRoot 'ChatWpfProbe.cs') (Join-Path $PSScriptRoot 'ChatWpfPointer.cs')
if ($LASTEXITCODE) { throw 'Chat WPF probe compilation failed.' }
Add-Type -Path (Join-Path $PSScriptRoot '../preview28/IsolatedDesktop.cs')
(Get-FileHash -LiteralPath $exe).Hash | Set-Content -LiteralPath (Join-Path $out 'candidate-sha256.txt')
$status = [TwinPlayPreview28Desktop]::Run($probe, ('"{0}" "{1}" "{2}"' -f $probe,$exe,$out),30000,$false)
Get-Content -LiteralPath (Join-Path $out 'wpf.txt')
if ($status) { throw "Chat WPF probe exited $status." }

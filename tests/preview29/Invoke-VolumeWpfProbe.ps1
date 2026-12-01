param(
    [Parameter(Mandatory)][string]$PackageManifest,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$LocalVideo,
    [ValidateSet('VLC','Bilibili')][string]$Mode = 'VLC'
)
$ErrorActionPreference = 'Stop'
$manifest = Get-Content -Raw -LiteralPath $PackageManifest | ConvertFrom-Json
$candidate = (Resolve-Path -LiteralPath $manifest.executable.path).Path
if ($manifest.version -ne '0.1.0-preview.29' -or
    (Get-FileHash -LiteralPath $candidate).Hash -ne $manifest.executable.sha256) { throw 'Invalid candidate' }
$out = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$profile = (New-Item -ItemType Directory -Path (Join-Path $out 'playlist')).FullName
$slot = if ($Mode -eq 'VLC') {
    @{ FilePath=(Resolve-Path -LiteralPath $LocalVideo).Path; Part=0; Cid=0; EpisodeId=0; SeasonId=0 }
} else { @{ Bvid='BV1Kb411W75N'; Part=2; Cid=84319446; EpisodeId=0; SeasonId=0 } }
$library = @{ Version=1; Current=@{ SavedUtc='DATE_TOKEN'; Slots=@($slot) }; History=@() }
$date = '\/Date({0})\/' -f [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
$json = ($library | ConvertTo-Json -Depth 6).Replace('DATE_TOKEN', $date)
[IO.File]::WriteAllText((Join-Path $profile 'episode-library.json'),$json,[Text.UTF8Encoding]::new($false))
$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
$references = @('WPF/WindowsBase.dll','WPF/PresentationCore.dll','WPF/PresentationFramework.dll','System.Xaml.dll') |
    ForEach-Object { '/reference:' + (Join-Path $framework $_) }
$probe = Join-Path $out 'VolumeWpfProbe.exe'
& (Join-Path $framework 'csc.exe') /nologo /target:winexe /platform:x64 /warnaserror+ "/out:$probe" @references (Join-Path $PSScriptRoot 'VolumeWpfProbe.cs')
if ($LASTEXITCODE) { throw 'Volume probe compilation failed.' }
Add-Type -Path (Join-Path $PSScriptRoot '../preview28/IsolatedDesktop.cs')
$status = [TwinPlayPreview28Desktop]::Run($probe, ('"{0}" "{1}" "{2}" {3}' -f $probe,$candidate,$out,$Mode),95000,$false)
Get-Content -LiteralPath (Join-Path $out 'result.txt')
if ($status) { throw "Volume probe exited $status." }

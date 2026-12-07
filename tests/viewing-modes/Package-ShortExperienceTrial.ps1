param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$RuntimePackage
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$runtime = (Resolve-Path -LiteralPath $RuntimePackage).Path
$vlc = Join-Path $runtime 'libvlc'

foreach ($path in 'win-x64/libvlc.dll','win-x64/libvlccore.dll','win-x64/COPYING.txt','win-x64/plugins') {
    if (!(Test-Path -LiteralPath (Join-Path $vlc $path))) { throw "Missing VLC runtime file or directory: $path" }
}

$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw "Choose a new package directory: $output" }
$commit = & git -C $root rev-parse HEAD
if ($LASTEXITCODE) { throw 'Could not resolve the source commit.' }
if (& git -C $root status --porcelain) { throw 'Commit the source tree before building the trial package.' }
if ($LASTEXITCODE) { throw 'Could not verify the source tree state.' }

$null = New-Item -ItemType Directory -Path $output
$app = Join-Path $output 'app'
$relay = (New-Item -ItemType Directory -Path (Join-Path $output 'relay')).FullName
$exe = & (Join-Path $root 'Build.ps1') -OutputDirectory $app
Copy-Item -LiteralPath $vlc -Destination $app -Recurse
Copy-Item -LiteralPath (Join-Path $root 'relay/server.py') -Destination $relay
foreach ($file in 'Start-ViewingTrial.ps1','Start-ViewingTrial.cmd') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $output
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ShortExperienceTrial.md') -Destination (Join-Path $output 'README.md')

$files = @(Get-ChildItem -LiteralPath $output -File -Recurse | Sort-Object FullName | ForEach-Object {
    $path = $_.FullName.Substring($output.Length + 1).Replace('\','/')
    $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
    if ($path.StartsWith('app/libvlc/')) {
        $original = Join-Path $runtime $path.Substring(4)
        if ((Get-FileHash -LiteralPath $original -Algorithm SHA256).Hash -ne $hash) {
            throw "VLC file differs from the runtime package: $path"
        }
    }
    [ordered]@{ path=$path; bytes=$_.Length; sha256=$hash }
})
$protocol = Select-String -LiteralPath (Join-Path $root 'src/Wire.cs') -Pattern 'private const int Version = (\d+);'
if (!$protocol) { throw 'Could not identify the room protocol version.' }
[ordered]@{
    productVersion=$exe.VersionInfo.ProductVersion
    sourceCommit=$commit
    roomProtocol=[int]$protocol.Matches[0].Groups[1].Value
    executable=($files | Where-Object { $_.path -eq 'app/TwinPlay.exe' })
    files=$files
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $output 'build-manifest.json') -Encoding UTF8
Get-Item -LiteralPath (Join-Path $output 'build-manifest.json')

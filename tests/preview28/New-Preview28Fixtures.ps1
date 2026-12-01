param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$Ffmpeg = 'ffmpeg.exe'
)

$ErrorActionPreference = 'Stop'
$ffmpegExe = (Get-Command -Name $Ffmpeg -CommandType Application -ErrorAction Stop).Source
$output = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$clips = @(
    @{ name = 'Series A - E01.mp4'; color = '0x173f69'; hz = 440; label = 'Series A E01'; seconds = 75 }
    @{ name = 'Series A - E03.mp4'; color = '0x9a4515'; hz = 660; label = 'Series A E03'; seconds = 75 }
    @{ name = 'Series B - E02.mp4'; color = '0x276136'; hz = 880; label = 'Series B E02'; seconds = 75 }
)
$paths = @{}
foreach ($clip in $clips) {
    $file = Join-Path $output $clip.name
    $video = "color=c=$($clip.color):s=640x360:r=24:d=$($clip.seconds)"
    $audio = "sine=frequency=$($clip.hz):sample_rate=48000:duration=$($clip.seconds)"
    $overlay = "drawtext=text='$($clip.label) %{pts\:hms}':fontcolor=white:fontsize=28:x=(w-tw)/2:y=(h-th)/2"
    $ffmpegArgs = @('-hide_banner','-loglevel','error','-nostdin','-n','-f','lavfi','-i',$video,'-f','lavfi','-i',$audio,
        '-vf',$overlay,'-c:v','libx264','-pix_fmt','yuv420p','-preset','ultrafast','-crf','26','-c:a','aac','-b:a','80k','-shortest',$file)
    & $ffmpegExe @ffmpegArgs
    if ($LASTEXITCODE -ne 0) { throw "FFmpeg failed for $($clip.name)." }
    $paths[$clip.name] = $file
}
Copy-Item -LiteralPath $paths['Series A - E03.mp4'] -Destination (Join-Path $output 'Series A - E03 [duplicate].mp4')
Copy-Item -LiteralPath $paths['Series A - E01.mp4'] -Destination (Join-Path $output 'Series A - Bonus.mp4')

Get-ChildItem -LiteralPath $output -File | Sort-Object Name | ForEach-Object {
    "$((Get-FileHash -LiteralPath $_.FullName).Hash)  $($_.Name)"
} | Set-Content -LiteralPath (Join-Path $output 'SHA256SUMS.txt') -Encoding ASCII
Get-Item -LiteralPath $output

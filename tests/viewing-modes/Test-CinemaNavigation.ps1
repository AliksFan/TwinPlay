param([Parameter(Mandatory)][string]$Candidate)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework
$path = (Resolve-Path -LiteralPath $Candidate).Path
$app = [Reflection.Assembly]::LoadFrom($path)
$sourceType = $app.GetType('TwinPlay.EpisodeSource', $true)
$playlistType = $app.GetType('TwinPlay.EpisodePlaylist', $true)
$referenceType = $app.GetType('TwinPlay.EpisodeReference', $true)
$settingsType = $app.GetType('TwinPlay.RoomSettings', $true)
$roomType = $app.GetType('TwinPlay.Room', $true)
$modeType = $app.GetType('TwinPlay.RoomMode', $true)
$endingType = $app.GetType('TwinPlay.ShortEndBehavior', $true)
$commandType = $app.GetType('TwinPlay.CinemaCommand', $true)
$playerType = $app.GetType('TwinPlay.RoomPlayer', $true)
$targetMethod = $playerType.GetMethod('CinemaNavigationTarget', [Reflection.BindingFlags]'NonPublic,Static')
$author = [guid]::NewGuid()

function New-Source([string]$Identity) {
    [Activator]::CreateInstance($sourceType, @($Identity, [int]1, [long]0, $null, $null))
}

function Edit-Cinema($Command, [string]$Expected) {
    $arguments = [object[]]@($author, $Command, [long]0)
    $result = $editMethod.Invoke($room, $arguments)
    if ($result.ToString() -ne $Expected) { throw "Cinema command returned $result, expected $Expected." }
    [long]$arguments[2]
}

$sources = [Array]::CreateInstance($sourceType, 3)
$sources.SetValue((New-Source 'BV1aA0000001'), 0)
$sources.SetValue((New-Source 'BV1aA0000002'), 1)
$sources.SetValue((New-Source 'BV1aA0000003'), 2)
$playlist = $playlistType.GetMethod('FromSources').Invoke($null, [object[]](,$sources))
$settings = [Activator]::CreateInstance($settingsType, @(
    [Enum]::Parse($modeType, 'Cinema'), $false, [Enum]::Parse($endingType, 'Loop')
))
$room = $roomType.GetConstructors()[0].Invoke([object[]]@($author, 'Navigation QA', $playlist, $null, $settings))
$editMethod = $roomType.GetMethods() | Where-Object { $_.Name -eq 'EditCinema' -and $_.GetParameters().Count -eq 3 }
$playbackProperty = $roomType.GetProperty('Playback')
$select = $commandType.GetMethod('Select')
$set = $commandType.GetMethod('Set')
$null = Edit-Cinema ($select.Invoke($null, @([long]2))) 'Applied'

$details = @()
foreach ($direction in $true,$false) {
    $slot = if ($direction) { 3 } else { 2 }
    $oldDisplay = $playbackProperty.GetValue($room, $null)
    $oldId = [long]$targetMethod.Invoke($null, @($oldDisplay, $direction))
    if (!$oldId) { throw 'The displayed navigation has no target ID.' }
    $expectedSlot = if ($direction) { 2 } else { 3 }
    $replacement = New-Source $(if ($direction) { 'BV1aA0000004' } else { 'BV1aA0000005' })
    $reference = $referenceType.GetMethod('FromSource').Invoke($null, @($replacement))
    $newId = Edit-Cinema ($set.Invoke($null, @($slot, $oldId, $reference))) 'Applied'
    if (!$newId -or $newId -eq $oldId) { throw 'Replacing a slot did not allocate a different ID.' }

    $null = Edit-Cinema ($select.Invoke($null, @($oldId))) 'Stale'
    $current = $playbackProperty.GetValue($room, $null)
    $slotField = $current.GetType().GetField('Slot')
    if ($slotField.GetValue($current) -ne $expectedSlot) { throw 'The stale button request changed the current slot.' }
    $freshId = [long]$targetMethod.Invoke($null, @($current, $direction))
    if ($freshId -ne $newId) { throw 'The next UI snapshot did not address the replacement entry.' }
    $null = Edit-Cinema ($select.Invoke($null, @($freshId))) 'Applied'
    if ($slotField.GetValue($playbackProperty.GetValue($room, $null)) -ne $slot) { throw 'A fresh navigation did not switch slots.' }
    $details += [ordered]@{ direction=$(if ($direction) { 'Next' } else { 'Previous' }); targetSlot=$slot
        oldId=$oldId; replacementId=$newId; staleResult='Stale'; freshResult='Applied' }
}
[ordered]@{ executable=$path; sha256=(Get-FileHash -LiteralPath $path).Hash; passed=$true; checks=$details } |
    ConvertTo-Json -Depth 5

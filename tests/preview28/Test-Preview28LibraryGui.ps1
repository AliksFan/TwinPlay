function Initialize-Preview28Scenario {
    $orderDir = (New-Item -ItemType Directory -Path (Join-Path $OutputDirectory 'library-fixtures')).FullName
    $items = [ordered]@{
        'Alpha S01E03.mp4' = 'Series A - E03.mp4'
        'Alpha S01E01.mp4' = 'Series A - E01.mp4'
        'Alpha S01E03 duplicate.mp4' = 'Series A - E03 [duplicate].mp4'
        'Alpha S01 花絮.mp4' = 'Series A - Bonus.mp4'
        'Beta 第02集.mp4' = 'Series B - E02.mp4'
    }
    $slots = @(foreach ($item in $items.GetEnumerator()) {
        $path = Join-Path $orderDir $item.Key
        Copy-Item -LiteralPath (Join-Path $FixtureDirectory $item.Value) -Destination $path
        LocalSlot-28 $path
    })
    Set-FixtureProfile28 host $slots
}

function Write-PlaylistFixture28([string]$Name,[AllowEmptyCollection()][object[]]$Slots) {
    $date = [DateTime]::UtcNow
    $payload = [ordered]@{ Version=1; Playlist=[ordered]@{ SavedUtc=$date; Slots=@($Slots) } }
    $path = Join-Path $OutputDirectory "$Name.twinplaylist"
    Write-FixtureJson28 $path $payload
    $path
}

function Open-Playlist28([string]$Path) {
    Episodes-28 host
    Click-28 host (Widget-28 host OpenPlaylist)
    File-28 host '打开分集表' $Path
    $null = Until { (Widget host EpisodeNotice).Current.Name -match '^已打开 ' } 'open playlist processing'
}

function Move-PlaylistRows28([int]$From,[int]$To,[string]$Screenshot) {
    Activate host
    $fromBounds = (Until { Row-28 host $From } "source row $From").Current.BoundingRectangle
    $toBounds = (Until { Row-28 host $To } "destination row $To").Current.BoundingRectangle
    $x = [int]($fromBounds.Left + $fromBounds.Width*.55)
    $y0 = [int]($fromBounds.Top + $fromBounds.Height*.56)
    $y1 = [int]($toBounds.Top + $toBounds.Height*.20)
    Check-28 ((OwnedPoint host $x $y0) -and (OwnedPoint host $x $y1)) 'Drag points must belong to the candidate.'
    [void][TwinPlayAcceptanceWindow]::SetCursorPos($x,$y0)
    Start-Sleep -Milliseconds 80
    [TwinPlayAcceptanceWindow]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
    try {
        for ($i=1; $i -le 10; $i++) {
            $y = [int]($y0 + ($y1-$y0)*($i/10.0))
            [void][TwinPlayAcceptanceWindow]::SetCursorPos($x,$y)
            Start-Sleep -Milliseconds 35
        }
        Shot-28 host $Screenshot
    } finally {
        [TwinPlayAcceptanceWindow]::mouse_event(4,0,0,0,[UIntPtr]::Zero)
    }
}

function Test-Preview28Scenario {
    $one = 'Alpha S01E01.mp4'
    $three = 'Alpha S01E03.mp4'
    $duplicate = 'Alpha S01E03 duplicate.mp4'
    $extra = 'Alpha S01 花絮.mp4'
    $other = 'Beta 第02集.mp4'

    Episodes-28 host
    Click-28 host (Widget-28 host OrderPlaylist)
    ExpectSlots-28 host @($one,'_',$three,$duplicate,$extra,'_',$other)
    Record-28 'Automatic ordering groups two works, keeps one missing episode in each, plus duplicate and extra' @{
        rows=@(Rows-28 host); screenshot=(Shot-28 host 'two-works-ordering')
    }

    $singleShot = Move-PlaylistRows28 7 3 'physical-single-drag-held'
    ExpectSlots-28 host @($one,'_',$other,$three,$duplicate,$extra,'_')
    Click-28 host (Row-28 host 1)
    [TwinPlayAcceptanceWindow]::keybd_event(16,0,0,[UIntPtr]::Zero)
    try { Click-28 host (Row-28 host 3) } finally {
        [TwinPlayAcceptanceWindow]::keybd_event(16,0,2,[UIntPtr]::Zero)
    }
    $itemPattern = [Windows.Automation.SelectionItemPattern]::Pattern
    $null = Until {
        (Row-28 host 1).GetCurrentPattern($itemPattern).Current.IsSelected -and
        (Row-28 host 3).GetCurrentPattern($itemPattern).Current.IsSelected
    } 'two disjoint selected rows'
    $multipleShot = Move-PlaylistRows28 1 7 'physical-multiple-drag-held'
    ExpectSlots-28 host @('_',$three,$duplicate,$extra,$one,$other,'_')
    Record-28 'Single and disjoint batch move via held physical drag' @{
        single=$singleShot; batch=$multipleShot; rows=@(Rows-28 host); after=(Shot-28 host 'physical-drag-result')
    }

    $missing = Join-Path $OutputDirectory 'unavailable-media.mp4'
    $blue = Join-Path $FixtureDirectory 'Series A - E01.mp4'
    $roundtripSeed = Write-PlaylistFixture28 'roundtrip-input' @((LocalSlot-28 $missing),(LocalSlot-28 $blue),$null,$null)
    Open-Playlist28 $roundtripSeed
    ExpectSlots-28 host @('unavailable-media.mp4','Series A - E01.mp4','_','_')
    $export = Join-Path $OutputDirectory 'saved-from-gui.twinplaylist'
    Click-28 host (Widget-28 host SavePlaylist)
    File-28 host '另存分集表' $export
    $null = Until { Test-Path -LiteralPath $export } 'real Save As output'
    Click-28 host (Widget-28 host ClearPlaylist)
    ExpectSlots-28 host @()
    Open-Playlist28 $export
    ExpectSlots-28 host @('unavailable-media.mp4','Series A - E01.mp4','_','_')
    $preRestart = (ProcessFor host).Id
    Start-Preview28Role host
    $null = Until { WindowFor host } 'restarted player'
    Episodes-28 host
    Check-28 ((ProcessFor host).Id -ne $preRestart) 'App did not restart.'
    $rows = @(Rows-28 host)
    Check-28 ($rows.Count -eq 4 -and $rows[0] -match 'unavailable-media.mp4' -and
        $rows[2] -match '空位' -and $rows[3] -match '空位' -and !(Test-Path -LiteralPath $missing)) 'The restarted UI lost the path or trailing slots.'
    Record-28 'GUI Save As and Open round trip, restart preserves unavailable path and both tail blanks' @{
        exportSha256=(Get-FileHash -LiteralPath $export).Hash; rows=$rows; screenshot=(Shot-28 host 'restarted-tail-and-unavailable')
    }

    $playableSeed = Write-PlaylistFixture28 'playable-restart-input' @((LocalSlot-28 $blue),$null,(LocalSlot-28 $missing),$null)
    Open-Playlist28 $playableSeed
    ExpectSlots-28 host @('Series A - E01.mp4','_','unavailable-media.mp4','_')
    $restarts = @(foreach ($attempt in 1..3) {
        $previous = (ProcessFor host).Id
        Start-Preview28Role host
        $null = Until { WindowFor host } "cold restart $attempt main window"
        $current = (ProcessFor host).Id
        Check-28 ($current -ne $previous) 'A fresh candidate process was required.'
        $decoded = Until { Log-28 host 'PLAYER_OPENED slot=1 .*target=0\.000 playing=False' } "cold restart $attempt uses actual local playback" 20
        ExpectSlots-28 host @('Series A - E01.mp4','_','unavailable-media.mp4','_')
        [ordered]@{ attempt=$attempt; id=$current; decoded=$decoded }
    })
    Episodes-28 host
    $rows = @(Rows-28 host)
    Check-28 ($rows.Count -eq 4 -and $rows[0] -match 'Series A - E01.mp4' -and
        $rows[1] -match '空位' -and $rows[2] -match 'unavailable-media.mp4' -and $rows[3] -match '空位') 'Playable restart changed the mixed table.'
    Record-28 'Three fresh processes restore a playable, empty, unavailable and trailing-blank table with real VLC decode' @{
        restarts=$restarts; rows=$rows; screenshot=(Shot-28 host 'restart-playable-with-gaps')
    }

    for ($index=1; $index -le 12; $index++) {
        $name = 'History-{0:00}' -f $index
        $source = Join-Path $OutputDirectory "$name.mp4"
        $file = Write-PlaylistFixture28 $name @((LocalSlot-28 $source))
        Open-Playlist28 $file
        ExpectSlots-28 host @("$name.mp4")
    }
    $history = @((Profile-28 host).History | ForEach-Object { [IO.Path]::GetFileName($_.Slots[0].FilePath) })
    $expected = @(11..2 | ForEach-Object { 'History-{0:00}.mp4' -f $_ })
    Check-28 (($history -join '|') -eq ($expected -join '|')) 'History did not retain the last ten distinct replaced tables.'
    Click-28 host (Widget-28 host PlaylistHistory)
    $null = Until { OwnedElement-28 host RestorePlaylist1 } 'first history menu entry'
    $menuShot = Shot-28 host 'history-ten-different-tables'
    if (!(OwnedElement-28 host RestorePlaylist10)) {
        $first = (OwnedElement-28 host RestorePlaylist1).Current.BoundingRectangle
        $x = [int]($first.Left+$first.Width/2)
        $y = [int]($first.Top+$first.Height/2)
        Check-28 (OwnedPoint host $x $y) 'History wheel location belongs to the candidate.'
        [void][TwinPlayAcceptanceWindow]::SetCursorPos($x,$y)
        foreach ($step in 1..8) {
            if (OwnedElement-28 host RestorePlaylist10) { break }
            [TwinPlayAcceptanceWindow]::mouse_event(0x0800,0,0,[uint32]4294967176,[UIntPtr]::Zero)
            Start-Sleep -Milliseconds 170
        }
    }
    $tenth = Until { OwnedElement-28 host RestorePlaylist10 } 'tenth history menu entry after scrolling'
    Check-28 (!(OwnedElement-28 host RestorePlaylist11)) 'The menu exposed an eleventh table.'
    $scrolledShot = Shot-28 host 'history-tenth-entry'
    Click-28 host $tenth
    ExpectSlots-28 host @('History-02.mp4')
    Record-28 'Ten distinct recent tables appear in order and the tenth restores from the menu' @{
        profiles=$history; screenshot=$menuShot; scrolledScreenshot=$scrolledShot; restored=@(Rows-28 host)
    }
}

. (Join-Path $PSScriptRoot 'Test-PublicShortPlayback.ps1')

function Read-WebBounds([string]$Role) {
    $document = [Windows.Automation.PropertyCondition]::new($uia::ControlTypeProperty,[Windows.Automation.ControlType]::Document)
    $root = WindowFor $Role
    $page = $root.FindAll($desc,$document) | Where-Object { !$_.Current.BoundingRectangle.IsEmpty } |
        Sort-Object { $_.Current.BoundingRectangle.Width * $_.Current.BoundingRectangle.Height } -Descending | Select-Object -First 1
    if ($page) { $page.Current.BoundingRectangle.ToString([Globalization.CultureInfo]::InvariantCulture) }
}

function Capture-SocialPanels([string]$Role, [string]$Platform, [string]$Label, [int]$Width) {
    $transform = (WindowFor $Role).GetCurrentPattern([Windows.Automation.TransformPattern]::Pattern)
    $transform.Resize($Width,740)
    Start-Sleep -Milliseconds 350
    $prefix = "$Label-$Width"
    $before = Read-WebBounds $Role
    $beforeShot = Save-ShortShot $Role "$prefix-before" -Video
    $shots = [ordered]@{ before=$beforeShot }
    $loadingPrefix = [string][char]0x6B63 + [char]0x5728
    foreach ($entry in @(@('ShortComments','comments'),@('ShortFavorite','favorite'))) {
        Wake-29 $Role
        $action = $entry[1]
        $pattern = "WORK_SOCIAL_PANEL platform=$Platform action=$action"
        $count = @(Log-28 $Role $pattern).Count
        RoomAction30 $Role $entry[0]
        $close = Widget-28 $Role CloseWorkSocial
        $ready = Until {
            if (@(Log-28 $Role $pattern).Count -gt $count) { 'official-panel' }
            else {
                $status = Present $Role WorkSocialStatus
                if ($status -and $status.Current.Name -and !$status.Current.Name.StartsWith($loadingPrefix)) { $status.Current.Name }
            }
        } "$Platform reports a terminal $action outcome" 25
        $after = Read-WebBounds $Role
        if ($before -and $after) { Check-28 ($before -ceq $after) "$Platform WebView bounds changed opening $action." }
        $entries = $null
        if ($action -eq 'comments' -and $ready -eq 'official-panel') {
            try {
                $entries = Until { Log-28 $Role "WORK_SOCIAL_COMMENTS platform=$Platform count=[1-9]" | Select-Object -Last 1 } `
                    "$Platform real comment rows" 5
            } catch { }
        }
        $closeRect = $close.Current.BoundingRectangle
        $panel = Present $Role WorkSocialPanel
        $panelRect = if ($panel) { $panel.Current.BoundingRectangle } else { (WindowFor $Role).Current.BoundingRectangle }
        Check-28 ($panelRect.Contains($closeRect)) "$Platform close button lies outside the usable right edge."
        $video = Save-ShortShot $Role "$prefix-$action" -Video
        $chrome = Save-ShortShot $Role "$prefix-$action-controls"
        $shots[$action] = @{ result=$ready; entries=$entries; video=$video; controls=$chrome; webBounds=$after; closeBounds=$closeRect.ToString() }
        ClickWidget $Role CloseWorkSocial
        $null = Until { !(Present $Role CloseWorkSocial) } "$Platform closes $action"
    }
    Record-28 "Public $Label work at $Width physical pixels" @{ webBounds=$before; shots=$shots }
}

function Test-Preview28Scenario {
    $omitFile = Join-Path $OutputDirectory 'omit-next-candidates'
    $relay = Start-Directory31
    $driver = $null
    try {
        $info = [Diagnostics.ProcessStartInfo]::new($env:TP_VIEWING_PUBLIC_DRIVER)
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardInput = $info.RedirectStandardOutput = $true
        $driver = [Diagnostics.Process]::Start($info)
        $code = $driver.StandardOutput.ReadLineAsync()
        Check-28 ($code.Wait(12000) -and $code.Result -match '^\d{8}$') 'Local public-work host opened a room.'
        foreach ($role in $Roles) {
            Submit31 $role $code.Result
            $null = Widget-28 $role ExitRoom
        }
        $failures = @()
        foreach ($work in @(
            @{ platform='bilibili'; command='bilibili'; ready='BILI_PLAYER_APPLIED .*playing=True cid=84319446' },
            @{ platform='douyin'; command='douyin-portrait'; ready='DOUYIN_PLAYER_APPLIED id=7714327072948194560 .*frames=[1-9]' }
        )) {
            try {
                Check-28 ((Send-Replay $driver $work.command) -eq 'Applied') 'The room accepted the specified public work.'
                $viewer = Until {
                    foreach ($role in $Roles) { if (Log-28 $role $work.ready) { $role; break } }
                } "a viewer decoded $($work.command)" 75
                Check-28 ((Send-Replay $driver pause) -eq 'Paused') 'The replay host requested a pause.'
                $null = Until { (Widget-28 $viewer TogglePlay).Current.Name -eq ([string][char]0x64AD + [char]0x653E) } "paused $($work.command)"
                foreach ($width in 1440,740) { Capture-SocialPanels $viewer $work.platform $work.command $width }
            } catch {
                $failures += $work.command
                Record-28 "Public $($work.command) probe interrupted" $_.ToString()
            }
        }
        Check-28 (!$failures) ('Public probes interrupted: ' + ($failures -join ', '))
    } finally {
        if ($driver -and !$driver.HasExited) {
            $driver.StandardInput.Close()
            if (!$driver.WaitForExit(5000)) { $driver.Kill() }
        }
        if ($relay -and !$relay.HasExited) {
            $relay.Kill()
            $null = $relay.WaitForExit(5000)
        }
    }
}

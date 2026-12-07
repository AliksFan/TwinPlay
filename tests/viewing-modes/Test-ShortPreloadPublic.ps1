. (Join-Path $PSScriptRoot 'Test-PublicShortPlayback.ps1')

function Read-PreloadResources {
    $children = @(Get-CimInstance Win32_Process -Filter "Name='msedgewebview2.exe'")
    $roleMemory = @{}
    foreach ($role in $Roles) {
        $root = (ProcessFor $role).Id
        $ids = [Collections.Generic.HashSet[int]]::new()
        [void]$ids.Add($root)
        do {
            $count = $ids.Count
            foreach ($child in $children) {
                if ($ids.Contains([int]$child.ParentProcessId)) { [void]$ids.Add([int]$child.ProcessId) }
            }
        } while ($ids.Count -ne $count)
        $processes = Get-Process -Id @($ids) -ErrorAction SilentlyContinue
        $roleMemory[$role] = @{
            processes=@($processes).Count
            privateBytes=($processes | Measure-Object PrivateMemorySize64 -Sum).Sum
        }
    }
    @{
        timeUtc = [DateTimeOffset]::UtcNow.ToString('o')
        roleMemory = $roleMemory
        network = @(Get-NetAdapterStatistics -ErrorAction SilentlyContinue |
            Select-Object Name,ReceivedBytes,SentBytes)
    }
}

function Test-EarlyShortHandoff([Diagnostics.Process]$Driver) {
    $work = 'https://www.douyin.com/video/7695019583799495931'
    $url = [regex]::Escape($work)
    Check-28 ((Send-Replay $Driver 'reserve-douyin-early') -eq 'Reserved') 'Published the work reservation.'
    $started = Until { Log-28 guest "SHORT_PRELOAD_START url=$url" } 'preload starts before room selection' 15
    Check-28 (!(Log-28 guest "SHORT_PRELOAD_READY url=$url")) 'Select the work before readiness.'
    Check-28 ((Send-Replay $Driver 'use-reservation') -eq 'Applied') 'The room accepted the matching work.'
    $opened = Until { Log-28 guest "SHORT_OPEN .*path=inflight url=$url" } 'the receiver adopts its in-flight candidate' 6
    $frame = Until { Log-28 guest "SHORT_FIRST_FRAME .*path=inflight .*url=$url" } 'the correct work presents a first frame without a cold retry' 65
    Check-28 (!(Log-28 guest "SHORT_PRELOAD_REOPEN url=$url")) 'The selected work never discarded and cold-reopened its browser.'
    $shot = Save-ShortShot guest 'handoff-public-douyin' -Video
    Record-28 'The exact EXE hands off the original public Douyin work through room selection' @{
        preload=$started; selection=$opened; firstFrame=$frame; video=$shot
        platformRecovery=@(Log-28 guest 'DOUYIN_WORK_RECOVERY id=7695019583799495931 ')
    }
}

function Test-Preview28Scenario {
    $omitFile = Join-Path $OutputDirectory 'omit-next-candidates'
    $script:relay = Start-Directory31
    $driver = $null
    try {
        $info = [Diagnostics.ProcessStartInfo]::new($env:TP_VIEWING_PUBLIC_DRIVER)
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardInput = $info.RedirectStandardOutput = $true
        $info.EnvironmentVariables['TWINPLAY_LOG_DIR'] = $record.logDirectory
        $driver = [Diagnostics.Process]::Start($info)
        $room = $driver.StandardOutput.ReadLineAsync()
        Check-28 ($room.Wait(12000) -and $room.Result -match '^\d{8}$') 'Local test host opened a room number.'
        foreach ($role in $Roles) {
            Submit31 $role $room.Result
            $null = Widget-28 $role ExitRoom
        }
        if ($Case -eq 'ShortPreloadHandoff') {
            Test-EarlyShortHandoff $driver
            return
        }
        $failures = @()
        foreach ($example in @(
            @{ platform='bilibili'; url='bilibili\.com/video/BV1Kb411W75N' },
            @{ platform='douyin'; url='douyin\.com/video/7712737964660477224' }
        )) {
            $cold = @{}
            $warm = @{}
            $ready = @{}
            try {
                $resourcesBefore = Read-PreloadResources
                Check-28 ((Send-Replay $driver $example.platform) -eq 'Applied') 'Cold work published.'
                foreach ($role in $Roles) {
                    try {
                        $cold[$role] = Until { Log-28 $role "SHORT_FIRST_FRAME .*path=cold .*url=.*$($example.url)" | Select-Object -Last 1 } "${role}: cold first frame" 70
                    } catch { $failures += "$($example.platform) $($_.Exception.Message)" }
                }
                Record-28 "Cold first frame for $($example.platform)" $cold
            } catch {
                $failures += "$($example.platform) cold $($_.Exception.Message)"
                Record-28 "Cold playback did not complete for $($example.platform)" $cold
            }
            try {
                Check-28 ((Send-Replay $driver 'reset-short') -eq 'True') 'Returned to an empty short room.'
                $beforeReservation = Read-PreloadResources
                Check-28 ((Send-Replay $driver "reserve-$($example.platform)") -eq 'Reserved') 'Test host announced the work.'
                foreach ($role in $Roles) {
                    try {
                        $ready[$role] = Until {
                            $event = Log-28 $role "SHORT_PRELOAD_(READY |UNAVAILABLE )url=.*$($example.url)" | Select-Object -Last 1
                            if ($event) { $event }
                        } "${role}: muted candidate result" 65
                    } catch { $failures += "$($example.platform) $($_.Exception.Message)" }
                }
                $afterReservation = Read-PreloadResources
                Record-28 "Hidden preparation for $($example.platform)" @{
                    readiness=$ready; beforeCold=$resourcesBefore; beforeReservation=$beforeReservation; afterReservation=$afterReservation
                }
                if ($example.platform -eq 'douyin') { Start-Sleep -Seconds 10 }
                Check-28 ((Send-Replay $driver 'use-reservation') -eq 'Applied') 'Room consumes the reservation.'
                foreach ($role in $Roles) {
                    $path = if ($ready[$role] -like '*SHORT_PRELOAD_READY*') { 'warm' } else { 'cold' }
                    $priorFrame = $cold[$role]
                    try {
                        $warm[$role] = Until {
                            $frame = Log-28 $role "SHORT_FIRST_FRAME .*path=$path .*url=.*$($example.url)" | Select-Object -Last 1
                            if ($frame -and $frame -ne $priorFrame) { $frame }
                        } "${role}: $path first frame after reservation" 65
                    } catch { $failures += "$($example.platform) $($_.Exception.Message)" }
                    if ($path -eq 'cold') { $failures += "$($example.platform) ${role}: candidate did not warm" }
                }
                Record-28 "First frame after candidate selection for $($example.platform)" $warm
            } catch {
                $failures += "$($example.platform) warm $($_.Exception.Message)"
                Record-28 "Warm playback did not complete for $($example.platform)" @{
                    readiness=$ready; warm=$warm; resources=(Read-PreloadResources)
                }
            }
            Check-28 ((Send-Replay $driver 'reset-short') -eq 'True') 'Cleared the measured work and candidates.'
        }
        if ($failures.Count) { throw ($failures -join '. ') }
    } finally {
        if ($driver -and !$driver.HasExited) {
            $driver.StandardInput.Close()
            if (!$driver.WaitForExit(5000)) { $driver.Kill() }
        }
        if ($script:relay -and !$script:relay.HasExited) {
            $script:relay.Kill()
            $null = $script:relay.WaitForExit(5000)
        }
    }
}

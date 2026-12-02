using namespace System.Windows.Automation

function ProcessFor([string]$Role) {
    $identity = $session.processes.$Role
    $process = Get-Process -Id $identity.id
    if ($process.Path -ne $identity.exe -or $process.StartTime.ToUniversalTime().Ticks.ToString() -ne $identity.startTicks) {
        throw "Unexpected process identity for $Role."
    }
    $process
}

function WindowFor([string]$Role) {
    $process = ProcessFor $Role
    $filter = [PropertyCondition]::new($uia::ProcessIdProperty, $process.Id)
    $uia::RootElement.FindAll($children, $filter) |
        Where-Object { $_.Current.Name -eq 'TwinPlay' -and (Visible $_) } | Select-Object -First 1
}

function ChromeFor([string]$Role) {
    $window = WindowFor $Role
    if ($window) {
        $window.FindFirst($desc, [PropertyCondition]::new($uia::NameProperty, 'TwinPlay 播放控件'))
    }
}

function Check-28([bool]$Pass, [string]$Message) {
    if (!$Pass) { throw $Message }
}

function Record-28([string]$Name, $Data = $null) {
    $result.checks.Add([ordered]@{ name=$Name; utc=[DateTimeOffset]::UtcNow.ToString('o'); data=$Data })
    Write-Host $Name
}

function Log-28([string]$Role, [string]$Pattern) {
    $logFile = Get-ChildItem -LiteralPath $session.logDirectory -Filter "*-$($session.processes.$Role.id).log" |
        Select-Object -First 1
    if ($logFile) { Select-String -LiteralPath $logFile.FullName -Pattern $Pattern | ForEach-Object Line }
}

function Widget-28([string]$Role, [string]$Id) {
    Until { Present $Role $Id } "$Role $Id visible" 12
}

function Controls-28([string]$Role) {
    $null = Until { WindowFor $Role } "$Role owns a player window" 15
    Activate $Role
    $null = Until {
        if (Present $Role ShowEpisodes) { return $true }
        MovePointer $Role
        Start-Sleep -Milliseconds 65
        [bool](Present $Role ShowEpisodes)
    } "$Role controls visible after mouse motion" 12
}

function Path-28([string]$Role) {
    Join-Path $OutputDirectory "profiles\$Role\playlist\episode-library.json"
}

function Profile-28([string]$Role) {
    $sharing = [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete
    $stream = [IO.File]::Open((Path-28 $Role), [IO.FileMode]::Open, [IO.FileAccess]::Read, $sharing)
    $reader = [IO.StreamReader]::new($stream,[Text.Encoding]::UTF8)
    try { $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
}

function Write-FixtureJson28([string]$Path,$Payload) {
    Add-Type -AssemblyName System.Web.Extensions
    $serializer = [System.Web.Script.Serialization.JavaScriptSerializer]::new()
    [IO.File]::WriteAllText($Path,$serializer.Serialize($Payload),[Text.UTF8Encoding]::new($false))
}

function Set-FixtureProfile28([string]$Role, [AllowEmptyCollection()][object[]]$Slots) {
    $existing = $record.processes[$Role]
    if ($existing -and (Get-Process -Id $existing.id -ErrorAction SilentlyContinue)) {
        throw "Stop the test role $Role before seeding its profile."
    }
    $path = Path-28 $Role
    $null = New-Item -ItemType Directory -Path (Split-Path -Parent $path) -Force
    $date = [DateTime]::UtcNow
    $profile = [ordered]@{ Version=1; Current=[ordered]@{ SavedUtc=$date; Slots=@($Slots) }; History=@() }
    Write-FixtureJson28 $path $profile
}

function LocalSlot-28([string]$Path) {
    [ordered]@{ FilePath=$Path; Part=0; Cid=0; EpisodeId=0; SeasonId=0 }
}

function Click-28([string]$Role, $Element, [switch]$Right) {
    Activate $Role
    $bounds = $Element.Current.BoundingRectangle
    $x = [int]($bounds.Left + $bounds.Width / 2)
    $y = [int]($bounds.Top + $bounds.Height / 2)
    Check-28 (OwnedPoint $Role $x $y) "$Role does not own input at $x,$y."
    Check-28 ([TwinPlayAcceptanceWindow]::SetCursorPos($x,$y)) 'Could not position the cursor.'
    $down,$up = if ($Right) { 8,16 } else { 2,4 }
    [TwinPlayAcceptanceWindow]::mouse_event($down,0,0,0,[UIntPtr]::Zero)
    [TwinPlayAcceptanceWindow]::mouse_event($up,0,0,0,[UIntPtr]::Zero)
}

function OpenPanel-28([string]$Role, [string]$Toggle, [string]$Target) {
    Controls-28 $Role
    if (!(Present $Role $Target)) { ClickWidget $Role $Toggle }
    $null = Widget-28 $Role $Target
}

function CloseSidebar-28([string]$Role) {
    if (Present $Role CloseSidebar) {
        ClickWidget $Role CloseSidebar
        $null = Until { !(Present $Role CloseSidebar) } "$Role closed sidebar"
    }
}

function Episodes-28([string]$Role) {
    OpenPanel-28 $Role ShowEpisodes EpisodeList
}

function OwnedElement-28([string]$Role, [string]$Id) {
    $filter = [PropertyCondition]::new($uia::AutomationIdProperty, $Id)
    foreach ($root in SameProcessWindows $Role) {
        $element = $root.FindAll($desc,$filter) | Where-Object { Visible $_ } | Select-Object -First 1
        if ($element) { return $element }
    }
}

function Row-28([string]$Role, [int]$Number) {
    $list = Widget-28 $Role EpisodeList
    $type = [PropertyCondition]::new($uia::ControlTypeProperty, [ControlType]::ListItem)
    $pattern = "^第 $Number 格，"
    $list.FindAll($desc,$type) | Where-Object { $_.Current.Name -match $pattern } | Select-Object -First 1
}

function Rows-28([string]$Role) {
    $list = Widget-28 $Role EpisodeList
    $type = [PropertyCondition]::new($uia::ControlTypeProperty, [ControlType]::ListItem)
    $list.FindAll($desc,$type) | ForEach-Object { $_.Current.Name }
}

function RowMenu-28([string]$Role, [int]$Number) {
    Episodes-28 $Role
    Click-28 $Role (Until { Row-28 $Role $Number } "$Role row $Number") -Right
    $null = Until { OwnedElement-28 $Role SwitchEpisode } "$Role row context menu"
}

function RowAction-28([string]$Role, [int]$Number, [string]$Action) {
    RowMenu-28 $Role $Number
    if ($Action -eq 'ReplaceEpisodeLocal') {
        $parent = Until { OwnedElement-28 $Role ReplaceEpisode } "$Role replace submenu"
        $parent.GetCurrentPattern([ExpandCollapsePattern]::Pattern).Expand()
    }
    Click-28 $Role (Until { OwnedElement-28 $Role $Action } "$Role $Action")
}

function File-28([string]$Role,[string]$Title,[string]$Path) {
    Activate $Role
    $owner = [IntPtr](WindowFor $Role).Current.NativeWindowHandle
    $dialog = Until {
        $h = [TwinPlayAcceptanceWindow]::FindOwnedDialog($owner,$Title)
        if ($h -ne [IntPtr]::Zero) { $h }
    } "$Role dialog $Title" 12
    Check-28 ((WindowPid $dialog) -eq (ProcessFor $Role).Id) "$Role does not own the file dialog."
    if ($Title -eq '另存分集表') {
        $null = Until {
            [TwinPlayTestFocus]::Raise($dialog,[uint32](ProcessFor $Role).Id) -and
            [TwinPlayAcceptanceWindow]::GetForegroundWindow() -eq $dialog
        } "$Role owns the Save As input"
        $r = New-Object TwinPlayAcceptanceWindow+Rect
        Check-28 ([TwinPlayAcceptanceWindow]::GetWindowRect($dialog,[ref]$r)) 'Save As dialog has no native bounds.'
        $x = [int]($r.Left+($r.Right-$r.Left)*.36)
        $y = [int]($r.Top+($r.Bottom-$r.Top)*.72)
        ClickPoint $Role $x $y
        [TwinPlayAcceptanceWindow]::keybd_event(17,0,0,[UIntPtr]::Zero)
        try { NativeKey $Role 65 } finally { [TwinPlayAcceptanceWindow]::keybd_event(17,0,2,[UIntPtr]::Zero) }
        Check-28 ([CinemaFileInput]::Write($Path)) 'Could not enter the isolated Save As path.'
        Start-Sleep -Milliseconds 160
        NativeKey $Role 13
        $null = Until { Test-Path -LiteralPath $Path } 'native Save As writes the designated file'
        $null = Until { [TwinPlayAcceptanceWindow]::FindOwnedDialog($owner,$Title) -eq [IntPtr]::Zero } "$Role closed Save As"
        return
    }
    for ($attempt=0; $attempt -lt 3; $attempt++) {
        if ([TwinPlayAcceptanceWindow]::FindOwnedDialog($owner,$Title) -eq [IntPtr]::Zero) { return }
        [void][TwinPlayAcceptanceWindow]::SubmitFileDialog($dialog,$Path)
        Start-Sleep -Milliseconds 320
    }
    if ([TwinPlayAcceptanceWindow]::FindOwnedDialog($owner,$Title) -eq [IntPtr]::Zero) { return }
    $uiDialog = $uia::FromHandle($dialog)
    $type = [PropertyCondition]::new($uia::ControlTypeProperty, [ControlType]::Edit)
    $edit = Until {
        $uiDialog.FindAll($desc,$type) | Where-Object { (Visible $_) -and ($_.Current.AutomationId -in '1148','1001' -or $_.Current.Name -match '文件名|File name') } | Select-Object -First 1
    } "$Role file name field"
    [void][TwinPlayAcceptanceWindow]::SetForegroundWindow($dialog)
    Click-28 $Role $edit
    Check-28 ([TwinPlayAcceptanceWindow]::GetForegroundWindow() -eq $dialog) 'File picker does not own keyboard input.'
    [TwinPlayAcceptanceWindow]::keybd_event(17,0,0,[UIntPtr]::Zero)
    try { NativeKey $Role 65 } finally { [TwinPlayAcceptanceWindow]::keybd_event(17,0,2,[UIntPtr]::Zero) }
    Check-28 ([CinemaFileInput]::Write($Path)) 'Could not enter the isolated fixture path.'
    $null = Until { $edit.GetCurrentPattern($value).Current.Value -eq $Path } "$Role file name matches fixture"
    $ok = Control $uiDialog '1'
    if ($ok -and (Visible $ok)) { Click-28 $Role $ok } else { NativeKey $Role 13 }
    $null = Until { [TwinPlayAcceptanceWindow]::FindOwnedDialog($owner,$Title) -eq [IntPtr]::Zero } "$Role closed file dialog $Title" 7
}

function Fill-28([string]$Role,[int]$Number,[string]$File,[switch]$Canvas) {
    if ($Canvas) {
        CloseSidebar-28 $Role
        ClickWidget $Role ChooseMissingVideo
    } else {
        RowAction-28 $Role $Number ReplaceEpisodeLocal
    }
    File-28 $Role "为第 $Number 集选择本地视频" $File
    $null = Until {
        $snapshot = (Profile-28 $Role).Current.Slots
        $snapshot.Count -ge $Number -and $snapshot[$Number-1].FilePath -eq $File
    } "$Role saved local source at slot $Number"
}

function Shot-28([string]$Role,[string]$Label) {
    Activate $Role
    Start-Sleep -Milliseconds 130
    ShotWindow ([IntPtr](WindowFor $Role).Current.NativeWindowHandle) "$Role-$Label" -Desktop
    "$Role-$Label.png"
}

function ExpectSlots-28([string]$Role,[AllowEmptyCollection()][string[]]$Expected) {
    $null = Until {
        $stored = @((Profile-28 $Role).Current.Slots)
        $actual = @(foreach ($slot in $stored) {
            if ($null -eq $slot) { '_' }
            elseif ($slot.FilePath) { [IO.Path]::GetFileName($slot.FilePath) }
            elseif ($slot.EpisodeId) { "ep$($slot.EpisodeId)/$($slot.Part)" }
            else { "$($slot.Bvid)/$($slot.Part)" }
        })
        $actual.Count -eq $Expected.Count -and ($actual -join '|') -eq ($Expected -join '|')
    } "$Role persisted table $($Expected -join ', ')"
}

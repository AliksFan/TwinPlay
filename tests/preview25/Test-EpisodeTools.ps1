param(
    [Parameter(Mandatory)][string]$SessionFile,
    [ValidateSet('All','Prepare','Copy','Gestures','Permission')][string]$Stage = 'All',
    [string]$BaselineRoot = (Join-Path $PSScriptRoot '../..'),
    [string]$SampleDirectory
)

. (Join-Path $PSScriptRoot '../preview24/AcceptanceUi.ps1') -SessionFile $SessionFile -BaselineRoot $BaselineRoot
. (Join-Path $PSScriptRoot 'Capture-Preview25.ps1')
if (!$SampleDirectory) { $SampleDirectory = Join-Path $BaselineRoot 'evidence/preview19-player-controls/fixtures' }
$clip1 = (Get-Item -LiteralPath (Join-Path $SampleDirectory 'Episode01.mp4')).FullName
$clip2 = (Get-Item -LiteralPath (Join-Path $SampleDirectory 'Episode02.mp4')).FullName
$bv = 'https://www.bilibili.com/video/BV1Kb411W75N/?p=2'
$ep = 'https://www.bilibili.com/bangumi/play/ep36425'
$names = @{host='甲 · 分集验收'; guest='乙 · 分集验收'}
$listItems = [Windows.Automation.PropertyCondition]::new($uia::ControlTypeProperty, [Windows.Automation.ControlType]::ListItem)
$selectList = [Windows.Automation.SelectionPattern]::Pattern

Add-Type -TypeDefinition @"
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
public static class EpisodeDesktopInput
{
    [StructLayout(LayoutKind.Sequential)]
    struct Mouse { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)]
    struct Key { public ushort Code, Scan; public uint Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Explicit)]
    struct Data
    {
        [FieldOffset(0)] public Mouse Mouse;
        [FieldOffset(0)] public Key Key;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Input { public uint Type; public Data Data; }
    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint count, Input[] input, int size);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    static void Submit(Input input)
    {
        if (SendInput(1, new [] { input }, Marshal.SizeOf(typeof(Input))) != 1)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SendInput failed");
    }
    public static void Move(int x, int y)
    {
        int width = GetSystemMetrics(78);
        int height = GetSystemMetrics(79);
        int left = GetSystemMetrics(76);
        int top = GetSystemMetrics(77);
        if (x < left || x >= left + width || y < top || y >= top + height)
            throw new ArgumentOutOfRangeException("Screen coordinates");
        var input = new Input();
        input.Data.Mouse.X = (int)(((x - left) * 65536L + width - 1) / width);
        input.Data.Mouse.Y = (int)(((y - top) * 65536L + height - 1) / height);
        input.Data.Mouse.Flags = 0xC001;
        Submit(input);
    }
    public static void Button(bool right, bool up)
    {
        var input = new Input();
        input.Data.Mouse.Flags = right ? (up ? 0x10u : 0x8u) : (up ? 0x4u : 0x2u);
        Submit(input);
    }
    public static void VirtualKey(ushort code, bool up)
    {
        var input = new Input { Type = 1 };
        input.Data.Key.Code = code;
        input.Data.Key.Flags = (code == 0x2e ? 1u : 0u) | (up ? 2u : 0u);
        Submit(input);
    }
}
"@

function Assert([bool]$Passed, [string]$Message) { if (!$Passed) { throw $Message } }
function AssertForeground([string]$Role) {
    Assert ((WindowPid ([TwinPlayAcceptanceWindow]::GetForegroundWindow())) -eq $session.processes.$Role.id) "$Role lost the foreground"
}
function Point($Element, [double]$X = .5, [double]$Y = .5) {
    $bounds = $Element.Current.BoundingRectangle
    Assert (Visible $Element) 'Input target is offscreen'
    [int[]]@([math]::Floor($bounds.Left + $bounds.Width * $X), [math]::Floor($bounds.Top + $bounds.Height * $Y))
}
function MouseGesture([string]$Role, [int[]]$From, [int[]]$To, [switch]$Right, [switch]$Shift,
                      [string]$HoldScreenshot) {
    AssertForeground $Role
    CheckHit $Role $From[0] $From[1]
    if ($To) { CheckHit $Role $To[0] $To[1] }
    [EpisodeDesktopInput]::Move($From[0], $From[1])
    Start-Sleep -Milliseconds 70
    CheckHit $Role $From[0] $From[1]
    AssertForeground $Role
    if ($Shift) { [EpisodeDesktopInput]::VirtualKey(0x10, $false) }
    try {
        [EpisodeDesktopInput]::Button($Right, $false)
        try {
            if ($To) {
                foreach ($step in 1..8) {
                    [EpisodeDesktopInput]::Move(
                        [int]($From[0] + ($To[0] - $From[0]) * $step / 8),
                        [int]($From[1] + ($To[1] - $From[1]) * $step / 8))
                    Start-Sleep -Milliseconds 35
                }
            }
            if ($HoldScreenshot) {
                AssertForeground $Role
                Desktop $Role $HoldScreenshot
            }
        } finally { [EpisodeDesktopInput]::Button($Right, $true) }
    } finally { if ($Shift) { [EpisodeDesktopInput]::VirtualKey(0x10, $true) } }
    Start-Sleep -Milliseconds 105
}
function Press([string]$Role, [int]$Key) {
    AssertForeground $Role
    [EpisodeDesktopInput]::VirtualKey($Key, $false)
    [EpisodeDesktopInput]::VirtualKey($Key, $true)
    Start-Sleep -Milliseconds 110
}
function ClickElement([string]$Role, $Element) {
    Assert $Element.Current.IsEnabled "Disabled control $($Element.Current.Name)"
    MouseGesture $Role (Point $Element)
}
function Tool([string]$Role, [string]$Id) {
    Activate $Role
    if (!(Present $Role $Id)) { MovePointer $Role }
    ClickElement $Role (Until { Present $Role $Id } "$Role $Id")
}
function OpenPanel([string]$Role, [string]$Button, [string]$Content) {
    Activate $Role
    if (!(Present $Role $Content)) { Tool $Role $Button }
    $null = Until { Present $Role $Content } "$Role $Content"
}
function CloseSidebar([string]$Role) {
    if (Present $Role CloseSidebar) { Tool $Role CloseSidebar }
}
function OpenEpisodes([string]$Role) { OpenPanel $Role ShowEpisodes EpisodeList }
function Rows([string]$Role) { (Present $Role EpisodeList).FindAll($desc, $listItems) }
function RowNumber($Row) {
    if ($Row.Current.Name -notmatch '^第 (\d+) 格，') { throw "Unexpected row name $($Row.Current.Name)" }
    [int]$Matches[1]
}
function Row([string]$Role, [int]$Number) {
    Until { Rows $Role | Where-Object { (RowNumber $_) -eq $Number } | Select-Object -First 1 } "$Role slot $Number"
}
function Order([string]$Role) { Rows $Role | ForEach-Object { $_.Current.Name } }
function MatchOrder([string]$Role, [string[]]$Patterns) {
    $null = Until {
        $actual = @(Order $Role)
        if ($actual.Count -ne $Patterns.Count) { return $false }
        foreach ($index in 0..($actual.Count-1)) {
            if ($actual[$index] -notlike "第 $($index+1) 格，$($Patterns[$index])*") { return $false }
        }
        $true
    } "$Role order [$($Patterns -join ', ')]"
}
function SelectRow([string]$Role, [int]$Number, [switch]$Shift) {
    OpenEpisodes $Role
    MouseGesture $Role (Point (Row $Role $Number)) -Shift:$Shift
}
function SelectionIs([string]$Role, [int[]]$Numbers) {
    $null = Until {
        $got = (Present $Role EpisodeList).GetCurrentPattern($selectList).Current.GetSelection() |
            ForEach-Object { RowNumber $_ } | Sort-Object
        ($got -join ',') -eq ($Numbers -join ',')
    } "$Role selection [$($Numbers -join ',')]"
}
function PopupItem([string]$Role, [string]$Id) {
    $type = [Windows.Automation.ControlType]::MenuItem
    foreach ($root in SameProcessWindows $Role) {
        $item = Control $root $Id
        if ((Visible $item) -and $item.Current.ControlType -eq $type) { return $item }
    }
}
function ObserveMenu([string]$Role, [int]$Number) {
    OpenEpisodes $Role
    MouseGesture $Role (Point (Row $Role $Number)) -Right
    $null = Until { PopupItem $Role SwitchEpisode } "$Role slot menu"
}
function MenuAction([string]$Role, [int]$Number, [string]$Id) {
    ObserveMenu $Role $Number
    if ($Id -eq 'ReplaceEpisodeLocal') {
        $parent = Until { PopupItem $Role ReplaceEpisode } 'replacement submenu'
        ClickElement $Role $parent
    }
    ClickElement $Role (Until { PopupItem $Role $Id } "$Role $Id")
}
function Current([string]$Role, [int]$Number) {
    $null = Until { (Widget $Role EpisodeName).Current.HelpText -eq "第 $Number 集" } "$Role playing slot $Number" 18
}
function ReadLog([string]$Role, [string]$Pattern) {
    $file = Get-ChildItem -LiteralPath $session.logDirectory -Filter "*-$($session.processes.$Role.id).log" | Select-Object -First 1
    if ($file) { Select-String -LiteralPath $file.FullName -Pattern $Pattern | ForEach-Object Line }
}
function Decoded([string]$Role, [string]$Pattern) {
    $null = Until { ReadLog $Role $Pattern } "$Role decoder $Pattern" 55
}
function AtPosition([string]$Role, [double]$Seconds) {
    $null = Until { [math]::Abs((Position $Role) - $Seconds) -lt 1.0 } "$Role paused at $Seconds" 28
}
function BiliPicker([string]$Role) {
    $windows=@((WindowFor $Role).FindAll($desc,[Windows.Automation.PropertyCondition]::new(
        $uia::ControlTypeProperty,[Windows.Automation.ControlType]::Window))) + @(SameProcessWindows $Role)
    $windows | Where-Object { $_ -and $_.Current.Name -eq '打开 B 站视频' -and (Control $_ VideoUrl) } | Select-Object -First 1
}
function Bili([string]$Role, [string]$Url, [string]$Ready, [string]$Finish) {
    $dialog = Until { BiliPicker $Role } "$Role B 站 picker" 20
    (Control $dialog VideoUrl).GetCurrentPattern($value).SetValue($Url)
    ClickElement $Role (Control $dialog LoadBilibili)
    try {
        $null = Until { (Control $dialog BiliFeedback).Current.Name -eq $Ready } "$Role $Ready" 55
    } catch {
        Record 'Bilibili picker status at failure' @{role=$Role; url=$Url; status=(Control $dialog BiliFeedback).Current.Name}
        throw
    }
    ClickElement $Role (Control $dialog $Finish)
    $null = Until { !(BiliPicker $Role) } "$Role picker closed"
}
function ReplaceLocal([string]$Role, [int]$Number, [string]$Path) {
    MenuAction $Role $Number ReplaceEpisodeLocal
    FileDialog $Role "为第 $Number 集选择本地视频" $Path
}
function JoinRoom([string]$Role) {
    OpenPanel $Role ShowMembers Submit
    $mode = if ($Role -eq 'host') { 'HostMode' } else { 'JoinMode' }
    (Present $Role $mode).GetCurrentPattern($selection).Select()
    (Present $Role Nickname).GetCurrentPattern($value).SetValue($names[$Role])
    if ($Role -eq 'guest') { (Present $Role HostAddress).GetCurrentPattern($value).SetValue($session.address) }
    Tool $Role Submit
    $null = Until { Present $Role ExitRoom } "$Role joined" 18
    CloseSidebar $Role
}
function ClickMember([string]$Role, [string]$Id, [string]$Label) {
    OpenPanel $Role ShowMembers ExitRoom
    $filter = [Windows.Automation.PropertyCondition]::new($uia::AutomationIdProperty, $Id)
    $button = Until { (ChromeFor $Role).FindAll($desc, $filter) |
        Where-Object { $_.Current.Name -eq $Label -and (Visible $_) } | Select-Object -First 1 } "$Role $Label"
    ClickElement $Role $button
}

function Prepare {
    foreach ($role in 'host','guest') {
        $null = ProcessFor $role
        $null = Until { Present $role ChooseMissingVideo } "$role initially empty"
    }
    OpenEpisodes host
    foreach ($control in 'OpenBilibili', 'ImportFiles') {
        Assert ((Present host $control).Current.Name.Length -gt 0) "$control has no accessible name"
    }
    Tool host ImportFiles
    FileDialog host '批量选入视频（替换本机分集表）' ('"{0}" "{1}"' -f $clip2, $clip1)
    MatchOrder host @('Episode01.mp4','Episode02.mp4')
    Decoded host 'PLAYER_OPENED slot=1 '
    MenuAction host 2 AddEpisodeGap
    SelectRow host 1
    Tool host OpenBilibili
    Bili host $bv 'P2 已就绪' UseBiliPart
    Decoded host 'BILI_PLAYER_OPENED slot=1 .*bv=BV1Kb411W75N p=2 '
    Tool host OpenBilibili
    Bili host $ep '第 5 集 已就绪' AddBiliCurrent
    MenuAction host 4 AddEpisodeGap
    ReplaceLocal host 5 $clip1
    MatchOrder host @('B 站 · P2','Episode02.mp4','空位','B 站番剧 · 第 5 集','Episode01.mp4')
    Desktop host mixed-donor
    CloseSidebar host

    Tool guest ChooseMissingVideo
    FileDialog guest '为第 1 集选择本地视频' $clip2
    Decoded guest 'PLAYER_OPENED slot=1 '
    Activate host
    MovePointer host
    (Until { Present host SeekVideo } 'host seek slider').GetCurrentPattern($range).SetValue(7)
    AtPosition host 7
    JoinRoom host
    JoinRoom guest
    $null = Until { (Widget host ShowMembers).Current.Name -eq '房间成员，2 人' } 'both participants in room'
    AtPosition host 7
    AtPosition guest 7
    Record 'fixture prepared through native batch, Bilibili picker, context and central donor/guest entry' @{
        host=(Position host); guest=(Position guest); donorBv=@(ReadLog host 'BILI_PLAYER_OPENED slot=1')
    }
}

function CopyPlaylist {
    OpenEpisodes guest
    MatchOrder guest @('Episode02.mp4','空位','空位','空位','空位')
    $before = @(ReadLog guest PLAYLIST_COPIED).Count
    ClickMember guest MemberCopyPlaylist "同步分集表 · $($names.host)"
    $null = Until { @(ReadLog guest 'PLAYLIST_COPIED length=5 currentSlot=1').Count -gt $before } 'guest copy of five slots'
    CloseSidebar guest
    Decoded guest 'BILI_PLAYER_OPENED slot=1 .*bv=BV1Kb411W75N p=2 '
    AtPosition guest 7
    OpenEpisodes guest
    MatchOrder guest @('B 站 · P2 · BV1Kb411W75N','空位','空位','B 站番剧 · 第 5 集 · ep36425','空位')
    Desktop guest copied-five-source-positions
    Record 'following guest copied exact BV P2 and ep36425, local donor sources kept as gaps' @{
        slots=@(Order guest); host=(Position host); guest=(Position guest)
        copied=@(ReadLog guest PLAYLIST_COPIED)
    }
}

function Gestures {
    ReplaceLocal guest 2 $clip1
    ReplaceLocal guest 3 $clip2
    ReplaceLocal guest 5 $clip2
    $initial = @('B 站 · P2','Episode01.mp4','Episode02.mp4','B 站番剧 · 第 5 集','Episode02.mp4')
    MatchOrder guest $initial
    SelectRow guest 1
    SelectionIs guest @(1)
    SelectRow guest 4 -Shift
    SelectionIs guest @(1,4)
    SelectRow guest 5 -Shift
    SelectionIs guest @(1,4,5)
    Desktop guest shift-additive
    Current guest 1
    Current host 1

    MouseGesture guest (Point (Row guest 2) .29 .46) (Point (Row guest 3) .73 .55) -Right -HoldScreenshot 'box-during-right-drag'
    SelectionIs guest @(2,3)
    Assert (!(PopupItem guest SwitchEpisode)) 'right drag opened a menu'
    MouseGesture guest (Point (Row guest 4) .29 .46) (Point (Row guest 5) .73 .55) -Right -Shift
    SelectionIs guest @(2,3,4,5)
    Assert (!(PopupItem guest SwitchEpisode)) 'Shift right drag opened a menu'
    Desktop guest right-box-additive

    ObserveMenu guest 5
    SelectionIs guest @(2,3,4,5)
    Assert (!(PopupItem guest SwitchEpisode).Current.IsEnabled) 'multi-selection allowed a room switch'
    Assert (!(PopupItem guest ReplaceEpisode).Current.IsEnabled) 'multi-selection allowed a replacement'
    Desktop guest multi-context
    Press guest 0x1b
    OpenEpisodes guest

    $at = Point (Row guest 2)
    MouseGesture guest $at @(($at[0] + 1), $at[1])
    SelectionIs guest @(2)
    MatchOrder guest $initial

    # Focus the navigation control while leaving the selection intact, then test Delete.
    (Present guest ShowEpisodes).SetFocus()
    Press guest 0x2e
    MatchOrder guest $initial

    MouseGesture guest (Point (Row guest 5)) (Point (Row guest 4) .5 .17)
    SelectionIs guest @(4)
    MatchOrder guest @('B 站 · P2','Episode01.mp4','Episode02.mp4','Episode02.mp4','B 站番剧 · 第 5 集')
    SelectRow guest 2
    SelectRow guest 5 -Shift
    SelectionIs guest @(2,5)
    MouseGesture guest (Point (Row guest 2)) (Point (Row guest 5) .5 .80) -HoldScreenshot 'selected-drag-drop-line'
    SelectionIs guest @(4,5)
    MatchOrder guest @('B 站 · P2','Episode02.mp4','Episode02.mp4','Episode01.mp4','B 站番剧 · 第 5 集')

    SelectRow guest 2
    SelectRow guest 3 -Shift
    SelectionIs guest @(2,3)
    Assert ((Row guest 3).Current.HasKeyboardFocus) 'Delete test row lacks keyboard focus'
    Press guest 0x2e
    MatchOrder guest @('B 站 · P2','空位','空位','Episode01.mp4','B 站番剧 · 第 5 集')
    Desktop guest delete-preserves-slots
    Current host 1
    Current guest 1
    AtPosition host 7
    AtPosition guest 7
    Record 'native Shift clicks, box selection, click threshold, single/selected drag, Delete and uninterrupted room position' @{
        guestRows=@(Order guest); host=(Position host); guest=(Position guest)
    }
}

function Permission {
    SelectRow guest 5
    ObserveMenu guest 5
    Assert (!(PopupItem guest MoveEpisodeDown).Current.IsEnabled) 'last row can move down'
    Assert (!(PopupItem guest SwitchEpisode).Current.IsEnabled) 'following guest can switch room slot'
    Assert ((PopupItem guest ReplaceEpisode).Current.IsEnabled) 'following guest cannot edit own sources'
    Desktop guest following-switch-disabled
    Press guest 0x1b
    Current host 1
    Current guest 1
    ClickMember host MemberPermission "授予控制 · $($names.guest)"
    CloseSidebar host
    $null = Until { (Widget guest SeekVideo).Current.IsEnabled } 'guest received control'

    SelectRow guest 5
    AtPosition host 7
    Current host 1
    Current guest 1
    $switchBefore = @(ReadLog host '^.*HOST_PLAYBACK .* SwitchEpisode ').Count
    Assert ($switchBefore -eq 0) 'a local edit emitted a room episode switch'
    MenuAction guest 5 SwitchEpisode
    Current host 5
    Current guest 5
    Decoded host 'PLAYER_OPENED slot=5 '
    Decoded guest 'BILI_PLAYER_OPENED slot=5 .*source=ep36425'
    CloseSidebar guest
    Desktop guest switched-official-episode
    Desktop host switched-local-episode
    $switches = @(ReadLog host '^.*HOST_PLAYBACK .* SwitchEpisode ')
    Assert ($switches.Count -eq 1) 'confirmed action did not yield exactly one room episode switch'
    Record 'only confirmed authorized menu action switched both participants to slot 5' @{
        room=$switches; host=@(ReadLog host 'PLAYER_OPENED slot=5 '); guest=@(ReadLog guest 'BILI_PLAYER_OPENED slot=5 ')
    }

    ClickMember host MemberPermission "收回控制 · $($names.guest)"
    $null = Until { !(Widget guest SeekVideo).Current.IsEnabled } 'guest follows again'
    OpenEpisodes guest
    SelectRow guest 5
    Press guest 0x2e
    MatchOrder guest @('B 站 · P2','空位','空位','Episode01.mp4','空位')
    CloseSidebar guest
    $null = Until { Present guest ChooseMissingVideo } 'guest current local slot shows missing'
    Current host 5
    Current guest 5
    OpenPanel host ShowMembers ExitRoom
    $memberSource = [Windows.Automation.PropertyCondition]::new($uia::AutomationIdProperty, 'MemberSource')
    $roster = Until {
        $labels = @((ChromeFor host).FindAll($desc, $memberSource) | ForEach-Object { $_.Current.Name })
        if (($labels -join '|') -eq '本地|缺片') { $labels }
    } 'host roster sees guest source become missing'
    Desktop host guest-missing-roster
    Record 'clearing the current source on a following guest published missing without switching rooms' @{
        roster=$roster; guest=@(ReadLog guest 'PLAYER_EPISODE_MISSING slot=5')
    }
}

try {
    if ($session.version -ne '0.1.0-preview.25') { throw "Expected the packaged preview.25 session" }
    if ($session.processes.host.id -eq $session.processes.guest.id -or
        $session.processes.host.profile -eq $session.processes.guest.profile) { throw 'Expected independent host/guest processes and profiles' }
    foreach ($role in 'host','guest') {
        Assert ($session.processes.$role.id -notin @($session.existingProcessIds)) "$Role was already running before the test launch"
    }
    PlaceTestPair
    foreach ($step in 'Prepare','Copy','Gestures','Permission') {
        if ($Stage -ne 'All' -and $Stage -ne $step) { continue }
        $command = if ($step -eq 'Copy') { 'CopyPlaylist' } else { $step }
        & $command
        Record 'episode tools stage passed' @{stage=$step}
    }
} catch {
    Record 'episode tools stage failed' @{stage=$step; error=$_.Exception.Message; trace=$_.ScriptStackTrace}
    throw
}

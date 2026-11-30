param(
    [Parameter(Mandatory)][string]$SessionFile,
    [Parameter(Mandatory)][ValidateSet('BV','Bangumi')][string]$Source,
    [string]$BaselineRoot = (Join-Path $PSScriptRoot '../..')
)
. (Join-Path $PSScriptRoot 'AcceptanceUi.ps1') -SessionFile $SessionFile -BaselineRoot $BaselineRoot

function Check([bool]$Passed,[string]$Message) { if (!$Passed) { throw $Message } }
function Enabled([string]$Role,[string]$Id) {
    $item = Widget $Role $Id
    if ($item -and $item.Current.IsEnabled) { $item }
}
function OpenDanmaku([string]$Role) {
    Activate $Role
    MovePointer $Role
    if (!(Present $Role DanmakuToggle)) {
        if (!(Present $Role Danmaku)) { ClickWidget $Role ShowMore }
        ClickWidget $Role Danmaku
    }
    $null = Until { Enabled $Role DanmakuToggle } "$Role native danmaku ready"
}
function CloseDanmaku([string]$Role) {
    ClickWidget $Role CloseDanmaku
    ClickWidget $Role CloseMore
    $null = Until { !(Present $Role DanmakuToggle) } "$Role danmaku panel closed"
}
function SwitchLabel([string]$Role) { (Widget $Role DanmakuToggle).Current.Name }
function SetVisible([string]$Role,[bool]$Wanted) {
    $label = if ($Wanted) {'显示弹幕：开'} else {'显示弹幕：关'}
    if ((SwitchLabel $Role) -ne $label) { ClickWidget $Role DanmakuToggle }
    $null = Until { (SwitchLabel $Role) -eq $label } "$Role $label"
    Start-Sleep -Milliseconds 550
    Check ((SwitchLabel $Role) -eq $label) "$Role official visibility was not retained"
}
function SetCheck([string]$Role,[string]$Id,[bool]$On) {
    $state = if ($On) {'On'} else {'Off'}
    $item = Until { Enabled $Role "Danmaku_$Id" } "$Role $Id available"
    $toggle = $item.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if ($toggle.Current.ToggleState -ne $state) { $toggle.Toggle() }
    Start-Sleep -Milliseconds 520
    Check ($toggle.Current.ToggleState -eq $state) "$Role $Id readback differs from $state"
    $toggle.Current.ToggleState.ToString()
}
function SetSlider([string]$Role,[string]$Id,[double]$Value) {
    $slider = (Until { Enabled $Role "Danmaku_$Id" } "$Role $Id available").GetCurrentPattern($range)
    $slider.SetValue($Value)
    Start-Sleep -Milliseconds 530
    Check ([Math]::Abs($slider.Current.Value-$Value) -le 3) "$Role $Id readback differs from $Value"
    $slider.Current.Value
}
function Photo([string]$Role,[string]$Suffix) {
    Capture $Role $Suffix
}
function SeekBoth([double]$Seconds) {
    Activate host
    MovePointer host
    (Until { Present host SeekVideo } 'host seek bar').GetCurrentPattern($range).SetValue($Seconds)
    PairAt $Seconds .55
}
function PairPhoto([double]$Seconds,[string]$Suffix) {
    SeekBoth ($Seconds-3)
    SeekBoth $Seconds
    Photo host $Suffix
    Photo guest $Suffix
    $null = RecordPair $Suffix
}
function OfficialPage([string]$Id,[string]$Suffix) {
    ClickWidget host "Danmaku_$Id"
    $null = Until { Present host ReturnFromWeb } "official $Id entry"
    Start-Sleep -Milliseconds 750
    Photo host $Suffix
    ClickWidget host ReturnFromWeb
    $null = Until { !(Present host ReturnFromWeb) } "official $Id return"
    OpenDanmaku host
}
function Availability([string]$Role) {
    $null = Until { Enabled $Role Danmaku_opacity } "$Role official display settings ready"
    $result = [ordered]@{}
    foreach ($id in 'scroll','fixed','color','special','area','opacity','size','speed','scale','subtitles','shield','keywords','sync','advanced') {
        $result[$id] = [bool](Enabled $Role "Danmaku_$id")
    }
    $result
}

try {
    if ($Source -eq 'BV') {
        $at = 12.4
        foreach ($role in 'host','guest') {
            OpenDanmaku $role
            SetVisible $role $true
            foreach ($id in 'scroll','fixed','color','special') { $null = SetCheck $role $id $false }
            $null = SetSlider $role area 100
            $null = SetSlider $role size 50
            $null = SetSlider $role opacity 90
            Check (!(Enabled $role Danmaku_sync)) "$Role anonymous account sync should be unavailable"
            CloseDanmaku $role
        }
        PairPhoto $at 'danmaku-bv-baseline'

        OpenDanmaku host
        $filtered = SetCheck host scroll $true
        Photo host 'danmaku-native-filter'
        CloseDanmaku host
        PairPhoto $at 'danmaku-bv-scroll-filtered'
        OpenDanmaku guest
        $guestScroll = (Enabled guest Danmaku_scroll).GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState
        Check ($guestScroll -eq 'Off') 'guest scroll filter changed with host'
        $guestOpacity = (Enabled guest Danmaku_opacity).GetCurrentPattern($range).Current.Value
        CloseDanmaku guest

        OpenDanmaku host
        $settings = [ordered]@{scroll=(SetCheck host scroll $false)}
        foreach ($entry in @(@('opacity',5),@('size',85),@('speed',75),@('area',25))) {
            $settings[$entry[0]] = SetSlider host $entry[0] $entry[1]
        }
        foreach ($entry in @(@('fixed',$true),@('color',$true),@('special',$true),
                @('scale',$false),@('subtitles',$true),@('shield',$false))) {
            $settings[$entry[0]] = SetCheck host $entry[0] $entry[1]
        }
        Photo host 'danmaku-native-display'
        CloseDanmaku host
        PairPhoto $at 'danmaku-bv-display-changed'
        OpenDanmaku host
        OfficialPage advanced 'danmaku-official-advanced'
        $opacityAfter = (Until { Enabled host Danmaku_opacity } 'opacity after returning from official page').
            GetCurrentPattern($range).Current.Value
        Check ($opacityAfter -le 8) 'native opacity reverted on official page return'
        OfficialPage keywords 'danmaku-official-keywords'
        SetVisible host $false
        CloseDanmaku host
        PairPhoto $at 'danmaku-bv-host-off'
        OpenDanmaku guest
        Check ((SwitchLabel guest) -eq '显示弹幕：开') 'guest visibility changed with host'
        CloseDanmaku guest
        Record 'native BV settings, official return and separate viewer state' @{
            filteredHost=$filtered; filterGuest=$guestScroll.ToString(); host=$settings; guestOpacity=$guestOpacity;
            afterOfficialOpacity=$opacityAfter; hostVisible=$false; guestVisible=$true
        }
    } else {
        OpenDanmaku host
        $hostOptions = Availability host
        Check ((SwitchLabel host) -eq '显示弹幕：关') 'host visibility did not survive switching from P2 to episode five'
        SetVisible host $true
        CloseDanmaku host
        OpenDanmaku guest
        $guestOptions = Availability guest
        Check ((SwitchLabel guest) -eq '显示弹幕：开') 'guest visibility changed after switching to episode five'
        SetVisible guest $false
        CloseDanmaku guest
        PairPhoto 85 'danmaku-bangumi-guest-off'
        OpenDanmaku host
        Check ((SwitchLabel host) -eq '显示弹幕：开') 'host visibility changed with guest in Bangumi'
        CloseDanmaku host
        OpenDanmaku guest
        SetVisible guest $true
        CloseDanmaku guest
        PairPhoto 85 'danmaku-bangumi-both-on'
        Record 'Bangumi visibility and control availability after switching' @{host=$hostOptions;guest=$guestOptions}
    }
} catch {
    Record 'danmaku stage failed' @{source=$Source;error=$_.Exception.Message;line=$_.ScriptStackTrace}
    throw
}

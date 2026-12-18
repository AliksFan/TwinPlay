param([Parameter(Mandatory)][string]$App)
$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Get-Item -LiteralPath $App).FullName)
$parse = $assembly.GetType('TwinPlay.RoomInvitation', $true).GetMethod('FindCodes')
$cases = @(
    @{ text='00123456'; expected='00123456' },
    @{ text='00 12-34 56'; expected='00123456' },
    @{ text='房间号：1234－5678，晚上见'; expected='12345678' },
    @{ text='Join me with room code: 1234 5678'; expected='12345678' },
    @{ text='房号：12345678 / 备用房间号 87654321'; expected='12345678,87654321' },
    @{ text='12345678 87654321'; expected='12345678,87654321' },
    @{ text='房间号 1234 5678、12345678'; expected='12345678' },
    @{ text='1234567'; expected='' },
    @{ text='123456789'; expected='' },
    @{ text='12345678-9'; expected='' },
    @{ text='无关订单编号 12345678'; expected='' },
    @{ text='https://example.invalid/order/12345678'; expected='' },
    @{ text='房间号 123456789'; expected='' },
    @{ text='来 TwinPlay 放映厅一起看 00123456 或 87654321，备用 00123456。'; expected='00123456,87654321' },
    @{ text='Join our room on Friday: 00123456 or 87654321'; expected='00123456,87654321' },
    @{ text='一起看 2026-12-15，号码 123456789012 和 A12345678Z，房号 00112233'; expected='00112233' },
    @{ text='2026-12-15'; expected='' },
    @{ text='一起看，日期 20261215'; expected='' },
    @{ text='一起看，地址 https://example.invalid/order/12345678'; expected='' },
    @{ text='Room code: 20261215'; expected='20261215' },
    @{ text='房间号 12345678-9'; expected='' }
)
foreach ($case in $cases) {
    $result = $parse.Invoke($null, @([string]$case.text)) -join ','
    if ($result -cne $case.expected) { throw "Unexpected invitation parse for [$($case.text)]: [$result]" }
}
"$($cases.Count) invitation cases passed."

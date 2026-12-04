# TwinPlay 0.2.0 房间号复验

## 命令行探针

在 Windows PowerShell 中从仓库根目录运行。目录和 TLS 探针需要 Python 3.10+ 和 OpenSSL，必要时传入 `-Python` 和 `-OpenSsl`。探针只连接本机回环，使用临时证书、房间和数据库。

~~~powershell
& ./Build.ps1
$app = './dist/TwinPlay-0.2.0'
& ./tests/relay31/Run-RoomCodeProbe.ps1 -OutputDirectory './dist/check-directory'
& ./tests/room31-client/Run-DirectRouteProbe.ps1 -PackageDirectory $app -OutputDirectory './dist/check-route'
& ./tests/relay30/Run-TransportProbe.ps1 -PackageDirectory $app -OutputDirectory './dist/check-relay'
~~~

目录探针覆盖查号、恢复、撤销、限流、碰撞和目录关闭后的兼容性。直连探针覆盖候选校验、房间身份、TLS 超时与取消。TLS 中转探针覆盖双向传输、重登记与多房间隔离。[中转测试细节](../../relay/README.md)

## 隔离界面复验

用 Windows PowerShell 5.1 在交互式 Windows 会话运行，准备可用的 VLC x64、Python 3.10+、OpenSSL，以及支持 `drawtext` 的 FFmpeg。选用新的输出目录。用以下命令生成合成片源，或把 `FixtureDirectory` 设为已有的同名测试片源目录。下载的完整便携包可作为 `$app`，也可以使用构建目录并通过 `-VlcDirectory` 指定 VLC。

~~~powershell
& ./tests/preview28/New-Preview28Fixtures.ps1 -OutputDirectory './dist/test-fixtures'
$app = './dist/TwinPlay-0.2.0'
$exe = Get-Item -LiteralPath (Join-Path $app 'TwinPlay.exe')
$manifest = Join-Path $exe.DirectoryName 'local-test-manifest.json'
@{
    version = '0.2.0'
    protocol = 10
    executable = @{ path = $exe.FullName; sha256 = (Get-FileHash -LiteralPath $exe.FullName).Hash }
} | ConvertTo-Json | Set-Content -LiteralPath $manifest -Encoding UTF8
$python = (Get-Command python.exe -CommandType Application).Source
$openssl = (Get-Command openssl.exe -CommandType Application).Source
& ./tests/preview30/Invoke-RelayAcceptance.ps1 -Case RoomCodeLocal -PackageManifest $manifest `
    -OutputDirectory './dist/check-ui' -FixtureDirectory './dist/test-fixtures' -Python $python -OpenSsl $openssl
~~~

`RoomCodeLocal` 启动独立房主与客机，覆盖首次导入、短线重连、权限和查号服务中断。可改用 `-Case RoomCodeEcsFirst` 核对先经云中转入房、直连切换和继续中转。也可用 `-Case RoomCodeBilibili` 并另选输出目录，复验匿名 B 站播放，需安装 WebView2 Evergreen Runtime 并能访问测试投稿。

## 两台实体电脑的 Radmin 或云中转复验

两台电脑准备同版程序、各自的测试清单和合成片源。在独立应用目录中放入同一个可信中转服务的配置，填写实际主机和端口。共享一个新的、仅测试双方可访问的空目录，用来传输房间号及测试结果。分别在两台电脑的 Windows PowerShell 中设置下面的变量。其中 `TP31_FILE_SIGNAL` 可填各自访问同一目录的路径，`TP31_EXPECTED_GUEST` 填客机的 `hostname`，两个端口变量均填写房主实际使用的直连测试端口。

~~~powershell
$env:TP31_FILE_SIGNAL = '<本机访问共享测试目录的路径>'
$env:TP31_EXPECTED_GUEST = '<客机计算机名>'
$env:TP31_DIRECT_PORT = '49383'
$env:TWINPLAY_ROOM_PORT = $env:TP31_DIRECT_PORT
# 可选，将客机的 TP31_EXPECTED_PATH 设为 Radmin 或 Relay。
$test = @{
    PackageManifest = $manifest
    FixtureDirectory = './dist/test-fixtures'
    ScenarioScript = './tests/room-code/Test-WanRoom.ps1'
    ExpectedVersion = '0.2.0'
    Network = 'RoomCode'
    TimeoutSeconds = 420
}
# 在房主电脑运行
& ./tests/preview28/Invoke-IsolatedPreview28.ps1 @test -Case WanHost -Roles host -OutputDirectory './dist/check-wan-host'
# 在客机电脑同时运行
& ./tests/preview28/Invoke-IsolatedPreview28.ps1 @test -Case WanGuest -Roles guest -OutputDirectory './dist/check-wan-guest'
~~~

两边写出暂停读数后，在共享目录创建空的 `finish.txt`，房主会结束房间，客机会核对关房。用例核对进程连接和实际播放读数。复验 LAN 时请另外核对双方业务套接字、物理网卡和网段。

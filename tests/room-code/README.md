# TwinPlay 房间号与本地探针

## v0.3.0 命令行复验

以下命令在 Windows PowerShell 中运行。使用新输出目录。目录和 TLS 探针需要 Python 3.10+ 和 OpenSSL，可传入 `-Python`、`-OpenSsl`。探针使用本机回环、临时证书和空数据库。

~~~powershell
& ./Build.ps1
$app = './dist/TwinPlay-0.3.0'
$exe = Join-Path $app 'TwinPlay.exe'
& ./tests/room-ui/Test-RoomInvitation.ps1 -App $exe
& ./tests/viewing-modes/Invoke-BilibiliShareLinkProbe.ps1 -Candidate $exe -OutputDirectory './dist/check-share'
& ./tests/viewing-modes/Invoke-ShortChannelRotationProbe.ps1 -Candidate $exe -OutputDirectory './dist/check-rotation'
& ./tests/relay31/Run-RoomCodeProbe.ps1 -OutputDirectory './dist/check-directory'
& ./tests/relay30/Run-TransportProbe.ps1 -PackageDirectory $app -OutputDirectory './dist/check-relay'
~~~

邀请和分享链接探针检查解析、歧义与链接边界，省略 `-PublicShortLink` 时分享链接探针使用合成重定向。来源轮换探针覆盖频道顺序、失效和回退。目录和 TLS 探针检查查号、重登记、隔离和传输。[中转测试细节](../../relay/README.md)

## v0.2.0 的隔离界面与实体网络用例

下面保留协议 10 的发布复验入口。运行前请检出 [v0.2.0 源码](https://github.com/AliksFan/TwinPlay/tree/v0.2.0)，并使用 v0.2.0 的程序包。直连命令行探针为 `tests/room31-client/Run-DirectRouteProbe.ps1`。

### 隔离界面复验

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

### 两台实体电脑的 Radmin 或云中转复验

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

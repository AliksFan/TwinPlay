# TwinPlay

TwinPlay 是 Windows 桌面播放器，支持单独观看本地视频和 B 站视频，也能通过房间号和朋友一起观看。房间同步集号、播放状态和进度。本地视频留在各自电脑上。

当前正式版为 `0.2.0`。联机时建议房主和客机均升级到 0.2.0，以使用房间聊天和新的线路状态。

## 下载与运行

从 [GitHub Releases](https://github.com/AliksFan/TwinPlay/releases/tag/v0.2.0) 下载完整便携包 `TwinPlay-0.2.0.zip`，解压到新目录后运行 `TwinPlay.exe`。需要 Windows 10 或 11 x64 和 .NET Framework 4.8。完整包包含 VLC 3.0.24 x64。B 站播放需要 Microsoft Edge WebView2 Evergreen Runtime，账号登录和观看权益由 B 站提供。[WebView2 下载](https://developer.microsoft.com/microsoft-edge/webview2/)

## 使用房间号

1. 房主和客机都要能访问同一个可信的中转服务。自托管时建议将中转一并升级到 0.2.0。先在各自的 `TwinPlay.exe` 同目录保存 `TwinPlay.relay.conf`，填入该服务的主机、端口和所需证书配置。可自建服务或使用可信运营者提供的实例。[配置和部署说明](relay/README.md) · [配置示例](relay/TwinPlay.relay.conf.example)
2. 从「房间」面板选择「创建房间」，将 8 位房间号发给朋友。朋友在同一面板填号并选择「加入房间」。
3. 客机先通过云中转入房，再在后台按同机、局域网、Radmin VPN 和公网直连顺序尝试可用线路。每次入房最多尝试两轮，找到可用直连后仅切换该成员。成员区显示最近确认线路。房主可在成员菜单授予播放控制权，结束房间后房间号失效。
4. 首次加入会载入房主的分集表。客机可以给当前集补自己的片源，用「个人偏移」和「画面对照」校准播放。短暂断线后程序会尝试恢复同一成员、其已有片源和房主当前授予的权限。

5. 房间内按 Enter 发文字消息。消息显示位置、字号和停留时间可调，也可导出当前入房期间收到的聊天记录。

Radmin 直连受 Windows 防火墙拦截时，房主可在程序目录以管理员身份运行 `Enable-RadminHost.ps1`，放行 Radmin 网卡的 TCP `49383`。目录服务临时不可用时，已走直连的成员仍可同步，新成员需要等目录恢复后再入房。

公网直连需要 WebView2 Evergreen Runtime 和支持公网信令的中转服务。可用性取决于双方网络。中转仍能承载房间聊天和播放控制。[0.2.0 冻结记录](docs/0.2.0.md)

## 构建与测试

在 Windows PowerShell 中从仓库根目录运行。脚本下载并校验托管依赖和许可。源码构建可使用系统安装的 VLC 3 x64，也可通过程序旁的 `libvlc/win-x64` 或环境变量 `TWINPLAY_VLC_HOME` 指定 VLC 目录。

~~~powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Build.ps1
.\dist\TwinPlay-0.2.0\TwinPlay.exe
~~~

房间号目录、直连选路、TLS 中转及隔离界面的复验入口见 [房间号测试说明](tests/room-code/README.md)。

## 许可证

TwinPlay 源码采用 MIT 许可证。各第三方依赖适用自己的许可。[MIT 许可证](LICENSE) · [第三方告示](ThirdPartyNotices.txt)

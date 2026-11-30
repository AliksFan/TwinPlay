# TwinPlay

TwinPlay 是 Windows 桌面播放器，支持独自观看本地视频和 B 站视频，也可以在同一个 Radmin VPN 私网内与朋友同步观看。房间同步集号、播放状态和进度，本地视频文件留在各自电脑上。

当前源码版本为 `0.1.0-preview.25`，房间协议为 `8`。房主和客机应使用相同版本。

## 构建与运行

需要 Windows 10 或 11 x64、.NET Framework 4.8 和 Windows PowerShell。构建脚本会下载并校验托管依赖和相应的第三方许可文件。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Build.ps1
.\dist\TwinPlay-0.1.0-preview.25\TwinPlay.exe
```

- 播放本地视频需要 VLC 3 x64。可以使用系统安装的 VLC，也可以把含 `libvlc.dll`、`libvlccore.dll` 和 `plugins` 的 VLC 目录放到程序旁的 `libvlc\win-x64`，或在启动前用 `TWINPLAY_VLC_HOME` 指定目录。[下载 VLC](https://www.videolan.org/vlc/)
- 播放 B 站视频需要 Microsoft Edge WebView2 Evergreen Runtime。登录、清晰度和观看权益由 B 站官方页面提供。[下载 WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)
- 第三方依赖及其许可说明见 [ThirdPartyNotices.txt](ThirdPartyNotices.txt)。

## 使用

- 在「分集」中批量选择本地视频，或添加 B 站投稿及番剧。按住 Shift 可以追加选中分集。可拖动调整集序，按 Delete 清空选中的槽位。
- 联机时，在同一 Radmin VPN 私网内由一人从「房间」开房并复制地址，其他人用该地址加入。房主可向成员授予播放控制权。若房主的 Windows 防火墙阻止连接，可在构建产物目录以管理员身份运行 `Enable-RadminHost.ps1`，放行 Radmin 网卡上的 TCP `49383`。
- 各成员按分集表位置匹配片源。成员行显示当前集来源，可同步对方表中可复用的 B 站条目，并保留本地片源所占的空槽。客机可用「个人偏移」和「画面对照」校准时间差。

## 测试

构建后可从仓库根目录运行分集表协议测试。

```powershell
pwsh -NoProfile -File .\tests\preview24\Test-PlaylistProtocol.ps1 -TwinPlayExe .\dist\TwinPlay-0.1.0-preview.25\TwinPlay.exe
```

桌面验收脚本和环境要求见 [tests/preview24/README.md](tests/preview24/README.md)。

## 许可证

TwinPlay 源码采用 [MIT 许可证](LICENSE)。第三方依赖各自适用其许可，详见 [ThirdPartyNotices.txt](ThirdPartyNotices.txt)。

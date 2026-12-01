# TwinPlay

TwinPlay 是 Windows 桌面播放器，支持独自观看本地视频和 B 站视频，也可以在同一个 Radmin VPN 私网内与朋友同步观看。房间同步集号、播放状态和进度，本地视频文件留在各自电脑上。

当前版本为 `0.1.0-preview.29`，房间协议为 `10`。联机时房主和客机请使用相同版本。

## 下载与运行

从 [GitHub Releases](https://github.com/AliksFan/TwinPlay/releases) 下载 Windows x64 便携 ZIP，完整解压后运行 `TwinPlay.exe`。需要 Windows 10 或 11 x64 和 .NET Framework 4.8。便携包附带 VLC 3.0.24 x64，本地播放无需另装 VLC。B 站播放需要 [Microsoft Edge WebView2 Evergreen Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)。登录、清晰度和观看权益由 B 站官方页面提供。

## 使用

- 「分集」工具栏可打开 B 站导入、批量选本地视频、打开或另存 `.twinplaylist`、恢复历史表、自动整理和清空分集。
- 缺片时可从画面中央填入当前格并继续跟随房间进度，也可按官方顺序将整部投稿或番剧追加到本机表尾。
- 第一次点击扬声器展开本机音量。展开后点击扬声器切换静音和恢复。点击浮窗外或按 Esc 收起。
- 联机时，在同一 Radmin VPN 私网内由一人从「房间」开房并复制地址，其他人用该地址加入。房主可向成员授予播放控制权。若 Windows 防火墙阻止连接，房主可在程序目录以管理员身份运行 `Enable-RadminHost.ps1`，放行 Radmin 网卡上的 TCP `49383`。
- 各成员按分集表位置匹配片源。成员行显示当前集来源。客机可用「个人偏移」和「画面对照」校准时间差。

## 构建与测试

在 Windows PowerShell 中运行以下命令。构建脚本会下载并校验托管依赖和许可文件。源码构建目录的原生 VLC 可使用系统安装的 VLC 3 x64，也可通过程序旁的 `libvlc/win-x64` 或环境变量 `TWINPLAY_VLC_HOME` 指定。

```
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Build.ps1
.\dist\TwinPlay-0.1.0-preview.29\TwinPlay.exe
```

分集数据和房间协议回归见 [preview.28 测试说明](tests/preview28/README.md)。本次验收范围及后续复验见 [preview.29 冻结记录](docs/preview.29.md) 和 [测试说明](tests/preview29/README.md)。

## 许可证

TwinPlay 源码采用 [MIT 许可证](LICENSE)。第三方依赖各自适用其许可，详见 [ThirdPartyNotices.txt](ThirdPartyNotices.txt)。

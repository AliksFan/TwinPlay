# TwinPlay 短视频本机试用版

把整个目录解压到有写入权限的位置。打开 `app/TwinPlay.exe` 可直接试用单人播放。VLC 3.0.24 和 WebView2 SDK 加载器已随包提供。Windows 10 或 11 x64 需要 .NET Framework 4.8 和 WebView2 Evergreen Runtime。

本次修正短视频在途接手。房间选中已经开始预载的同一作品时，播放器继续使用当时的 WebView2 导航与缓冲。确认为失效、失败或超过候选加载期限时，恢复到普通打开流程。

## 本机三人房间

1. 双击 `Start-ViewingTrial.cmd`。启动器用 Python 3 和 OpenSSL 启动本机回环中转，并打开房主、客机和只看成员的三个独立窗口。默认查找 `python.exe` 和 Git for Windows 自带的 OpenSSL。安装位置不同可在 PowerShell 中给 `Start-ViewingTrial.ps1` 传入 `-Python` 和 `-OpenSsl`。
2. 在一个窗口创建短视频房间。另两个窗口输入房间号。房主只给其中一位成员播放控制权。每位成员的播放器设置和平台登录分别保存在 `trial-profiles`，本次房间日志在 `trial-state`。
3. 房主与可控成员各自从「我的来源」选择平台频道。两人轮流按 ↓、PageDown 或点击「下一条」，只看成员观察是否跟播同一作品。
4. 从「观看设置 → 快捷键」进入改键页。短视频「下一条」和放映厅「下一集」各有自己的键位。保存后关闭再启动可复查设置持久化。
5. 在横屏和竖屏作品上分别打开评论和收藏夹，对照打开前后的画面。先从「账号管理」在平台官方页面登录，再由账号本人点赞、发布评论或保存收藏夹。三个窗口关闭后，启动器会停止本机中转。

`build-manifest.json` 记录源码提交、房间协议和随包文件的 SHA-256。Windows 显示的产品版本可能与前一轮试用版相同，可以用 EXE 哈希确认手上的构建。

# 跨两台电脑试用 TwinPlay 三种观看模式

> 本页记录历史试用包。0.3.0 正式包解压后直接运行 TwinPlay.exe。[正式版安装与操作](../../README.md)

1. 在两台电脑各准备一份相同版本的三模式候选包。把 `Start-PublicViewingTrial.cmd` 和 `Start-PublicViewingTrial.ps1` 放在包根目录。应用位于 `app/TwinPlay.exe`，VLC 位于 `app/libvlc/win-x64`。
2. 从已验证的私有分发渠道在两台电脑放置同一份公网中转配置 `app/TwinPlay.relay.conf`。由客户端按现有规则验证 TLS。配置留在各自设备，提交与公开包中都不放这份文件。
3. 在两台电脑各打开一次 `Start-PublicViewingTrial.cmd`。每次运行打开一个 TwinPlay 窗口，使用本包自己的 `public-trial-state`。当前包的窗口关掉后可再次启动。无需 Python 或 OpenSSL。
4. 「家」在房间面板选「放映厅」并创建房间。另一台电脑输入窗口显示的八位房间号。同一房间的成员使用相同中转实例。放映厅本地视频条目需要各端分别选择自己的文件。

三窗口的 `Start-ViewingTrial.ps1` 供同机练习使用，其房间号由本机回环中转签发。跨电脑使用上面的单窗口入口。

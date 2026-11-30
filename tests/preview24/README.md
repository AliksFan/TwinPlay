# 本机复验

从仓库根目录运行 `Build.ps1` 生成当前版本。以下测试脚本使用 PowerShell 7。

- `Test-PlaylistProtocol.ps1 -TwinPlayExe <路径>` 校验完整分集表协议。脚本会创建临时本地文件来验证片源路径的处理，可用 `-LocalVideo` 指定自己的文件。
- `Test-BilibiliAccount.ps1 -TwinPlayExe <路径>` 使用全新的匿名 WebView2 资料目录校验官方登录状态，需要可访问 B 站的网络和 Windows 桌面。

## 桌面验收脚本的输入

完整桌面验收需要交互式 Windows 桌面、Radmin IPv4、WebView2、VLC 和可访问的公开 B 站样本。`-BaselineRoot` 指向包含相应 `evidence` 目录、测试样片和历史包的本地验收基线。历史包校验、UI 自动化和音频验收所用的这些本地资产需要自行准备。

- `Build-Preview24.ps1` 读取 preview.23 的 VLC 和历史校验记录。`../preview25/Build-Preview25.ps1` 通过 `-PriorRelease` 和 `-VlcChecksums` 读取 preview.24 完整目录和对应的 VLC 校验清单。日常构建当前版本请使用根目录的 `Build.ps1`。
- `Start-Acceptance.ps1` 接受构建产生的 `-PackageManifest` 和新的 `-OutputDirectory`，记录哈希并分别启动房主与两位客机。后续脚本使用生成的 `sessions.json`。
- `Test-MemberPlaylist.ps1` 依次运行 `Prepare`、`Join`、`Copy`、`Switch`、`Finish`、`Account` 和 `Cleanup`。切集前后分别运行 `Test-Danmaku.ps1 -Source BV` 和 `Test-Danmaku.ps1 -Source Bangumi`。
- preview.25 的 `Test-EpisodeTools.ps1` 和 `Test-PlayerWindowTools.ps1` 复验分集和窗控。窗控音频验收使用 `MeasureAudio.cpp` 编译的探针，可通过 `-AudioMeter` 指定。

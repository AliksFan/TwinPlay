# 抖音桌面适配复验

在工作树根目录运行以下 PowerShell 命令。每次 `-OutputDirectory` 使用新目录。后台验收使用 Win32 独立桌面，各角色启动自己的 WPF 进程和 WebView2 页面，使用单独资料并静音。

```powershell
./Build.ps1 -OutputDirectory dist/Douyin-Candidate
./tests/douyin-short-feed/Test-DouyinAcceptance.ps1 -BuildDirectory dist/Douyin-Candidate -OutputDirectory dist/Douyin-Source -Role source
./tests/douyin-short-feed/Test-DouyinAcceptance.ps1 -BuildDirectory dist/Douyin-Candidate -OutputDirectory dist/Douyin-Viewer -Role viewer -Works dist/Douyin-Source/works.txt
./tests/douyin-short-feed/Test-DouyinAcceptance.ps1 -BuildDirectory dist/Douyin-Candidate -OutputDirectory dist/Douyin-Gates -Role gates
```

`source` 从指定官方频道取三条不同视频，`viewer` 只收作品 ID，用新资料逐条复验作品身份、解码、暂停定位、真实播放、片尾与新轮次重播。它还从只读入口打开作品评论、记录可见平台控件并核对复制链接的值。每次输出包含 `product.sha256` 和 `result.ndjson`。

本人频道验证使用单独的官方登录窗口。用户完成登录后关闭该窗口，后台进程即可复用该次测试的 WebView2 资料。`-ProfileDirectory` 仅用于指定此类授权测试资料，`viewer` 流程仍使用新建匿名资料。

```powershell
./tests/douyin-short-feed/Test-DouyinAcceptance.ps1 -BuildDirectory dist/Douyin-Candidate -OutputDirectory dist/Douyin-Login -Role login
./tests/douyin-short-feed/Test-DouyinAcceptance.ps1 -BuildDirectory dist/Douyin-Candidate -OutputDirectory dist/Douyin-Personal -Role source -Channel Following -ProfileDirectory dist/Douyin-Login/profile
./tests/douyin-short-feed/Test-DouyinAcceptance.ps1 -BuildDirectory dist/Douyin-Candidate -OutputDirectory dist/Douyin-PersonalViewer -Role viewer -Works dist/Douyin-Personal/works.txt
```

`Inspect-DouyinPage.ps1` 可复查匿名官方页面的路由、公开作品标识、可见控件标记与解码状态。平台页面和可见作品随运行时变化，保留失败时的 `pages.ndjson` 或 `result.ndjson` 方便比较。

## 房间集成边界复验

`recovery` 输入两行作品 ID，依序打开两条作品，在第二条上模拟官方页面的同文档路由离开，复查同作品的官方单页和浮层恢复。测试另切回首条，检查前一条的在途恢复及 DOM 样本没有进入新播放序次。`login-refresh` 在已获授权且已关闭前台窗口的测试资料上复用官方登录，在独立后台宿主模拟旧页登录门槛及头像标识改变，再用原取片控件复查刷新、游标和旧请求取消。

```powershell
./tests/douyin-short-feed/Test-DouyinAcceptance.ps1 -BuildDirectory dist/Douyin-Candidate -OutputDirectory dist/Douyin-Recovery -Role recovery -Works dist/Douyin-Source/works.txt
./tests/douyin-short-feed/Test-DouyinAcceptance.ps1 -BuildDirectory dist/Douyin-Candidate -OutputDirectory dist/Douyin-LoginRefresh -Role login-refresh -ProfileDirectory dist/Douyin-Login/douyin-profile
```

正常跨平台测试可为角色设置 `TWINPLAY_DOUYIN_WEBVIEW_DATA` 作为独立抖音资料目录，普通的 `TWINPLAY_WEBVIEW_DATA` 可归该角色的 B 站；各自从对应官方界面登录。`login` 探针的新版本生成 `douyin-profile`，原版已授权保存的资料可直接指定其原目录。

# preview.29 后台复验

在干净的源码树上运行。桌面脚本需要提供验收基线目录，其中含历史的 `evidence` GUI 辅助脚本。先设置 `$priorRelease`、`$vlcChecksums` 和 `$baselineRoot` 为历史包目录、VLC 校验清单和验收基线目录。Windows 需要 Radmin VPN IPv4 和 WebView2 Evergreen。复验在独立的后台 Windows 桌面运行，使用独立的房间端口、分集表、WebView2 资料和日志。GUI 用例建议串行运行。

```powershell
& ./tests/preview28/Package-Preview28.ps1 -Preview 29 -PriorRelease $priorRelease -VlcChecksums $vlcChecksums
$fixtures = './dist/preview29-qa/fixtures'
& ./tests/preview28/New-Preview28Fixtures.ps1 -OutputDirectory $fixtures
$shared = @{
    ExpectedVersion = '0.1.0-preview.29'
    PackageManifest = './dist/TwinPlay-0.1.0-preview.29.json'
    FixtureDirectory = $fixtures
    BaselineRoot = $baselineRoot
    ScenarioScript = './tests/preview29/Test-PlayerTools.ps1'
    TimeoutSeconds = 235
}
foreach ($case in 'Toolbar','VLC','Bilibili','BulkEmpty','BulkExisting','BulkExistingEp','BulkSingle','RoomPaused','RoomPlaying','RoomStale') {
    $roles = if ($case -like 'Room*') { @('host','guest') } else { @('host') }
    & ./tests/preview28/Invoke-IsolatedPreview28.ps1 @shared -Case $case -Roles $roles -OutputDirectory "./dist/preview29-qa/$case"
}
foreach ($mode in 'VLC','Bilibili') {
    & ./tests/preview29/Invoke-VolumeWpfProbe.ps1 -PackageManifest $shared.PackageManifest -Mode $mode `
        -LocalVideo (Join-Path $fixtures 'Series A - E01.mp4') -OutputDirectory "./dist/preview29-qa/Wpf-$mode"
}
```

复验记录 UI Automation 启用状态、名称、悬停提示文本和命中范围、独立分集表、房间与解码器日志。WPF 探针加载同一 SHA-256 的发布二进制，检查实际控件树命中、轨道位置到音量的换算、路由事件及已解码播放器的后端音量与静音。截图由指定窗口或 WPF 控件层捕获。轨道真实鼠标按下与捕获、声音听感和两台机器的联机属于交互验收。

历史包、历史 GUI 辅助资产和校验参考需另外准备。日常构建可直接使用仓库根目录的 `Build.ps1`。每次重验使用新输出目录。脚本默认保持后台模式。

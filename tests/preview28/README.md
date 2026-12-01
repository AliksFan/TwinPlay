# preview.28 Windows x64 本机复验

在同一个干净的集成提交上打包。包校验脚本从经校验的 .27 分发目录取得 VLC 3.0.24 x64，校验原参考表及 ZIP 内所有文件。先将 $priorRelease 和 $vlcChecksums 分别设为历史包目录和 VLC 校验清单路径。

~~~powershell
.\tests\preview28\Package-Preview28.ps1 -PriorRelease $priorRelease -VlcChecksums $vlcChecksums
.\tests\preview28\New-Preview28Fixtures.ps1 -OutputDirectory .\dist\preview28-qa\fixtures -Ffmpeg <FFmpeg.exe>
~~~

复验使用 Windows PowerShell 5.1 STA、实际 Windows 输入桌面、Radmin VPN IPv4、WebView2 Evergreen 和可用的 Windows 音频端点。运行器给每次复验分配新端口，并为每个进程隔离分集表、WebView2 和日志。开启物理输入时短暂切到专用桌面，脚本结束时切回。GUI 用例应串行运行。

~~~powershell
$qa = '.\tests\preview28'
& "$qa\Test-Preview28Animation.ps1" -PackageManifest .\dist\TwinPlay-0.1.0-preview.28.json -OutputDirectory .\dist\preview28-qa\animation
$shared = @{
  PackageManifest = '.\dist\TwinPlay-0.1.0-preview.28.json'
  FixtureDirectory = '.\dist\preview28-qa\fixtures'
  PhysicalInput = $true
}
& "$qa\Invoke-IsolatedPreview28.ps1" @shared -ScenarioScript "$qa\Test-Preview28Room.ps1" -Case Room -OutputDirectory .\dist\preview28-qa\room
foreach ($case in 'Mixed','Empty','Zero') {
  & "$qa\Invoke-IsolatedPreview28.ps1" @shared -ScenarioScript "$qa\Test-Preview28Room.ps1" -Case $case -Roles host,guest -OutputDirectory ".\dist\preview28-qa\$case"
}
& "$qa\Invoke-IsolatedPreview28.ps1" @shared -ScenarioScript "$qa\Test-Preview28LibraryGui.ps1" -Case Library -Roles host -TimeoutSeconds 320 -OutputDirectory .\dist\preview28-qa\library
foreach ($case in 'VLC','Bilibili') {
  & "$qa\Invoke-IsolatedPreview28.ps1" @shared -ScenarioScript "$qa\Test-Preview28Controls.ps1" -Case $case -Roles host -OutputDirectory ".\dist\preview28-qa\$case"
}
~~~

复跑完整 GUI 用例时，传入 `-BaselineRoot` 指向带有旧版 GUI 辅助脚本的 TwinPlay 主工作树。房间组用 `-PriorRelease` 指向 .27 目录以启动旧版客机。声音采样使用 `tests/preview25/MeasureAudio.cpp` 编译的 Windows WASAPI 进程回环探针，可用 `TWINPLAY_PREVIEW28_WASAPI` 覆盖探针路径。该采样反映进程向 Windows 音频栈提供的信号。

直接运行协议和分集数据回归可使用以下命令。先将 `$package` 设为已解压的便携目录，将 `$clip` 设为本地测试视频。房间协议回归需要本机 Radmin IPv4。

~~~powershell
& "$qa/Test-RoomProtocol.ps1" -PackageDirectory $package -LocalVideo $clip -OutputDirectory ./dist/protocol-qa
& "$qa/Test-PlaylistLibrary.ps1" -BuildDirectory $package -OutputDirectory ./dist/library-qa
~~~

每个用例记录候选版本、EXE SHA-256、进程路径、输入结果、逐进程日志和实际画面截图。有失败时保留该次运行的原始输出，使用新目录重跑。B 站场景使用匿名公开投稿。

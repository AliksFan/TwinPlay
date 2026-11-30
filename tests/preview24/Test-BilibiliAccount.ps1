param(
    [Parameter(Mandatory = $true)]
    [string]$TwinPlayExe
)

$ErrorActionPreference = 'Stop'
$product = Get-Item -LiteralPath $TwinPlayExe
if ($product.PSIsContainer) { throw 'Supply the path to the built TwinPlay.exe.' }
$worktree = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$scratchRoot = (New-Item -ItemType Directory -Path (Join-Path $worktree 'evidence/preview24-account') -Force).FullName
$stage = New-Item -ItemType Directory -Path (Join-Path $scratchRoot ('probe-' + [guid]::NewGuid().ToString('N')))
$stageSource = Join-Path $stage.FullName 'ProbeAccount.cs'
$harness = Join-Path $stage.FullName 'ProbeAccount.exe'

try {
    Copy-Item -LiteralPath (Join-Path $product.DirectoryName 'WebView2Loader.dll') -Destination $stage.FullName
    @'
using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

internal static class ProbeAccount
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (Directory.Exists(args[1]))
            throw new InvalidOperationException("The anonymous profile must be fresh.");
        Environment.SetEnvironmentVariable("TWINPLAY_WEBVIEW_DATA", args[1]);
        var product = Assembly.LoadFrom(args[0]);
        var probeType = product.GetType("TwinPlay.BilibiliAccountProbe", true);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var surface = new Grid();
        var window = new Window
        {
            Width = 100, Height = 100, ShowActivated = false, ShowInTaskbar = false,
            Opacity = 0, Content = surface
        };
        var probe = (IDisposable)Activator.CreateInstance(probeType, surface);
        window.Closed += delegate { probe.Dispose(); };
        window.Loaded += async delegate
        {
            try
            {
                var read = (Task)probeType.GetMethod("ReadAsync").Invoke(probe, null);
                await read;
                var state = read.GetType().GetProperty("Result").GetValue(read);
                var stateType = state.GetType();
                var outcome = (string)stateType.GetProperty("Outcome").GetValue(state);
                if (outcome != "signed-out" || stateType.GetProperty("Nickname").GetValue(state) != null ||
                    stateType.GetProperty("Uid").GetValue(state) != null)
                    throw new InvalidOperationException("A signed-out response with no identity fields was expected. State: " + outcome);
                Console.WriteLine("PASS packaged WebView2 account probe through the official endpoint (fresh anonymous profile)");
                app.Shutdown(0);
            }
            catch (Exception failure)
            {
                Console.Error.WriteLine(failure.Message);
                app.Shutdown(1);
            }
        };
        return app.Run(window);
    }
}
'@ | Set-Content -LiteralPath $stageSource -Encoding UTF8
    $framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319'
    $compiler = Join-Path $framework 'csc.exe'
    $refs = 'PresentationFramework.dll','PresentationCore.dll','WindowsBase.dll' |
        ForEach-Object { '/reference:' + (Join-Path $framework ('WPF/' + $_)) }
    $refs += '/reference:' + (Join-Path $framework 'System.Xaml.dll')
    & $compiler @('/nologo','/utf8output','/codepage:65001','/target:exe','/platform:x64','/warnaserror+',"/out:$harness") @refs $stageSource
    if ($LASTEXITCODE -ne 0) { throw 'Anonymous account probe runner compilation failed.' }
    & $harness $product.FullName (Join-Path $stage.FullName 'fresh-profile')
    if ($LASTEXITCODE -ne 0) { throw 'Packaged anonymous WebView2 account verification failed.' }
} finally {
    if ($stage.Parent.FullName -eq $scratchRoot) {
        for ($attempt = 1; $attempt -le 20; $attempt++) {
            try {
                $stage.Delete($true)
                break
            } catch {
                if ($attempt -eq 20) { throw }
                Start-Sleep -Milliseconds 250
            }
        }
    }
}

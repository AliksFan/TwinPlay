using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;

namespace TwinPlay
{
    internal static class WebViewerInput
    {
        private static readonly Lazy<string> Script = new Lazy<string>(() =>
        {
            using (var reader = new StreamReader(Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("TwinPlay.WebViewerInput.js")))
                return reader.ReadToEnd();
        });

        public static Task<string> InstallAsync(CoreWebView2 core, bool playerKeys = false)
        {
            return core.AddScriptToExecuteOnDocumentCreatedAsync(Script.Value + (playerKeys ? "(true);" : "(false);"));
        }

        public static void EnableIme(FrameworkElement view)
        {
            InputMethod.SetIsInputMethodEnabled(view, true);
        }

        public static void DispatchOwnedShortcut(Window window, int virtualKey, Action<int> playerShortcut)
        {
            var key = KeyInterop.KeyFromVirtualKey(virtualKey);
            if (key == Key.Escape)
                window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (window.IsVisible)
                        window.Close();
                }));
            else if (key != Key.Enter)
                playerShortcut(virtualKey);
        }

        public static bool TryShortcut(string message, out int key)
        {
            const string prefix = "\"shortcut:";
            key = 0;
            return message.StartsWith(prefix, StringComparison.Ordinal) && message.EndsWith("\"", StringComparison.Ordinal) &&
                int.TryParse(message.Substring(prefix.Length, message.Length - prefix.Length - 1),
                    NumberStyles.None, CultureInfo.InvariantCulture, out key) && key > 0 && key < 255;
        }
    }
}

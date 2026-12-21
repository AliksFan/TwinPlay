using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private StackPanel shortcutReferencePage;
        private Button shortcutReferenceEntry;
        private TextBlock shortcutReferenceContext, shortcutReferenceEscape, shortcutReferenceKey;
        private readonly DockPanel[] shortcutReferenceRows = new DockPanel[PlayerShortcutPreferences.Commands.Length];
        private readonly TextBlock[] shortcutReferenceBindings = new TextBlock[PlayerShortcutPreferences.Commands.Length];

        private void InitializeShortcutReference()
        {
            shortcutReferencePage = Find<StackPanel>("ShortcutReferencePage");
            shortcutReferenceEntry = Find<Button>("ShortcutReference");
            shortcutReferenceKey = Find<TextBlock>("ShortcutReferenceKey");
            shortcutReferenceContext = Find<TextBlock>("ShortcutReferenceContext");
            shortcutReferenceEscape = Find<TextBlock>("ShortcutReferenceEscape");
            var rows = Find<StackPanel>("ShortcutReferenceRows");
            var mutedBrush = (Brush)mainWindow.FindResource("Muted");
            var keyStyle = (Style)mainWindow.FindResource("SettingsValue");
            foreach (var command in PlayerShortcutPreferences.Commands)
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
                var binding = new TextBlock
                {
                    Style = keyStyle, MaxWidth = 126, TextAlignment = TextAlignment.Right, TextWrapping = TextWrapping.Wrap
                };
                var label = new TextBlock
                {
                    Text = command.Label, Foreground = mutedBrush, TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0)
                };
                DockPanel.SetDock(binding, Dock.Right);
                row.Children.Add(binding);
                row.Children.Add(label);
                rows.Children.Add(row);
                shortcutReferenceRows[(int)command.Action] = row;
                shortcutReferenceBindings[(int)command.Action] = binding;
                AutomationProperties.SetAutomationId(binding, "Reference" + command.Action);
            }
            shortcutReferenceEntry.Click += delegate { OpenShortcutReference(); };
            UpdateShortcutReference();
        }

        private void UpdateShortcutReference()
        {
            if (shortcutReferenceEntry == null)
                return;
            bool f1Free = shortcuts.Find(Key.F1) == null;
            shortcutReferenceKey.Text = f1Free ? "F1" : "";
            AutomationProperties.SetName(shortcutReferenceEntry, f1Free ? "快捷键速查 · F1" : "快捷键速查");
            if (settingsPage != shortcutReferencePage || !morePanel.IsVisible)
                return;

            var mode = state == null || state.Viewing == null ? RoomMode.Free : state.Viewing.Mode;
            string modeName = mode == RoomMode.ShortVideo ? "短视频" : mode == RoomMode.Cinema ? "放映厅" : "自由同看";
            string role = !inRoom ? "独自观看" : roomHost ? "房主" : canControl && !holdingForSolo ? "有控制权" : "跟随观看";
            string context = modeName + " · " + role;
            if (shortcutReferenceContext.Text != context)
                shortcutReferenceContext.Text = context;
            foreach (var command in PlayerShortcutPreferences.Commands)
            {
                int index = (int)command.Action;
                string keys = ShortcutKeys(command.Action);
                bool available = keys.Length != 0 && CanReferenceShortcut(command.Action);
                shortcutReferenceRows[index].Visibility = available ? Visibility.Visible : Visibility.Collapsed;
                if (available && shortcutReferenceBindings[index].Text != keys)
                    shortcutReferenceBindings[index].Text = keys;
            }
            string escape = windowChrome.Fullscreen ? "收起面板 / 退出全屏" : "收起面板";
            if (shortcutReferenceEscape.Text != escape)
                shortcutReferenceEscape.Text = escape;
        }

        private bool CanReferenceShortcut(PlayerShortcut action)
        {
            switch (action)
            {
                case PlayerShortcut.ShortNext: return canNavigateShort && IsShortVideo && (state.Viewing.Short.Work != null
                    ? shortNextButton.IsEnabled : shortRoomAction != null && shortPromptShowsShortcut);
                case PlayerShortcut.ShortPrevious: return canNavigateShort && IsShortVideo && shortPreviousButton.IsEnabled &&
                    state.Viewing.Short.Work != null;
                case PlayerShortcut.PlayPause: return play.IsEnabled;
                case PlayerShortcut.SeekBack:
                case PlayerShortcut.SeekForward: return CanOperate;
                case PlayerShortcut.SkipIntro: return CanOperate && state.SkipIntroSeconds > 0;
                case PlayerShortcut.Fullscreen: return fullscreenButton.IsEnabled;
                case PlayerShortcut.PreviousEpisode: return !IsShortVideo && previousEpisode.IsEnabled;
                case PlayerShortcut.NextEpisode: return !IsShortVideo && nextEpisode.IsEnabled;
                case PlayerShortcut.Mute: return audioButton.IsEnabled;
                case PlayerShortcut.VolumeDown:
                case PlayerShortcut.VolumeUp: return volume.IsEnabled;
                case PlayerShortcut.Chat: return Chat.CanOpenComposer;
                default: return false;
            }
        }

        private void OpenShortcutReference()
        {
            ShowPlaybackControls();
            if (!morePanel.IsVisible)
                ToggleMore();
            ShowSettingsPage(shortcutReferencePage, "快捷键速查", shortcutReferenceEntry);
            UpdateShortcutReference();
        }

        private bool TryOpenShortcutReference(Key key, bool repeat)
        {
            if (key != Key.F1 || shortcuts.Find(key) != null || ShortcutMenuOpen || Chat.ComposerOpen ||
                SocialFollowConfirmationOpen || SocialExtrasOpen || WorkSocialOpen ||
                !GuideWindowAvailable() || web != null && web.Settings)
                return false;
            if (!repeat)
            {
                if (morePanel.IsVisible && settingsPage == shortcutReferencePage)
                    BackOrCloseSettings();
                else
                    OpenShortcutReference();
            }
            return true;
        }
    }
}

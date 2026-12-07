using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private readonly PlayerShortcutPreferences shortcuts = new PlayerShortcutPreferences();
        private StackPanel shortcutPage;
        private Button[,] shortcutSlots;
        private Button listeningSlot, shortNextButton;
        private TextBlock shortcutStatus, introShortcutHint;
        private string shortNextHint = "上划或向下滚动看下一条";

        private void InitializeShortcuts()
        {
            var entry = Find<Button>("ShortcutSettings");
            shortcutPage = Find<StackPanel>("ShortcutSettingsPage");
            introShortcutHint = Find<TextBlock>("IntroShortcutHint");
            shortNextButton = Find<Button>("ShortNext");
            shortcutStatus = Find<TextBlock>("ShortcutStatus");
            shortcutSlots = new Button[PlayerShortcutPreferences.Commands.Length, 2];
            var heading = (Style)mainWindow.FindResource("SettingsGroupTitle");
            var buttonStyle = (Style)mainWindow.FindResource("ShortcutSlot");
            var rows = Find<StackPanel>("ShortcutRows");
            foreach (var group in PlayerShortcutPreferences.Commands.GroupBy(command => command.Group))
            {
                rows.Children.Add(new TextBlock { Text = group.Key, Style = heading });
                foreach (var command in group)
                {
                    var row = new Grid();
                    row.ColumnDefinitions.Add(new ColumnDefinition());
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
                    row.Children.Add(new TextBlock { Text = command.Label, VerticalAlignment = VerticalAlignment.Center });
                    for (int slot = 0; slot < 2; slot++)
                    {
                        var button = new Button { Style = buttonStyle };
                        shortcutSlots[(int)command.Action, slot] = button;
                        int index = slot;
                        AutomationProperties.SetAutomationId(button, "Shortcut" + command.Action + (slot + 1));
                        button.Click += delegate { SelectShortcutSlot(listeningSlot == button ? null : button); };
                        button.LostKeyboardFocus += delegate
                        {
                            if (listeningSlot == button)
                                SelectShortcutSlot(null);
                        };
                        button.PreviewKeyDown += (sender, args) => CaptureShortcut(args, command, index, button);
                        Grid.SetColumn(button, slot + 1);
                        row.Children.Add(button);
                    }
                    rows.Children.Add(row);
                }
            }
            entry.Click += delegate
            {
                SelectShortcutSlot(null);
                ShowSettingsPage(shortcutPage, "快捷键", entry, backMore);
            };
            RefreshShortcutSlots();
            UpdateShortcutHints();
        }

        private void CaptureShortcut(KeyEventArgs args, PlayerShortcutPreferences.Command command, int index, Button button)
        {
            if (listeningSlot != button)
                return;
            if (args.Key == Key.Tab)
            {
                SelectShortcutSlot(null);
                return;
            }
            args.Handled = true;
            if (args.IsRepeat || args.Key == Key.ImeProcessed || args.Key == Key.DeadCharProcessed)
                return;
            if (args.Key == Key.Escape)
            {
                SelectShortcutSlot(null);
                return;
            }
            var key = args.Key == Key.Delete ? Key.None : args.Key;
            if (Keyboard.Modifiers != ModifierKeys.None || args.Key != Key.Delete && !PlayerShortcutPreferences.IsBindable(key))
            {
                ShowShortcutStatus("请单独按一个可绑定的键。", error: true);
                return;
            }
            string error;
            if (!shortcuts.TrySet(command.Action, index, key, out error))
            {
                ShowShortcutStatus(error, error: true);
                return;
            }
            SelectShortcutSlot(null);
            UpdateShortcutHints();
            ShowShortcutStatus(key == Key.None ? "此键位已清空。" :
                command.Label + "已绑定 " + PlayerShortcutPreferences.DisplayKey(key) + "。");
        }

        private void RefreshShortcutSlots()
        {
            foreach (var command in PlayerShortcutPreferences.Commands)
                for (int slot = 0; slot < 2; slot++)
                {
                    var button = shortcutSlots[(int)command.Action, slot];
                    var key = PlayerShortcutPreferences.DisplayKey(shortcuts.Get(command.Action, slot));
                    button.Content = button == listeningSlot ? "请按键" : key;
                    button.Tag = button == listeningSlot ? "Listening" : null;
                    AutomationProperties.SetName(button, command.Label + "，键位 " + (slot + 1) + "，" + key);
                }
        }

        private void SelectShortcutSlot(Button button)
        {
            listeningSlot = button;
            RefreshShortcutSlots();
            ShowShortcutStatus(button == null ? "选择键位修改 · Esc 取消 · Delete 清空" : "按新键 · Esc 取消 · Delete 清空");
        }

        private void ShowShortcutStatus(string text, bool error = false)
        {
            shortcutStatus.Foreground = (Brush)mainWindow.FindResource(error ? "EpisodeError" : "Muted");
            shortcutStatus.Text = text;
            var peer = UIElementAutomationPeer.FromElement(shortcutStatus);
            if (peer != null)
                peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        private string Hint(PlayerShortcut action, string label)
        {
            var keys = Enumerable.Range(0, 2).Select(slot => shortcuts.Get(action, slot)).Where(key => key != Key.None);
            var names = string.Join(" / ", keys.Select(PlayerShortcutPreferences.DisplayKey));
            return names.Length == 0 ? label : label + " · " + names;
        }

        private void UpdateShortcutHints()
        {
            SetShortNextHint(shortNextHint);
            play.ToolTip = Hint(PlayerShortcut.PlayPause, "播放 / 暂停");
            previousEpisode.ToolTip = Hint(PlayerShortcut.PreviousEpisode, "上一集");
            nextEpisode.ToolTip = Hint(PlayerShortcut.NextEpisode, "下一集");
            slider.ToolTip = Hint(PlayerShortcut.SeekBack, "后退 5 秒") + "\n" + Hint(PlayerShortcut.SeekForward, "前进 5 秒");
            audioButton.ToolTip = "本机音量\n" + Hint(PlayerShortcut.Mute, "静音切换") + "\n" +
                Hint(PlayerShortcut.VolumeDown, "降低音量") + "\n" + Hint(PlayerShortcut.VolumeUp, "提高音量");
            introShortcutHint.Text = Hint(PlayerShortcut.SkipIntro, "从当前进度跳片头") + "。输入 0 可关闭快捷跳转。";
            skipSettings.ToolTip = Hint(PlayerShortcut.SkipIntro, "跳过片头");
            UpdateFullscreenHint();
        }

        public void SetShortNextHint(string hint)
        {
            shortNextHint = hint;
            var label = Hint(PlayerShortcut.ShortNext, shortNextHint);
            if (!Equals(shortNextButton.ToolTip, label))
                shortNextButton.ToolTip = label;
            AutomationProperties.SetHelpText(shortNextButton, label);
        }

        private void UpdateFullscreenHint()
        {
            fullscreenButton.ToolTip = Hint(PlayerShortcut.Fullscreen, windowChrome.Fullscreen ? "退出全屏（Esc 或双击）" : "全屏（双击画面）");
        }

        private bool ShortcutPanelsOpen
        {
            get
            {
                return WorkSocialOpen || ViewingFlyout.IsVisible || morePanel.IsVisible || danmakuPanel.IsVisible || sidebar.IsVisible ||
                    biliQualityMenu != null && biliQualityMenu.IsOpen || biliInteractionMenu != null && biliInteractionMenu.IsOpen;
            }
        }

        private bool IsShortcutTarget(object target, Key key)
        {
            if (target == chrome || target == videoArea || target == mainWindow)
                return true;
            var button = target as Button;
            if (button == null || keyboardNavigation && (key == Key.Space || key == Key.Enter))
                return false;
            return playbackBar.IsAncestorOf(button) && !volumeFlyout.IsAncestorOf(button) ||
                sourceBar.IsAncestorOf(button) || Find<Border>("ShortInteractions").IsAncestorOf(button);
        }

        private void OnWebShortcut(int virtualKey)
        {
            if (!ShortcutPanelsOpen && !Chat.HasFocus)
                InvokeShortcut(KeyInterop.KeyFromVirtualKey(virtualKey), false);
        }

        private bool InvokeShortcut(Key key, bool repeat)
        {
            var command = shortcuts.Find(key);
            if (command == null || (command.Action == PlayerShortcut.ShortNext && !CanSwipeSurface()) ||
                (command.Action == PlayerShortcut.NextEpisode || command.Action == PlayerShortcut.PreviousEpisode) && IsShortVideo)
                return false;
            if (repeat)
                return true;

            ShowPlaybackControls();
            switch (command.Action)
            {
                case PlayerShortcut.ShortNext:
                    if (shortNextButton.IsEnabled)
                        InvokeShortSwipe();
                    break;
                case PlayerShortcut.PlayPause: TogglePlayback(); break;
                case PlayerShortcut.SkipIntro:
                    if (CanOperate && state.SkipIntroSeconds > 0)
                        RequestRoomControl(PlaybackAction.SkipIntro, 0);
                    break;
                case PlayerShortcut.SeekBack:
                case PlayerShortcut.SeekForward:
                    if (CanOperate)
                        RequestRoomControl(PlaybackAction.SeekRelative, command.Action == PlayerShortcut.SeekBack ? -5 : 5);
                    break;
                case PlayerShortcut.Fullscreen: SetFullscreen(!windowChrome.Fullscreen); break;
                case PlayerShortcut.Chat: Chat.OpenComposer(); break;
                case PlayerShortcut.PreviousEpisode:
                case PlayerShortcut.NextEpisode:
                    bool forward = command.Action == PlayerShortcut.NextEpisode;
                    if ((forward ? nextEpisode : previousEpisode).IsEnabled)
                        NavigateEpisode(forward);
                    break;
                case PlayerShortcut.Mute:
                    if (audioButton.IsEnabled)
                        ToggleMute();
                    break;
                case PlayerShortcut.VolumeDown:
                case PlayerShortcut.VolumeUp:
                    if (volume.IsEnabled)
                        volume.Value += command.Action == PlayerShortcut.VolumeUp ? volume.SmallChange : -volume.SmallChange;
                    break;
            }
            return true;
        }
    }
}

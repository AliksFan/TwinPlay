using System;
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
        private Button[] shortcutResetButtons;
        private Button listeningSlot, shortNextButton, shortPreviousButton;
        private PlayerShortcutPreferences.Command listeningCommand;
        private int listeningIndex;
        private ContextMenu shortcutMenu;
        private TextBlock shortcutStatus, introShortcutHint;
        private string shortNextHint = "下一条";
        private string shortPreviousHint = "上一条";

        private void InitializeShortcuts()
        {
            var entry = Find<Button>("ShortcutSettings");
            shortcutPage = Find<StackPanel>("ShortcutSettingsPage");
            introShortcutHint = Find<TextBlock>("IntroShortcutHint");
            shortNextButton = Find<Button>("ShortNext");
            shortPreviousButton = Find<Button>("ShortPrevious");
            shortcutStatus = Find<TextBlock>("ShortcutStatus");
            shortcutSlots = new Button[PlayerShortcutPreferences.Commands.Length, 2];
            shortcutResetButtons = new Button[PlayerShortcutPreferences.Commands.Length];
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
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.Children.Add(new TextBlock { Text = command.Label, VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = command.Label });
                    for (int slot = 0; slot < 2; slot++)
                    {
                        var button = new Button { Style = buttonStyle };
                        shortcutSlots[(int)command.Action, slot] = button;
                        int index = slot;
                        AutomationProperties.SetAutomationId(button, "Shortcut" + command.Action + (slot + 1));
                        button.Click += delegate
                        {
                            listeningCommand = command;
                            listeningIndex = index;
                            SelectShortcutSlot(listeningSlot == button ? null : button);
                            ViewerFocus.ReturnToSurface(button);
                        };
                        Grid.SetColumn(button, slot + 1);
                        row.Children.Add(button);
                    }
                    var reset = new Button { Content = "恢复默认", Style = buttonStyle, MinWidth = 0, Padding = new Thickness(5, 2, 5, 2) };
                    AutomationProperties.SetAutomationId(reset, "ShortcutReset" + command.Action);
                    AutomationProperties.SetName(reset, "恢复默认：" + command.Label);
                    reset.Click += delegate
                    {
                        SelectShortcutSlot(null);
                        string error;
                        if (!shortcuts.TryReset(command, out error))
                            ShowShortcutStatus(error, error: true);
                        else
                        {
                            RefreshShortcutSlots();
                            UpdateShortcutHints();
                            ShowShortcutStatus(command.Label + "已恢复默认。");
                        }
                    };
                    shortcutResetButtons[(int)command.Action] = reset;
                    Grid.SetColumn(reset, 3);
                    row.Children.Add(reset);
                    rows.Children.Add(row);
                }
            }
            entry.Click += delegate
            {
                SelectShortcutSlot(null);
                ShowSettingsPage(shortcutPage, "快捷键", entry);
            };
            overlay.Window.PreviewMouseDown += delegate(object sender, MouseButtonEventArgs args)
            {
                var target = args.OriginalSource as DependencyObject;
                if (listeningSlot != null && !ViewerFocus.Within(target, listeningSlot))
                    SelectShortcutSlot(null);
            };
            overlay.Window.Deactivated += delegate
            {
                if (listeningSlot != null)
                    SelectShortcutSlot(null);
            };
            RefreshShortcutSlots();
            UpdateShortcutHints();
        }

        private void CaptureShortcut(KeyEventArgs args)
        {
            args.Handled = true;
            if (args.Key == Key.Tab)
            {
                SelectShortcutSlot(null);
                return;
            }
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
            if (!shortcuts.TrySet(listeningCommand.Action, listeningIndex, key, out error))
            {
                ShowShortcutStatus(error, error: true);
                return;
            }
            SelectShortcutSlot(null);
            UpdateShortcutHints();
            ShowShortcutStatus(key == Key.None ? "此键位已清空。" :
                listeningCommand.Label + "已绑定 " + PlayerShortcutPreferences.DisplayKey(key) + "。");
        }

        private void RefreshShortcutSlots()
        {
            foreach (var command in PlayerShortcutPreferences.Commands)
            {
                int action = (int)command.Action;
                bool customized = shortcuts.Get(command.Action, 0) != command.First ||
                    shortcuts.Get(command.Action, 1) != command.Second;
                shortcutResetButtons[action].Visibility = customized ? Visibility.Visible : Visibility.Collapsed;
                for (int slot = 0; slot < 2; slot++)
                {
                    var button = shortcutSlots[action, slot];
                    var key = PlayerShortcutPreferences.DisplayKey(shortcuts.Get(command.Action, slot));
                    button.Content = button == listeningSlot ? "请按键" : key;
                    button.Tag = button == listeningSlot ? "Listening" : null;
                    AutomationProperties.SetName(button, command.Label + "，键位 " + (slot + 1) + "，" + key);
                }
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
            var names = ShortcutKeys(action);
            return names.Length == 0 ? label : label + " · " + names;
        }

        private string ShortcutKeys(PlayerShortcut action)
        {
            var keys = Enumerable.Range(0, 2).Select(slot => shortcuts.Get(action, slot)).Where(key => key != Key.None);
            return string.Join(" / ", keys.Select(PlayerShortcutPreferences.DisplayKey));
        }

        private void UpdateShortcutHints()
        {
            SetShortStepHints(shortPreviousHint, shortNextHint);
            RefreshShortRoomPrompt();
            UpdatePlaybackAccessHints();
            UpdateSeekScope(shortcutsChanged: true);
            UpdateAudioButton();
            UpdateSkipSetting();
            Find<Button>("OpenRoomChat").ToolTip = Hint(PlayerShortcut.Chat, "打开房间聊天");
            var introKeys = ShortcutKeys(PlayerShortcut.SkipIntro);
            introShortcutHint.Text = (introKeys.Length == 0 ? "跳片头未绑定快捷键" : "按 " + introKeys + " 从当前进度跳过设定时长") +
                "。输入 0 可关闭快捷跳转。";
            skipSettings.ToolTip = Hint(PlayerShortcut.SkipIntro, "跳过片头");
            UpdateFullscreenHint();
            UpdateShortcutReference();
        }

        private void UpdatePlaybackAccessHints()
        {
            play.ToolTip = Hint(PlayerShortcut.PlayPause, "播放 / 暂停");
            previousEpisode.ToolTip = Hint(PlayerShortcut.PreviousEpisode, "上一集");
            nextEpisode.ToolTip = Hint(PlayerShortcut.NextEpisode, "下一集");
        }

        public void SetShortStepHints(string previous, string next)
        {
            shortPreviousHint = previous;
            shortNextHint = next;
            UpdateStepHint(shortPreviousButton, PlayerShortcut.ShortPrevious, previous);
            UpdateStepHint(shortNextButton, PlayerShortcut.ShortNext, next);
        }

        private void UpdateStepHint(Button button, PlayerShortcut action, string hint)
        {
            var label = button.IsEnabled ? Hint(action, hint) : hint;
            if (!Equals(button.ToolTip, label))
                button.ToolTip = label;
            AutomationProperties.SetHelpText(button, label);
        }

        private void UpdateFullscreenHint()
        {
            fullscreenButton.ToolTip = Hint(PlayerShortcut.Fullscreen, windowChrome.Fullscreen ? "退出全屏（Esc 或双击）" : "全屏（双击画面）");
        }

        private bool ShortcutMenuOpen
        {
            get { return shortcutMenu != null && shortcutMenu.IsOpen; }
        }

        public void TrackShortcutMenu(ContextMenu menu)
        {
            CinemaControls.Apply(menu);
            menu.Opened += delegate { shortcutMenu = menu; HideGuide(); };
            menu.Closed += delegate { if (shortcutMenu == menu) shortcutMenu = null; };
            menu.PreviewKeyDown += OnPlayerKey;
            menu.AddHandler(MenuItem.ClickEvent, new RoutedEventHandler((sender, args) =>
            {
                var item = args.OriginalSource as MenuItem;
                if (item != null && !item.StaysOpenOnClick)
                    menu.IsOpen = false;
            }), true);
        }

        public void OnWebShortcut(int virtualKey)
        {
            var key = KeyInterop.KeyFromVirtualKey(virtualKey);
            if (Chat.HasFocus || listeningSlot != null || ViewerFocus.IsEditor(Keyboard.FocusedElement as DependencyObject))
                return;
            if (SocialFollowConfirmationOpen && key == Key.Enter)
                CancelSocialFollow();
            else if (key == Key.Escape)
                EscapePlaybackSurface();
            else if (!TryOpenShortcutReference(key, false))
                InvokeShortcut(key, false);
        }

        private bool InvokeShortcut(Key key, bool repeat)
        {
            var command = shortcuts.Find(key);
            if (command == null ||
                (command.Action == PlayerShortcut.ShortNext || command.Action == PlayerShortcut.ShortPrevious) && !CanSwipeSurface() ||
                (command.Action == PlayerShortcut.NextEpisode || command.Action == PlayerShortcut.PreviousEpisode) && IsShortVideo)
                return false;
            if (repeat)
                return true;

            ShowPlaybackControls();
            switch (command.Action)
            {
                case PlayerShortcut.ShortPrevious:
                case PlayerShortcut.ShortNext:
                    InvokeShortSwipe(command.Action == PlayerShortcut.ShortNext);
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

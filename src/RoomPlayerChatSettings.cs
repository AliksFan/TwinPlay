using System;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private StackPanel chatSettingsPage;
        public RoomChatOverlay Chat { get; private set; }

        private void InitializeChatSettings()
        {
            var preferences = Chat.Preferences;
            chatSettingsPage = Find<StackPanel>("ChatSettingsPage");
            var settings = Find<Button>("ChatSettings");
            settings.Click += delegate { ShowSettingsPage(chatSettingsPage, "聊天与显示", settings); };
            AddChatRange("字号（px）", "ChatSize", RoomChatPreferences.MinFontSize, RoomChatPreferences.MaxFontSize,
                preferences.FontSize, value => preferences.FontSize = value);
            AddChatRange("停留时间（秒）", "ChatLifetime", RoomChatPreferences.MinLifetime, RoomChatPreferences.MaxLifetime,
                preferences.Lifetime, value => preferences.Lifetime = value);
            AddChatRange("最多显示（条）", "ChatLimit", RoomChatPreferences.MinLimit, RoomChatPreferences.MaxLimit,
                preferences.Limit, value => preferences.Limit = value);
            AddChatAlignment(preferences);

            var export = new Button
            {
                Content = "导出聊天记录", Style = (Style)mainWindow.FindResource("SettingsRow"),
                Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(export, "ChatExport");
            export.Click += delegate { ExportChat(); };
            Chat.RoomChanged += delegate { export.Visibility = Chat.CanExport ? Visibility.Visible : Visibility.Collapsed; };
            chatSettingsPage.Children.Add(export);
        }

        private void AddChatRange(string label, string key, int minimum, int maximum, int value, Action<int> select)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
            var title = new TextBlock
            {
                Text = label, FontSize = 13, Width = 104, VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(title, Dock.Left);
            row.Children.Add(title);
            var slider = new Slider
            {
                Minimum = minimum, Maximum = maximum, Value = value,
                TickFrequency = 1, SmallChange = 1, LargeChange = 1, IsSnapToTickEnabled = true,
                IsMoveToPointEnabled = true, Style = (Style)mainWindow.FindResource("PlaybackSlider"),
                Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center
            };
            var input = new TextBox
            {
                Text = value.ToString(CultureInfo.InvariantCulture), Width = 48, MinHeight = 30,
                VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center,
                Padding = new Thickness(4, 0, 4, 0), TabIndex = 1
            };
            InputMethod.SetIsInputMethodEnabled(input, true);
            var hint = string.Format(CultureInfo.InvariantCulture, "输入 {0}–{1} 之间的整数", minimum, maximum);
            input.ToolTip = hint;
            AutomationProperties.SetAutomationId(slider, key);
            AutomationProperties.SetAutomationId(input, key + "Input");
            AutomationProperties.SetLabeledBy(slider, title);
            AutomationProperties.SetLabeledBy(input, title);
            AutomationProperties.SetHelpText(input, hint);
            DockPanel.SetDock(input, Dock.Right);
            row.Children.Add(input);
            row.Children.Add(slider);
            chatSettingsPage.Children.Add(row);
            var validation = new TextBlock
            {
                Text = hint, Foreground = Brushes.LightPink, FontSize = 12, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 5), Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(validation, key + "Validation");
            AutomationProperties.SetLiveSetting(validation, AutomationLiveSetting.Polite);
            chatSettingsPage.Children.Add(validation);

            bool editing = false;
            Action syncInput = () => input.Text = ((int)slider.Value).ToString(CultureInfo.InvariantCulture);
            slider.ValueChanged += delegate
            {
                if (!editing)
                    syncInput();
                select((int)slider.Value);
                Chat.UpdatePreferences();
            };
            input.TextChanged += delegate
            {
                int typed;
                bool valid = RoomChatPreferences.TryReadOption(input.Text, minimum, maximum, out typed);
                validation.Visibility = valid ? Visibility.Collapsed : Visibility.Visible;
                if (!valid)
                    return;
                // Keep partially entered text and the selection intact until editing ends.
                editing = true;
                try { slider.Value = typed; }
                finally { editing = false; }
            };
            input.LostKeyboardFocus += delegate
            {
                if (validation.Visibility == Visibility.Collapsed)
                    syncInput();
            };
            input.PreviewKeyDown += delegate(object sender, KeyEventArgs args)
            {
                if (Keyboard.Modifiers != ModifierKeys.None)
                    return;
                switch (args.Key)
                {
                    case Key.Enter:
                        if (validation.Visibility == Visibility.Collapsed)
                        {
                            syncInput();
                            ViewerFocus.ReturnToSurface(input);
                        }
                        break;
                    case Key.Up:
                    case Key.Down:
                        slider.Value += args.Key == Key.Up ? 1 : -1;
                        syncInput();
                        break;
                    default:
                        return;
                }
                args.Handled = true;
            };
        }

        private void AddChatAlignment(RoomChatPreferences preferences)
        {
            const string label = "对齐方式";
            var title = new TextBlock { Text = label, Margin = new Thickness(0, 3, 0, 3), FontSize = 13 };
            chatSettingsPage.Children.Add(title);
            var options = new WrapPanel { Margin = new Thickness(0, 0, 0, 5) };
            chatSettingsPage.Children.Add(options);
            var selected = (Brush)mainWindow.FindResource("SettingsSelected");
            for (int i = 0; i < 2; i++)
            {
                bool right = i == 1;
                var text = right ? "靠右" : "靠左";
                var button = new Button
                {
                    Content = text, Style = (Style)mainWindow.FindResource("CinemaButton"), Tag = right,
                    MinWidth = 36, MinHeight = 29, Margin = new Thickness(0, 0, 4, 3), Padding = new Thickness(5, 1, 5, 1)
                };
                if (preferences.Right == right)
                {
                    button.Background = selected;
                    AutomationProperties.SetItemStatus(button, "当前选项");
                }
                AutomationProperties.SetAutomationId(button, "ChatAlign" + i);
                AutomationProperties.SetName(button, label + " " + text);
                button.Click += delegate
                {
                    preferences.Right = right;
                    preferences.X = right ? 1 : 0;
                    Chat.UpdatePreferences();
                    foreach (Button option in options.Children)
                    {
                        bool active = (bool)option.Tag == preferences.Right;
                        if (active)
                            option.Background = selected;
                        else
                            option.ClearValue(Control.BackgroundProperty);
                        AutomationProperties.SetItemStatus(option, active ? "当前选项" : "");
                    }
                };
                options.Children.Add(button);
            }
        }

        private void ExportChat()
        {
            if (!Chat.CanExport)
                return;
            Guid visit = Chat.RoomVisit;
            var dialog = new SaveFileDialog
            {
                Title = "导出聊天记录", Filter = "UTF-8 文本 (*.txt)|*.txt", DefaultExt = ".txt",
                FileName = "TwinPlay-聊天-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture),
                AddExtension = true, OverwritePrompt = true
            };
            if (dialog.ShowDialog(overlay.Window) != true || !Chat.CanExport || visit != Chat.RoomVisit)
                return;
            try
            {
                Chat.Export(dialog.FileName);
                ShowRoomFeedback("聊天记录已导出。", Brushes.White);
            }
            catch (IOException)
            {
                ShowRoomFeedback("无法保存聊天记录。请检查文件位置。", Brushes.LightPink);
            }
            catch (UnauthorizedAccessException)
            {
                ShowRoomFeedback("无法保存聊天记录。请选择可写入的位置。", Brushes.LightPink);
            }
        }
    }
}

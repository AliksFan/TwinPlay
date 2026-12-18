using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Microsoft.Win32;

namespace TwinPlay
{
    internal sealed partial class EpisodePanel
    {
        private bool CanBatchFillCinema
        {
            get
            {
                return InCinema && Enumerable.Range(1, Cinema.Length).Any(slot => IsCinemaFillTarget(Cinema.At(slot)));
            }
        }

        private bool IsCinemaFillTarget(CinemaEntry entry)
        {
            EpisodeSource existing;
            return entry.Id != 0 && entry.Source.Kind == EpisodeKind.Local &&
                (!cinemaSources.TryGetValue(entry.Id, out existing) || !existing.IsAvailable);
        }

        private MenuItem BatchCinemaFillChoice()
        {
            return CanBatchFillCinema ? EpisodeChoice("BatchCinemaFill", "批量补本机分集", ChooseCinemaFillFiles) : null;
        }

        private sealed class CinemaFillFile : INotifyPropertyChanged
        {
            private long targetId;
            public event PropertyChangedEventHandler PropertyChanged;
            internal readonly EpisodeSource Source;
            internal readonly int Episode;
            public string Name { get { return Source.Label; } }
            public string Location { get { return Source.FilePath; } }
            public long TargetId
            {
                get { return targetId; }
                set
                {
                    if (targetId == value)
                        return;
                    targetId = value;
                    var changed = PropertyChanged;
                    if (changed != null)
                        changed(this, new PropertyChangedEventArgs("TargetId"));
                }
            }

            internal CinemaFillFile(string path)
            {
                Source = new EpisodeSource(path);
                Episode = EpisodeOrdering.LocalEpisodeNumber(Source);
            }
        }

        private sealed class CinemaFillSlot : INotifyPropertyChanged
        {
            private readonly string caption;
            private readonly string status;
            public event PropertyChangedEventHandler PropertyChanged;
            public long Id { get; private set; }
            public string Label { get; private set; }

            internal CinemaFillSlot(long id, string caption, string status = null)
            {
                Id = id;
                this.caption = caption;
                this.status = status;
                ShowStatus(null);
            }

            internal void ShowStatus(string preview)
            {
                string detail = preview ?? status;
                string label = detail == null ? caption : caption + " · " + detail;
                if (Label == label)
                    return;
                Label = label;
                var changed = PropertyChanged;
                if (changed != null)
                    changed(this, new PropertyChangedEventArgs("Label"));
            }
        }

        private CinemaFillFile[] PrepareCinemaFill(string[] paths)
        {
            var files = paths.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(path => path, Comparer<string>.Create(CompareNames))
                .Select(path => new CinemaFillFile(path)).ToArray();
            foreach (var group in files.Where(file => file.Episode > 0).GroupBy(file => file.Episode))
            {
                var entry = Cinema.At(group.Key);
                if (group.Count() == 1 && IsCinemaFillTarget(entry))
                    group.First().TargetId = entry.Id;
            }
            return files;
        }

        private void ChooseCinemaFillFiles()
        {
            if (!CanBatchFillCinema)
                return;
            int room = roomGeneration;
            var picker = new OpenFileDialog
            {
                Title = "选取本机补片文件",
                Filter = "视频文件|" + string.Join(";", VideoExtensions.Select(extension => "*" + extension)) + "|所有文件|*.*",
                Multiselect = true, CheckFileExists = true
            };
            if (picker.ShowDialog(window) != true || room != roomGeneration || !InCinema)
                return;
            if (!CanBatchFillCinema)
            {
                SetEpisodeNotice("当前没有待补的本地分集。");
                return;
            }
            ShowCinemaFillPreview(room, PrepareCinemaFill(picker.FileNames));
        }

        private void ShowCinemaFillPreview(int room, CinemaFillFile[] files)
        {
            var dialog = new Window
            {
                Owner = window, Title = "批量补片预览", ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Width = 690, Height = 490, MinWidth = 475, MinHeight = 340,
                Background = window.Background, Foreground = window.Foreground
            };
            AutomationProperties.SetAutomationId(dialog, "CinemaFillPreview");
            ViewerFocus.EnableModalNavigation(dialog);
            dialog.SourceInitialized += delegate
            {
                WindowController.UseDarkTitleBar(new System.Windows.Interop.WindowInteropHelper(dialog).Handle);
            };
            var page = new DockPanel { Margin = new Thickness(20), Resources = window.Resources };
            dialog.Content = page;

            var header = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
            DockPanel.SetDock(header, Dock.Top);
            page.Children.Add(header);
            header.Children.Add(new TextBlock
            {
                Text = "批量补片预览", FontSize = 19, FontWeight = FontWeights.SemiBold
            });
            var notice = new TextBlock
            {
                Text = "请核对文件及目标格。集号相同的多个文件需要手动指定。",
                Margin = new Thickness(0, 7, 0, 0), TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)window.FindResource("Muted")
            };
            AutomationProperties.SetAutomationId(notice, "CinemaFillNotice");
            AutomationProperties.SetLiveSetting(notice, AutomationLiveSetting.Polite);
            header.Children.Add(notice);
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 16, 0, 0)
            };
            DockPanel.SetDock(actions, Dock.Bottom);
            page.Children.Add(actions);
            var cancel = AddCinemaFillButton(actions, "CancelCinemaFill", "取消");
            cancel.IsCancel = true;
            cancel.Click += delegate { dialog.DialogResult = false; };
            dialog.Loaded += delegate { cancel.Focus(); };
            var apply = AddCinemaFillButton(actions, "ApplyCinemaFill", "确认补片");
            apply.Margin = new Thickness(9, 0, 0, 0);
            apply.Foreground = (Brush)window.FindResource("CinemaAccent");

            var columns = new Grid();
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
            page.Children.Add(columns);
            var slots = AddCinemaFillList(columns, 0, "分集表", "CinemaFillSlots");
            var selected = AddCinemaFillList(columns, 1, "已选文件", "CinemaFillFiles");
            slots.DisplayMemberPath = "Label";
            selected.ItemsSource = files;

            long shownVersion = -1;
            List<CinemaFillSlot> rows = null;
            Action showAssignments = () =>
            {
                var assigned = files.Where(file => file.TargetId != 0).ToLookup(file => file.TargetId);
                foreach (var row in rows)
                {
                    var choices = assigned[row.Id];
                    int count = choices.Count();
                    row.ShowStatus(count == 0 ? null : count == 1 ? choices.First().Name : "有多个文件待核对");
                }
            };
            PropertyChangedEventHandler assignmentChanged = (_, args) => showAssignments();
            Action refresh = () =>
            {
                shownVersion = Cinema.Version;
                var targets = new List<CinemaFillSlot> { new CinemaFillSlot(0, "待指定 / 不补片") };
                rows = new List<CinemaFillSlot>();
                for (int slot = 1; slot <= Cinema.Length; slot++)
                {
                    var entry = Cinema.At(slot);
                    var source = CinemaSourceAt(slot);
                    string label = "第 " + slot + " 格";
                    if (IsCinemaFillTarget(entry))
                    {
                        targets.Add(new CinemaFillSlot(entry.Id, label));
                        rows.Add(new CinemaFillSlot(entry.Id, label, "本地待补"));
                    }
                    else
                        rows.Add(new CinemaFillSlot(entry.Id, label, source == null ? "空位" : source.Label));
                }
                var allowed = new HashSet<long>(targets.Select(target => target.Id));
                foreach (var file in files)
                    if (!allowed.Contains(file.TargetId) || !file.Source.IsAvailable)
                        file.TargetId = 0;
                selected.ItemTemplate = CinemaFillFileTemplate(targets);
                slots.ItemsSource = rows;
                showAssignments();
                apply.IsEnabled = targets.Count > 1;
            };
            refresh();
            foreach (var file in files)
                file.PropertyChanged += assignmentChanged;
            dialog.Closed += delegate
            {
                foreach (var file in files)
                    file.PropertyChanged -= assignmentChanged;
            };
            apply.Click += delegate
            {
                if (room != roomGeneration || !InCinema)
                {
                    dialog.Close();
                    return;
                }
                var assignments = files.Where(file => file.TargetId != 0).ToArray();
                if (shownVersion != Cinema.Version || assignments.Any(file =>
                    !IsCinemaFillTarget(Cinema.At(FindCinemaSlot(file.TargetId))) || !file.Source.IsAvailable))
                {
                    refresh();
                    notice.Text = "分集表或本机文件已变化。请核对最新格号后重新确认。";
                    return;
                }
                if (assignments.Length == 0)
                {
                    notice.Text = "请至少为一个本机文件指定目标格。";
                    return;
                }
                if (assignments.Select(file => file.TargetId).Distinct().Count() != assignments.Length)
                {
                    notice.Text = "同一格只能选择一个文件，请调整重复的目标格。";
                    return;
                }
                BindCinemaSources(assignments.Select(file =>
                    new KeyValuePair<long, EpisodeSource>(file.TargetId, file.Source)).ToArray());
                SetEpisodeNotice("已补好本机 " + assignments.Length + " 格。");
                dialog.DialogResult = true;
            };
            dialog.ShowDialog();
        }

        private Button AddCinemaFillButton(Panel panel, string id, string label)
        {
            var button = new Button { Content = label, Style = (Style)window.FindResource("PlayerButton") };
            AutomationProperties.SetAutomationId(button, id);
            panel.Children.Add(button);
            return button;
        }

        private ListBox AddCinemaFillList(Grid grid, int column, string label, string id)
        {
            var panel = new DockPanel { Margin = column == 0 ? new Thickness(0, 0, 12, 0) : new Thickness(0) };
            Grid.SetColumn(panel, column);
            grid.Children.Add(panel);
            var heading = new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
            DockPanel.SetDock(heading, Dock.Top);
            panel.Children.Add(heading);
            var list = new ListBox
            {
                Background = (Brush)window.FindResource("Panel"),
                Foreground = window.Foreground, HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
            AutomationProperties.SetAutomationId(list, id);
            AutomationProperties.SetName(list, label);
            panel.Children.Add(list);
            return list;
        }

        private static DataTemplate CinemaFillFileTemplate(IReadOnlyList<CinemaFillSlot> targets)
        {
            var row = new FrameworkElementFactory(typeof(StackPanel));
            row.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 5, 4, 5));
            var name = new FrameworkElementFactory(typeof(TextBlock));
            name.SetBinding(TextBlock.TextProperty, new Binding("Name"));
            name.SetBinding(FrameworkElement.ToolTipProperty, new Binding("Location"));
            name.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            row.AppendChild(name);
            var picker = new FrameworkElementFactory(typeof(ComboBox));
            picker.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 4, 0, 0));
            picker.SetValue(ItemsControl.ItemsSourceProperty, targets);
            picker.SetValue(ItemsControl.DisplayMemberPathProperty, "Label");
            picker.SetValue(ComboBox.SelectedValuePathProperty, "Id");
            picker.SetBinding(ComboBox.SelectedValueProperty, new Binding("TargetId")
            {
                Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
            });
            picker.SetBinding(AutomationProperties.NameProperty, new Binding("Name") { StringFormat = "{0} 的目标格" });
            row.AppendChild(picker);
            return new DataTemplate { VisualTree = row };
        }
    }
}

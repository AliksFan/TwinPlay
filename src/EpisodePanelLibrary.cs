using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.Win32;

namespace TwinPlay
{
    internal sealed partial class EpisodePanel
    {
        private const string PlaylistFilter = "TwinPlay 分集表 (*.twinplaylist)|*.twinplaylist";
        private readonly EpisodeLibrary cinemaLibrary = new EpisodeLibrary(true);
        private Action undoEpisodeEdit;
        private EpisodeLibrary ActiveLibrary { get { return InCinema ? cinemaLibrary : library; } }

        private void UpdatePlaylistActions()
        {
            bool mayEdit = !InCinema || canControl;
            int length = InCinema ? Cinema.Length : sources.Count;
            var openBilibili = Find<Button>("OpenBilibili");
            openBilibili.IsEnabled = mayEdit && (!InCinema || length < EpisodePlaylist.MaxSlots);
            openBilibili.Visibility = openBilibili.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            var import = Find<Button>("ImportFiles");
            import.IsEnabled = mayEdit || CanBatchFillCinema;
            import.Visibility = import.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            Find<Button>("EpisodeMore").Visibility = mayEdit ? Visibility.Visible : Visibility.Collapsed;
            Find<Button>("SavePlaylistDirect").Visibility = mayEdit ? Visibility.Collapsed : Visibility.Visible;
            import.ToolTip = InCinema && !mayEdit ? "批量补本机分集" : "批量选视频，可追加、替换整表或补片";
            AutomationProperties.SetName(import, InCinema && !mayEdit ? "批量补片" : "批量选视频");
        }

        private void AttachPlaylistActions()
        {
            var more = Find<Button>("EpisodeMore");
            more.Click += delegate { OpenPlaylistActions(more); };
            Find<Button>("SavePlaylistDirect").Click += delegate { SavePlaylistFile(); };
            Find<Button>("UndoEpisodeEdit").Click += delegate
            {
                var undo = undoEpisodeEdit;
                ClearEpisodeUndo();
                if (undo != null)
                    undo();
            };

            AutomationProperties.SetLiveSetting(Find<TextBlock>("EpisodeNotice"), AutomationLiveSetting.Polite);
        }

        private void OpenPlaylistActions(Button more)
        {
            if (InCinema && !canControl)
                return;
            bool hasRows = (InCinema ? Cinema.Length : sources.Count) > 0;
            ShowEpisodeChoices(more,
                EpisodeChoice("OpenPlaylist", "打开分集表", OpenPlaylistFile),
                EpisodeChoice("SavePlaylist", "另存分集表", SavePlaylistFile),
                EpisodeChoice("PlaylistHistory", "分集表历史", () =>
                    more.Dispatcher.BeginInvoke(new Action(() => ShowPlaylistHistory(more)))),
                hasRows ? EpisodeChoice("OrderPlaylist", "自动整理", OrderPlaylist) : null,
                hasRows ? EpisodeChoice("ClearPlaylist", "清空分集表", ClearPlaylist) : null);
        }

        private void OrderPlaylist()
        {
            if (InCinema)
            {
                if (canControl && Cinema.Length > 0)
                    OrderCinema();
                return;
            }
            if (sources.Count == 0)
                return;
            List<EpisodeSource> ordered;
            if (!EpisodeOrdering.TryOrder(sources, out ordered))
                SetEpisodeNotice("整理后会超过 " + EpisodePlaylist.MaxSlots + " 格，已保留原表。", true);
            else if (ReplacePlaylist(ordered, archive: true, followSource: true))
                SetEpisodeNotice("已整理 " + ordered.Count + " 格。");
        }

        private void ClearPlaylist()
        {
            if (InCinema)
            {
                if (Cinema.Length > 0)
                    ReplaceCinemaPlaylist(new EpisodeSource[0], archive: true, notice: "已清空分集表", undoable: true);
            }
            else if (sources.Count > 0)
                ReplacePlaylist(new EpisodeSource[0], archive: true, undoNotice: "已清空分集表");
        }

        private void ChooseImportMode()
        {
            if (InCinema && !canControl)
            {
                ChooseCinemaFillFiles();
                return;
            }
            if ((InCinema ? Cinema.Length : sources.Count) == 0)
            {
                ChooseVideos(0);
                return;
            }
            ShowEpisodeChoices(Find<Button>("ImportFiles"),
                BatchCinemaFillChoice(),
                EpisodeChoice("AppendLocalFiles", "追加到末尾", () => ChooseVideos(0, append: true)),
                EpisodeChoice("ReplaceLocalFiles", "替换整表", () => ChooseVideos(0)));
        }

        private MenuItem EpisodeChoice(string id, string text, Action apply, bool enabled = true)
        {
            var item = new MenuItem { Header = text, IsEnabled = enabled };
            AutomationProperties.SetAutomationId(item, id);
            item.Click += delegate { apply(); };
            return item;
        }

        private void ShowEpisodeChoices(FrameworkElement button, params MenuItem[] choices)
        {
            var menu = new ContextMenu { Placement = PlacementMode.Bottom, PlacementTarget = button };
            CinemaControls.Apply(menu);
            if (trackShortcutMenu != null)
                trackShortcutMenu(menu);
            foreach (var choice in choices.Where(choice => choice != null))
                menu.Items.Add(choice);
            menu.IsOpen = true;
        }

        private void ClearEpisodeUndo()
        {
            undoEpisodeEdit = null;
            Find<DockPanel>("EpisodeEditResult").Visibility = Visibility.Collapsed;
        }

        private void ShowEpisodeResult(string result, Action undo = null)
        {
            undoEpisodeEdit = undo;
            Find<TextBlock>("EpisodeEditResultText").Text = result;
            Find<Button>("UndoEpisodeEdit").Visibility = undo != null ? Visibility.Visible : Visibility.Collapsed;
            Find<DockPanel>("EpisodeEditResult").Visibility = Visibility.Visible;
        }

        private void OpenPlaylistFile()
        {
            if (InCinema && !canControl)
                return;
            int room = roomGeneration;
            var table = InCinema ? Cinema : null;
            var dialog = new OpenFileDialog
            {
                Title = "打开分集表", Filter = PlaylistFilter, DefaultExt = ".twinplaylist", CheckFileExists = true
            };
            if (dialog.ShowDialog(window) != true || room != roomGeneration)
                return;
            EpisodeSource[] opened = null;
            if (table != null && !CheckCinemaTable(table) ||
                !TryLibraryOperation("无法打开分集表。请检查文件格式。", () => opened = ActiveLibrary.OpenFile(dialog.FileName)))
                return;
            string notice = "已打开 " + opened.Length + " 格。";
            if (table != null)
                ReplaceCinemaPlaylist(opened, archive: true, notice: notice, undoable: true);
            else
                ReplacePlaylist(opened, archive: true, undoNotice: notice);
        }

        private void SavePlaylistFile()
        {
            int room = roomGeneration;
            var dialog = new SaveFileDialog
            {
                Title = "另存分集表", Filter = PlaylistFilter, DefaultExt = ".twinplaylist", FileName = "TwinPlay",
                AddExtension = true, OverwritePrompt = true
            };
            if (dialog.ShowDialog(window) != true || room != roomGeneration)
                return;
            var snapshot = EpisodeLibrary.Snapshot.Capture(InCinema ? CaptureCinemaSources() : sources.ToArray());
            var activeLibrary = ActiveLibrary;
            if (TryLibraryOperation("无法另存分集表。", () => activeLibrary.SaveFile(dialog.FileName, snapshot)) &&
                TryLibraryOperation("文件已另存，但无法更新历史。", () => activeLibrary.Save(null, snapshot)))
                SetEpisodeNotice("已另存 " + snapshot.Slots.Length + " 格。");
        }

        private void ShowPlaylistHistory(Button button)
        {
            if (InCinema && !canControl)
                return;
            int room = roomGeneration;
            var table = InCinema ? Cinema : null;
            var pane = Find<Grid>("EpisodePane");
            var menu = new ContextMenu
            {
                Placement = PlacementMode.Relative, PlacementTarget = pane,
                VerticalOffset = button.ActualHeight + 4, Width = pane.ActualWidth
            };
            CinemaControls.Apply(menu);
            if (trackShortcutMenu != null)
                trackShortcutMenu(menu);
            AutomationProperties.SetName(menu, "分集表历史");
            if (!TryLibraryOperation("无法读取分集表历史。", () =>
            {
                int index = 0;
                foreach (var snapshot in ActiveLibrary.LoadHistory())
                {
                    var label = snapshot.SavedUtc.ToLocalTime().ToString("MM-dd HH:mm:ss") +
                        " · " + snapshot.Slots.Length + " 格";
                    var preview = string.Join("  ·  ", snapshot.Slots.Select((slot, position) => new { slot, position })
                        .Where(entry => entry.slot != null).Take(2)
                        .Select(entry => (entry.position + 1) + " " + entry.slot.ToSource().Label));
                    var header = new StackPanel();
                    header.Children.Add(new TextBlock { Text = label });
                    if (preview.Length > 0)
                        header.Children.Add(new TextBlock
                        {
                            Text = preview, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
                            Foreground = (Brush)window.FindResource("Muted")
                        });
                    var item = new MenuItem
                    {
                        Header = header, ToolTip = preview.Length > 0 ? preview : label
                    };
                    AutomationProperties.SetAutomationId(item, "RestorePlaylist" + ++index);
                    AutomationProperties.SetName(item, preview.Length > 0 ? label + " · " + preview : label);
                    item.Click += delegate
                    {
                        if (room != roomGeneration)
                            return;
                        var restored = snapshot.ToSources();
                        string notice = "已恢复 " + restored.Length + " 格。";
                        if (table != null)
                        {
                            if (CheckCinemaTable(table))
                                ReplaceCinemaPlaylist(restored, archive: true, notice: notice, undoable: true, archiveBefore: true);
                        }
                        else
                            ReplacePlaylist(restored, archive: true, undoNotice: notice);
                    };
                    menu.Items.Add(item);
                }
            }))
                return;
            if (menu.Items.Count == 0)
                menu.Items.Add(new MenuItem { Header = "暂无历史", IsEnabled = false });
            button.ContextMenu = menu;
            menu.IsOpen = true;
        }

        private bool TryLibraryOperation(string message, Action action)
        {
            try { action(); return true; }
            catch (Exception error)
            {
                if (!(error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
                    error is SecurityException))
                    throw;
                RoomLog.Write("EPISODE_LIBRARY_ERROR " + error.GetType().Name);
                SetEpisodeNotice(message, true);
                return false;
            }
        }

        private void SetEpisodeNotice(string message, bool error = false, bool cinemaUndoSuccess = false)
        {
            showingCinemaUndoSuccess = cinemaUndoSuccess;
            var notice = Find<TextBlock>("EpisodeNotice");
            notice.Foreground = (Brush)window.FindResource(error ? "EpisodeError" : "Muted");
            notice.Text = message;
            notice.Visibility = showingEpisodes && message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (notice.IsVisible)
            {
                var peer = UIElementAutomationPeer.CreatePeerForElement(notice);
                if (peer != null)
                    peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }
        }
    }
}

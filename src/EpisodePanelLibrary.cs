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
        private EpisodeLibrary ActiveLibrary { get { return InCinema ? cinemaLibrary : library; } }

        private void UpdatePlaylistActions()
        {
            bool mayEdit = !InCinema || canControl;
            int length = InCinema ? Cinema.Length : sources.Count;
            Find<Button>("OpenBilibili").IsEnabled = mayEdit && (!InCinema || length < EpisodePlaylist.MaxSlots);
            Find<Button>("ImportFiles").IsEnabled = mayEdit;
            Find<Button>("OpenPlaylist").IsEnabled = mayEdit;
            Find<Button>("PlaylistHistory").IsEnabled = mayEdit;
            Find<Button>("ClearPlaylist").IsEnabled = mayEdit && length > 0;
            Find<Button>("OrderPlaylist").IsEnabled = mayEdit && length > 0;
        }

        private void AttachPlaylistActions()
        {
            Find<Button>("ClearPlaylist").Click += delegate
            {
                if (InCinema)
                {
                    if (Cinema.Length > 0)
                        ReplaceCinemaPlaylist(new EpisodeSource[0], archive: true, notice: "已清空。可从历史恢复。");
                }
                else if (sources.Count > 0 && ReplacePlaylist(new EpisodeSource[0], archive: true))
                    SetEpisodeNotice("已清空。可从历史恢复。");
            };
            Find<Button>("OpenPlaylist").Click += delegate { OpenPlaylistFile(); };
            Find<Button>("SavePlaylist").Click += delegate { SavePlaylistFile(); };
            Find<Button>("OrderPlaylist").Click += delegate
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
                else if (ReplacePlaylist(ordered, archive: true))
                    SetEpisodeNotice("已整理 " + ordered.Count + " 格。");
            };
            var history = Find<Button>("PlaylistHistory");
            history.Click += delegate { ShowPlaylistHistory(history); };
            AutomationProperties.SetLiveSetting(Find<TextBlock>("EpisodeNotice"), AutomationLiveSetting.Polite);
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
                ReplaceCinemaPlaylist(opened, archive: true, notice: notice);
            else if (ReplacePlaylist(opened, archive: true))
                SetEpisodeNotice(notice);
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
                VerticalOffset = button.ActualHeight + 4, Width = pane.ActualWidth, FontSize = 13,
                Style = (Style)window.FindResource("PlaylistHistoryMenu"),
                ItemContainerStyle = (Style)window.FindResource("PlaylistHistoryEntry")
            };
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
                                ReplaceCinemaPlaylist(restored, archive: true, notice: notice);
                        }
                        else if (ReplacePlaylist(restored, archive: false))
                            SetEpisodeNotice(notice);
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

        private void SetEpisodeNotice(string message, bool error = false)
        {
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

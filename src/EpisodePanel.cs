using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace TwinPlay
{
    internal sealed partial class EpisodePanel
    {
        private static readonly string[] VideoExtensions =
            { ".mp4", ".m4v", ".mov", ".wmv", ".avi", ".mpeg", ".mpg", ".mkv", ".webm", ".ts", ".m2ts", ".flv" };
        private readonly Window window;
        private readonly List<EpisodeSource> sources = new List<EpisodeSource>();
        private readonly ListBox list;
        private readonly EpisodeLibrary library = new EpisodeLibrary();
        private readonly Action<PlaybackAction, double, long> request;
        private readonly Action<EpisodePlaylist, bool> edited;
        private readonly Action<string, bool> feedback;
        private PlaybackState state;
        private bool canControl;
        private bool inRoom;
        private int roomGeneration;
        private bool showingEpisodes;

        private enum BilibiliTarget { Append, CurrentMissing, SelectedSlot }

        public EpisodePanel(Window window, Action<PlaybackAction, double, long> request,
            Action<EpisodePlaylist, bool> edited, Action<string, bool> feedback)
        {
            this.window = window;
            this.request = request;
            this.edited = edited;
            this.feedback = feedback;
            list = Find<ListBox>("EpisodeList");

            Find<Button>("ShowMembers").Click += delegate { ToggleSidebar(false); };
            Find<Button>("ShowEpisodes").Click += delegate { ToggleSidebar(true); };
            Find<Button>("CloseSidebar").Click += delegate { CloseSidebar(); };
            Find<Button>("ImportFiles").Click += delegate { ChooseVideos(0); };
            Find<Button>("OpenBilibili").Click += delegate
            {
                ChooseBilibili(list.SelectedIndex >= 0 ? list.SelectedIndex + 1 : CurrentSlot, BilibiliTarget.Append);
            };
            Find<Button>("ChooseMissingVideo").Click += delegate { ChooseVideos(CurrentSlot); };
            Find<Button>("ChooseMissingBilibili").Click += delegate { ChooseBilibili(CurrentSlot, BilibiliTarget.CurrentMissing); };
            AttachEpisodeInput();
            AttachPlaylistActions();
            TryLibraryOperation("无法读取本机分集表。", () => sources.AddRange(library.LoadCurrent()));
            RefreshRows(new[] { 0 });
        }

        private T Find<T>(string name) where T : FrameworkElement
        {
            return (T)window.FindName(name);
        }

        public EpisodePlaylist Playlist { get { return EpisodePlaylist.FromSources(sources); } }

        public void UseSharedPlaylist(EpisodePlaylist playlist)
        {
            var copied = playlist.CopySources();
            if (copied.Length == sources.Count && copied.Zip(sources, (incoming, existing) =>
                incoming == null ? existing == null : existing != null && existing.Offset == 0 &&
                    existing.MatchesUrl(incoming.Url)).All(matches => matches))
                return;
            ReplacePlaylist(copied, archive: true);
        }

        public void ApplyJoinedPlaylist(EpisodePlaylist playlist)
        {
            ReplacePlaylist(playlist.CopySources(), archive: true, joining: true);
        }

        private int CurrentSlot { get { return state == null ? 1 : state.Slot; } }

        public EpisodeSource SourceAt(int slot)
        {
            return InCinema ? CinemaSourceAt(slot) : PersonalSourceAt(slot);
        }

        private EpisodeSource PersonalSourceAt(int slot)
        {
            return slot > 0 && slot <= sources.Count ? sources[slot - 1] : null;
        }

        public void SetRoomAccess(bool shared, bool allowed)
        {
            if (inRoom != shared)
            {
                InvalidatePickers();
                if (!shared)
                    foreach (var source in sources)
                        if (source != null)
                            source.Offset = 0;
            }
            inRoom = shared;
            canControl = allowed;
            UpdateEpisodeMenu();
        }

        public void InvalidatePickers()
        {
            roomGeneration++;
        }

        public bool IsRoomPanelOpen
        {
            get { return !showingEpisodes && Find<Border>("MembersPanel").IsVisible; }
        }

        public void UpdateRoomPanel()
        {
            Find<TextBlock>("SidebarTitle").Text = showingEpisodes ? "分集" : inRoom ? "房间成员" : "房间";
            Find<ScrollViewer>("RoomSetup").Visibility = !showingEpisodes && !inRoom ? Visibility.Visible : Visibility.Collapsed;
            Find<ScrollViewer>("MemberPane").Visibility = !showingEpisodes && inRoom ? Visibility.Visible : Visibility.Collapsed;
            Find<StackPanel>("RoomDetails").Visibility = !showingEpisodes && inRoom ? Visibility.Visible : Visibility.Collapsed;
            Find<TextBlock>("Feedback").Visibility = showingEpisodes ? Visibility.Collapsed : Visibility.Visible;
            var notice = Find<TextBlock>("EpisodeNotice");
            notice.Visibility = showingEpisodes && notice.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        public void SetState(PlaybackState next)
        {
            var previous = state;
            state = next;
            ApplyViewing(next, previous);
            UpdateEpisodeMenu();
        }

        private void ToggleSidebar(bool showEpisodes)
        {
            if (Find<Border>("MembersPanel").IsVisible && showingEpisodes == showEpisodes)
                CloseSidebar();
            else
                ShowSidebar(showEpisodes);
        }

        private void CloseSidebar()
        {
            Find<Border>("MembersPanel").Visibility = Visibility.Collapsed;
            Find<Button>(showingEpisodes ? "ShowEpisodes" : "ShowMembers").Focus();
        }

        private void ShowSidebar(bool showEpisodes)
        {
            showingEpisodes = showEpisodes;
            Find<Grid>("EpisodePane").Visibility = showEpisodes ? Visibility.Visible : Visibility.Collapsed;
            UpdateRoomPanel();
            Find<Border>("MembersPanel").Visibility = Visibility.Visible;
            if (showEpisodes && list.SelectedItem != null)
                list.ScrollIntoView(list.SelectedItem);
            Find<Button>("CloseSidebar").Focus();
        }

        private void ChooseVideos(int slot)
        {
            if (InShortVideo)
                return;
            bool importing = slot == 0;
            bool cinema = InCinema;
            var table = cinema ? Cinema : null;
            long localId = cinema && table.At(slot).Source.Kind == EpisodeKind.Local ? table.At(slot).Id : 0;
            if (cinema && localId == 0 && !(importing ? canControl : CanSetCinema(slot)))
                return;
            int room = roomGeneration;
            var dialog = new OpenFileDialog
            {
                Title = importing ? cinema ? "批量选入视频（替换共享分集表）" : "批量选入视频（替换本机分集表）" :
                    "为第 " + slot + " 集选择本地视频",
                Filter = "视频文件|" + string.Join(";", VideoExtensions.Select(extension => "*" + extension)) + "|所有文件|*.*",
                Multiselect = importing,
                CheckFileExists = true
            };
            if (dialog.ShowDialog(window) != true || room != roomGeneration)
                return;
            if (localId != 0)
            {
                if (InCinema && FindCinemaSlot(localId) != 0)
                    BindCinemaSource(localId, new EpisodeSource(dialog.FileName));
                else
                    ShowCinemaFeedback("原条目已变更，请选择当前分集后补片。", true);
                return;
            }
            if (cinema && !CheckCinemaTable(table))
                return;
            if (importing)
                Import(dialog.FileNames);
            else if (cinema)
                SetCinemaSource(slot, new EpisodeSource(dialog.FileName));
            else
                Replace(slot, new EpisodeSource(dialog.FileName));
        }

        private void ChooseBilibili(int slot, BilibiliTarget target)
        {
            if (InShortVideo)
                return;
            bool cinema = InCinema;
            if (cinema && (!canControl || (target != BilibiliTarget.Append && !CanSetCinema(slot))))
                return;
            var table = cinema ? Cinema : null;
            int room = roomGeneration;
            long? episodeRun = state == null ? (long?)null : state.EpisodeRun;
            var existing = SourceAt(slot);
            var result = BilibiliDialog.Show(window, existing, replaceOnly: target == BilibiliTarget.SelectedSlot);
            if (room != roomGeneration || result == null)
                return;
            if (cinema)
            {
                if (!CheckCinemaTable(table))
                    return;
                if (target == BilibiliTarget.Append || result.All)
                    AppendCinemaSources(result.Sources);
                else
                    SetCinemaSource(slot, result.Sources[0]);
                return;
            }
            if (target != BilibiliTarget.Append && !result.All)
            {
                if (target == BilibiliTarget.CurrentMissing &&
                    (slot != CurrentSlot || episodeRun != (state == null ? (long?)null : state.EpisodeRun) || existing != SourceAt(slot)))
                {
                    feedback("当前分集或片源已变化，请从缺片画面重新选择。", true);
                    return;
                }
                Replace(slot, result.Sources[0]);
                return;
            }
            if (result.Sources.Length > EpisodePlaylist.MaxSlots - sources.Count)
            {
                feedback("本机分集表最多支持 " + EpisodePlaylist.MaxSlots + " 格。", true);
                return;
            }
            int first = sources.Count;
            ShowSidebar(true);
            ChangeSources(sources.Concat(result.Sources), new[] { first });
        }

        private void Replace(int slot, EpisodeSource source)
        {
            var replacement = new EpisodeSource[Math.Max(sources.Count, slot)];
            sources.CopyTo(replacement);
            replacement[slot - 1] = source;
            ChangeSources(replacement, new[] { slot - 1 }, reopen: slot == CurrentSlot);
        }

        private void Import(IEnumerable<string> files)
        {
            var sorted = files.Take(EpisodePlaylist.MaxSlots + 1).ToArray();
            if (sorted.Length == 0 || sorted.Length > EpisodePlaylist.MaxSlots)
            {
                feedback(sorted.Length == 0 ? "没有选中可导入的视频。" :
                    "分集表最多支持 " + EpisodePlaylist.MaxSlots + " 格。", true);
                return;
            }

            Array.Sort(sorted, CompareNames);
            var replacement = sorted.Select(path => new EpisodeSource(path)).ToArray();
            if (InCinema)
                ReplaceCinemaPlaylist(replacement, archive: true);
            else
                ReplacePlaylist(replacement, archive: true);
        }

        private static int CompareNames(string left, string right)
        {
            int order = StrCmpLogicalW(Path.GetFileName(left), Path.GetFileName(right));
            return order == 0 ? StringComparer.OrdinalIgnoreCase.Compare(left, right) : order;
        }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int StrCmpLogicalW(string left, string right);

        private bool CanClear(int[] selected)
        {
            if (InCinema)
                return canControl && selected.Any(index => Cinema.At(index + 1).Id != 0);
            return selected.Any(index => SourceAt(index + 1) != null);
        }

        private void ClearSelected(int[] selected)
        {
            if (!CanClear(selected))
                return;
            if (InCinema)
            {
                ClearCinemaSlots(selected);
                return;
            }
            var replacement = sources.ToArray();
            foreach (int index in selected)
                if (index < replacement.Length)
                    replacement[index] = null;
            ChangeSources(replacement, selected);
        }

        private bool CanInsert(int[] selected)
        {
            if (InCinema)
                return canControl && selected.Length > 0 && Cinema.Length < EpisodePlaylist.MaxSlots;
            return selected.Length > 0 && Math.Max(sources.Count, selected.Last() + 1) < EpisodePlaylist.MaxSlots;
        }

        private void InsertGap(int[] selected)
        {
            if (!CanInsert(selected))
                return;
            if (InCinema)
            {
                InsertCinemaGap(selected.Last() + 1);
                return;
            }
            int index = selected.Last() + 1;
            var replacement = new List<EpisodeSource>(sources);
            while (replacement.Count < index)
                replacement.Add(null);
            replacement.Insert(index, null);
            ChangeSources(replacement, new[] { index });
        }

        private void MoveSelected(int[] selected, int boundary)
        {
            if (InCinema)
            {
                MoveCinema(selected, boundary);
                return;
            }
            if (selected.Length == 0)
                return;

            // Room-only rows are empty until a local edit actually places a source there.
            int destination;
            var reordered = MoveLayout(Enumerable.Range(1, list.Items.Count).Select(SourceAt).ToArray(),
                selected, boundary, out destination);
            int lastSource = reordered.FindLastIndex(source => source != null);
            int length = Math.Max(sources.Count, lastSource + 1);
            if (selected[0] < sources.Count)
                length = Math.Max(length, destination + selected.Length);
            reordered.RemoveRange(length, reordered.Count - length);
            var newSelection = Enumerable.Range(destination, selected.Length).ToArray();

            if (reordered.SequenceEqual(sources))
            {
                SelectIndices(newSelection);
                FocusRow(destination);
                return;
            }
            ChangeSources(reordered, newSelection);
        }

        private static List<T> MoveLayout<T>(IList<T> rows, int[] selected, int boundary, out int destination)
        {
            destination = Math.Max(0, Math.Min(boundary - selected.Count(index => index < boundary),
                rows.Count - selected.Length));
            var moving = new HashSet<int>(selected);
            var reordered = rows.Where((row, index) => !moving.Contains(index)).ToList();
            reordered.InsertRange(destination, selected.Select(index => rows[index]));
            return reordered;
        }

        private bool CanSwitch(int[] selected)
        {
            if (selected.Length != 1 || !canControl || state == null)
                return false;
            int slot = selected[0] + 1;
            if (InCinema)
            {
                long entry = Cinema.At(slot).Id;
                return entry != 0 && entry != viewing.CurrentCinemaEntryId;
            }
            if (slot > state.LastSlot || slot == state.Slot)
                return false;
            var source = SourceAt(slot);
            return inRoom || source != null && source.IsAvailable;
        }

        private void SwitchSelected(int[] selected)
        {
            if (!CanSwitch(selected))
                return;
            if (InCinema)
                editCinema(CinemaCommand.Select(Cinema.At(selected[0] + 1).Id), null);
            else
                request(PlaybackAction.SwitchEpisode, selected[0] + 1, state.EpisodeRun);
        }

        private bool ReplacePlaylist(IEnumerable<EpisodeSource> replacement, bool archive, bool joining = false)
        {
            return ChangeSources(replacement, new[] { CurrentSlot - 1 }, archive: archive, replaceTable: true, joining: joining);
        }

        private bool ChangeSources(IEnumerable<EpisodeSource> replacement, int[] selected, bool reopen = false,
            bool archive = false, bool replaceTable = false, bool joining = false)
        {
            var next = replacement.ToArray();
            var previous = archive ? EpisodeLibrary.Snapshot.Capture(sources) : null;
            bool saved = TryLibraryOperation("无法保存本机分集表。", () => library.Save(EpisodeLibrary.Snapshot.Capture(next), previous));
            if (!saved && !joining)
                return false;
            if (replaceTable)
                InvalidatePickers();
            sources.Clear();
            sources.AddRange(next);
            RefreshRows(selected, focusSelection: true);
            if (saved)
                SetEpisodeNotice("");
            // The joined room publishes the guest's adopted playlist after installing its first playback state.
            if (!joining)
            {
                feedback("", false);
                edited(Playlist, reopen);
            }
            return saved;
        }

        private int[] SelectedIndices()
        {
            return list.SelectedItems.Cast<EpisodeRow>().Select(row => row.Index).OrderBy(index => index).ToArray();
        }

        private void SelectIndices(IEnumerable<int> indices)
        {
            var wanted = new HashSet<int>(indices);
            foreach (var row in list.SelectedItems.Cast<EpisodeRow>().ToArray())
                if (!wanted.Remove(row.Index))
                    list.SelectedItems.Remove(row);
            foreach (int index in wanted)
                if (index >= 0 && index < list.Items.Count)
                    list.SelectedItems.Add(list.Items[index]);
        }

        private int RowCount { get { return InCinema ? Math.Max(1, Cinema.Length) : Math.Max(sources.Count, state == null ? 1 : state.LastSlot); } }

        private void RefreshRows(int[] selected, bool focusSelection = false)
        {
            int extent = RowCount;
            UpdatePlaylistActions();
            bool focused = list.IsKeyboardFocusWithin || episodeMenu.IsKeyboardFocusWithin;
            int focusedIndex = RowIndex(Keyboard.FocusedElement as DependencyObject);
            EndEpisodeGesture();
            list.ItemsSource = Enumerable.Range(1, extent)
                .Select(slot => new EpisodeRow(slot, SourceAt(slot),
                    slot == CurrentSlot && (!InCinema || viewing.CurrentCinemaEntryId != 0),
                    InCinema && Cinema.At(slot).Source.Kind == EpisodeKind.Local)).ToArray();
            SelectIndices(selected);
            int visibleIndex = focusSelection && list.SelectedIndex >= 0 ? list.SelectedIndex : focusedIndex;
            if (visibleIndex < 0 || visibleIndex >= extent)
                visibleIndex = list.SelectedIndex;
            if (list.IsVisible && visibleIndex >= 0)
            {
                if (focused)
                    FocusRow(visibleIndex);
                else
                    list.ScrollIntoView(list.Items[visibleIndex]);
            }
        }

        private void FocusRow(int index)
        {
            list.ScrollIntoView(list.Items[index]);
            list.UpdateLayout();
            var container = list.ItemContainerGenerator.ContainerFromIndex(index) as ListBoxItem;
            if (container != null)
                container.Focus();
        }

        public sealed class EpisodeRow
        {
            public int Index { get; private set; }
            public string Number { get; private set; }
            public string FileName { get; private set; }
            public string Tooltip { get; private set; }
            public bool IsCurrent { get; private set; }
            public bool IsEmpty { get; private set; }
            public string AccessibleName
            {
                get { return "第 " + Number + " 格，" + FileName + (IsCurrent ? "，当前分集" : ""); }
            }

            internal EpisodeRow(int slot, EpisodeSource source, bool current, bool localMissing)
            {
                Index = slot - 1;
                Number = slot.ToString();
                IsEmpty = source == null && !localMissing;
                FileName = source == null ? localMissing ? "本地视频 · 待补片" : "空位" : source.Label;
                Tooltip = source == null ? FileName : source.FilePath ?? FileName;
                IsCurrent = current;
            }
        }
    }
}

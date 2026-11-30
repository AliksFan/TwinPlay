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
        private readonly Action<PlaybackAction, double, long> request;
        private readonly Action<EpisodePlaylist, bool> edited;
        private readonly Action<string, bool> feedback;
        private PlaybackState state;
        private bool canControl;
        private bool inRoom;
        private int roomGeneration;
        private bool showingEpisodes;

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
                ChooseBilibili(list.SelectedIndex >= 0 ? list.SelectedIndex + 1 : CurrentSlot, replaceOnly: false);
            };
            Find<Button>("ChooseMissingVideo").Click += delegate { ChooseVideos(CurrentSlot); };
            Find<Button>("ChooseMissingBilibili").Click += delegate { ChooseBilibili(CurrentSlot, replaceOnly: true); };
            AttachEpisodeInput();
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
            sources.Clear();
            sources.AddRange(copied);
            InvalidatePickers();
            Changed(CurrentSlot - 1);
        }

        private int CurrentSlot { get { return state == null ? 1 : state.Slot; } }

        public EpisodeSource SourceAt(int slot)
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
            Find<StackPanel>("EpisodeImportActions").Visibility = showingEpisodes ? Visibility.Visible : Visibility.Collapsed;
            Find<ScrollViewer>("RoomSetup").Visibility = !showingEpisodes && !inRoom ? Visibility.Visible : Visibility.Collapsed;
            Find<ScrollViewer>("MemberPane").Visibility = !showingEpisodes && inRoom ? Visibility.Visible : Visibility.Collapsed;
            Find<StackPanel>("RoomDetails").Visibility = !showingEpisodes && inRoom ? Visibility.Visible : Visibility.Collapsed;
            Find<TextBlock>("Feedback").Visibility = showingEpisodes ? Visibility.Collapsed : Visibility.Visible;
        }

        public void SetState(PlaybackState next)
        {
            var previous = state;
            state = next;
            if (previous == null || previous.Slot != next.Slot)
                RefreshRows(new[] { next.Slot - 1 });
            // An extent update from another member should not release an active pointer gesture.
            else if (previous.LastSlot != next.LastSlot && gesture == null)
                RefreshRows(SelectedIndices());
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
            bool importing = slot == 0;
            int room = roomGeneration;
            var dialog = new OpenFileDialog
            {
                Title = importing ? "批量选入视频（替换本机分集表）" : "为第 " + slot + " 集选择本地视频",
                Filter = "视频文件|" + string.Join(";", VideoExtensions.Select(extension => "*" + extension)) + "|所有文件|*.*",
                Multiselect = importing,
                CheckFileExists = true
            };
            if (dialog.ShowDialog(window) != true || room != roomGeneration)
                return;
            if (importing)
            {
                Import(dialog.FileNames);
                return;
            }

            Replace(slot, new EpisodeSource(dialog.FileName));
        }

        private void ChooseBilibili(int slot, bool replaceOnly)
        {
            int room = roomGeneration;
            var dialog = BilibiliDialog.Show(window, slot, SourceAt(slot), replaceOnly);
            if (room != roomGeneration || dialog.Result == null)
                return;
            if (dialog.Replace)
            {
                Replace(slot, dialog.Result[0]);
                return;
            }
            if (dialog.Result.Length > EpisodePlaylist.MaxSlots - sources.Count)
            {
                feedback("本机分集表最多支持 " + EpisodePlaylist.MaxSlots + " 格。", true);
                return;
            }
            int first = sources.Count;
            sources.AddRange(dialog.Result);
            ShowSidebar(true);
            Changed(first);
        }

        private void Replace(int slot, EpisodeSource source)
        {
            while (sources.Count < slot)
                sources.Add(null);
            sources[slot - 1] = source;
            Changed(slot - 1, slot == CurrentSlot);
        }

        private void Import(IEnumerable<string> files)
        {
            var sorted = files.Take(EpisodePlaylist.MaxSlots + 1).ToArray();
            if (sorted.Length == 0 || sorted.Length > EpisodePlaylist.MaxSlots)
            {
                feedback(sorted.Length == 0 ? "没有选中可导入的视频。" :
                    "本机分集表最多支持 " + EpisodePlaylist.MaxSlots + " 格。", true);
                return;
            }

            Array.Sort(sorted, CompareNames);
            sources.Clear();
            sources.AddRange(sorted.Select(path => new EpisodeSource(path)));
            Changed(CurrentSlot - 1);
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
            return selected.Any(index => SourceAt(index + 1) != null);
        }

        private void ClearSelected(int[] selected)
        {
            if (!CanClear(selected))
                return;
            foreach (int index in selected)
                if (index < sources.Count)
                    sources[index] = null;
            Changed(selected);
        }

        private bool CanInsert(int[] selected)
        {
            return selected.Length > 0 && Math.Max(sources.Count, selected.Last() + 1) < EpisodePlaylist.MaxSlots;
        }

        private void InsertGap(int[] selected)
        {
            if (!CanInsert(selected))
                return;
            int index = selected.Last() + 1;
            while (sources.Count < index)
                sources.Add(null);
            sources.Insert(index, null);
            Changed(index);
        }

        private void MoveSelected(int[] selected, int boundary)
        {
            if (selected.Length == 0)
                return;

            // Room-only rows are empty until a local edit actually places a source there.
            var moving = selected.Select(index => SourceAt(index + 1)).ToArray();
            int destination = boundary - selected.Count(index => index < boundary);
            int remainingCount = list.Items.Count - selected.Length;
            destination = Math.Max(0, Math.Min(destination, remainingCount));
            var movingIndices = new HashSet<int>(selected);
            var reordered = Enumerable.Range(0, list.Items.Count).Where(index => !movingIndices.Contains(index))
                .Select(index => SourceAt(index + 1)).ToList();
            reordered.InsertRange(destination, moving);
            int lastSource = reordered.FindLastIndex(source => source != null);
            int length = Math.Max(sources.Count, lastSource + 1);
            if (selected[0] < sources.Count)
                length = Math.Max(length, destination + moving.Length);
            reordered.RemoveRange(length, reordered.Count - length);
            var newSelection = Enumerable.Range(destination, moving.Length).ToArray();

            if (reordered.SequenceEqual(sources))
            {
                SelectIndices(newSelection);
                FocusRow(destination);
                return;
            }
            sources.Clear();
            sources.AddRange(reordered);
            Changed(newSelection);
        }

        private bool CanSwitch(int[] selected)
        {
            if (selected.Length != 1 || !canControl || state == null)
                return false;
            int slot = selected[0] + 1;
            if (slot > state.LastSlot || slot == state.Slot)
                return false;
            var source = SourceAt(slot);
            return inRoom || source != null && source.IsAvailable;
        }

        private void SwitchSelected(int[] selected)
        {
            if (CanSwitch(selected))
                request(PlaybackAction.SwitchEpisode, selected[0] + 1, state.EpisodeRun);
        }

        private void Changed(int selected, bool reopen = false)
        {
            Changed(new[] { selected }, reopen);
        }

        private void Changed(int[] selected, bool reopen = false)
        {
            RefreshRows(selected, focusSelection: true);
            feedback("", false);
            edited(Playlist, reopen);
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

        private int RowCount { get { return Math.Max(sources.Count, state == null ? 1 : state.LastSlot); } }

        private void RefreshRows(int[] selected, bool focusSelection = false)
        {
            int extent = RowCount;
            bool focused = list.IsKeyboardFocusWithin || episodeMenu.IsKeyboardFocusWithin;
            int focusedIndex = RowIndex(Keyboard.FocusedElement as DependencyObject);
            EndEpisodeGesture();
            list.ItemsSource = Enumerable.Range(1, extent)
                .Select(slot => new EpisodeRow(slot, SourceAt(slot), slot == CurrentSlot)).ToArray();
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
            public bool IsCurrent { get; private set; }
            public bool IsEmpty { get; private set; }
            public string AccessibleName
            {
                get { return "第 " + Number + " 格，" + FileName + (IsCurrent ? "，当前分集" : ""); }
            }

            internal EpisodeRow(int slot, EpisodeSource source, bool current)
            {
                Index = slot - 1;
                Number = slot.ToString();
                IsEmpty = source == null;
                FileName = source == null ? "空位" : source.Label;
                IsCurrent = current;
            }
        }
    }
}

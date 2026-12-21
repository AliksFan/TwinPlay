using System;
using System.Collections.Generic;
using System.ComponentModel;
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
        public event Action GuideEdited;

        private void NotifyGuideEdited()
        {
            if (GuideEdited != null)
                GuideEdited();
        }

        private static readonly string[] VideoExtensions =
            { ".mp4", ".m4v", ".mov", ".wmv", ".avi", ".mpeg", ".mpg", ".mkv", ".webm", ".ts", ".m2ts", ".flv" };
        private readonly Window window;
        private double? fullscreenScrollOffset;
        private Action cancelFullscreenScrollRestore;
        private readonly List<EpisodeSource> sources = new List<EpisodeSource>();
        private readonly ListBox list;
        private readonly EpisodeLibrary library = new EpisodeLibrary();
        private readonly Action<PlaybackAction, double, long> request;
        private readonly Action<EpisodePlaylist, bool, int> edited;
        private readonly Action<string, bool> feedback;
        private readonly Action<ContextMenu> trackShortcutMenu;
        private PlaybackState state;
        private bool canControl;
        private bool inRoom;
        private int roomGeneration;
        private bool showingEpisodes;
        private bool checkingCurrentRow;
        private bool lastListVisible, lastRowVisible, lastFillVisible;
        public Action<bool, bool, bool> CurrentRowVisibilityChanged { private get; set; }
        public Func<bool> RequireWebView { private get; set; }
        private bool clearSoloLast;
        public bool SoloCurrentWasRemoved { get { return !inRoom && clearSoloLast; } }

        private enum BilibiliTarget { Append, CurrentMissing, SelectedSlot }

        public EpisodePanel(Window window, Action<PlaybackAction, double, long> request,
            Action<EpisodePlaylist, bool, int> edited, Action<string, bool> feedback, Action<ContextMenu> trackShortcutMenu = null)
        {
            this.window = window;
            this.request = request;
            this.edited = edited;
            this.feedback = feedback;
            this.trackShortcutMenu = trackShortcutMenu;
            list = Find<ListBox>("EpisodeList");

            Find<Button>("ShowEpisodes").Click += delegate { ToggleSidebar(true); };
            Find<Button>("CloseSidebar").Click += delegate { CloseSidebar(); };
            Find<Button>("ImportFiles").Click += delegate { ChooseImportMode(); };
            Find<Button>("OpenBilibili").Click += delegate
            {
                ChooseBilibili(list.SelectedIndex >= 0 ? list.SelectedIndex + 1 : CurrentSlot, BilibiliTarget.Append);
            };
            Find<Button>("ChooseMissingVideo").Click += delegate { ChooseVideos(CurrentSlot); };
            Find<Button>("ChooseMissingBilibili").Click += delegate { ChooseBilibili(CurrentSlot, BilibiliTarget.CurrentMissing); };
            Find<Button>("OpenEndedEpisodes").Click += delegate { ShowSidebar(true); };
            Find<Button>("LocateCurrentEpisode").Click += delegate
            {
                int index = CurrentSlot - 1;
                if (index < list.Items.Count)
                    list.ScrollIntoView(list.Items[index]);
            };
            Find<Grid>("EpisodePane").IsVisibleChanged += delegate
            {
                if (list.IsVisible)
                    QueueCinemaNames();
                else
                {
                    fullscreenScrollOffset = null;
                    CancelFullscreenScrollRestore();
                    UpdateEpisodeLocator();
                }
                QueueEpisodeLocator();
            };
            list.AddHandler(Button.ClickEvent, new RoutedEventHandler(OnEpisodeRowAction));
            list.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, args) =>
            {
                if (args.VerticalChange != 0 || args.ExtentHeightChange != 0 || args.ViewportHeightChange != 0)
                {
                    QueueCinemaNames();
                    QueueEpisodeLocator();
                }
            }));
            AttachEpisodeInput();
            AttachPlaylistActions();
            TryLibraryOperation("无法读取本机分集表。", () => sources.AddRange(library.LoadCurrent()));
            RefreshRows(new[] { 0 });
        }

        private T Find<T>(string name) where T : FrameworkElement
        {
            return (T)window.FindName(name);
        }

        public EpisodeLibrary.SoloResume LoadSoloResume()
        {
            EpisodeLibrary.SoloResume resume = null;
            TryLibraryOperation("无法读取独看进度。", () => resume = library.LoadSoloResume(sources.ToArray()));
            return resume;
        }

        public void SaveSoloResume(int slot, double position)
        {
            var source = PersonalSourceAt(slot);
            TryLibraryOperation("无法保存独看进度。", () => library.SaveSoloResume(slot, source, position));
        }

        public EpisodePlaylist Playlist { get { return EpisodePlaylist.FromSources(sources); } }

        public void UseSharedPlaylist(EpisodePlaylist playlist)
        {
            var copied = playlist.CopySources();
            if (copied.Length == sources.Count && copied.Zip(sources, (incoming, existing) =>
                incoming == null ? existing == null : existing != null && existing.Offset == 0 &&
                    existing.MatchesUrl(incoming.Url)).All(matches => matches))
            {
                if (undoEpisodeEdit == null)
                    ShowEpisodeResult("本机分集表已一致。");
                return;
            }
            int localSlots = copied.Count(source => source == null);
            string notice = "已同步 " + copied.Length + " 格到本机";
            if (localSlots != 0)
                notice += "，" + localSlots + " 格待补片";
            ReplacePlaylist(copied, archive: true, undoNotice: notice);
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

        public void SetRoomAccess(bool shared, bool allowed, bool reconnecting = false)
        {
            if (inRoom != shared)
            {
                InvalidatePickers();
                ClearEpisodeUndo();
                clearSoloLast = false;
                if (!shared)
                    foreach (var source in sources)
                        if (source != null)
                            source.Offset = 0;
            }
            bool changedRoom = inRoom != shared;
            bool changedControl = allowed != canControl;
            if (changedControl && InCinema)
            {
                cinemaAccessRevision++;
                if (!allowed)
                    InvalidateCinemaUndo(reconnecting ? "连接已中断，不能撤销上次共享编辑。" :
                        "已失去共享分集编辑权限，不能撤销。");
            }
            inRoom = shared;
            canControl = allowed;
            if (changedRoom || changedControl)
            {
                UpdateEpisodeListName();
                RefreshRows(SelectedIndices());
            }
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
            bool showRoom = !showingEpisodes && inRoom;
            Find<Border>("MembersPanel").Width = showRoom ? 350 : 320;
            var title = Find<TextBlock>("SidebarTitle");
            title.Text = showingEpisodes ? "分集" : "房间";
            title.Visibility = showRoom ? Visibility.Collapsed : Visibility.Visible;
            Find<StackPanel>("RoomHeader").Visibility = showRoom ? Visibility.Visible : Visibility.Collapsed;
            Find<Grid>("RoomSetupPanel").Visibility = !showingEpisodes && !inRoom ? Visibility.Visible : Visibility.Collapsed;
            Find<ScrollViewer>("MemberPane").Visibility = showRoom ? Visibility.Visible : Visibility.Collapsed;
            Find<TextBlock>("JoinPlaylistHint").Visibility = sources.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            var feedbackText = Find<TextBlock>("Feedback");
            feedbackText.Visibility = !showingEpisodes && !string.IsNullOrEmpty(feedbackText.Text)
                ? Visibility.Visible : Visibility.Collapsed;
            var notice = Find<TextBlock>("EpisodeNotice");
            notice.Visibility = showingEpisodes && notice.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        public void SetState(PlaybackState next)
        {
            var previous = state;
            state = next;
            if (previous != null && previous.EpisodeRun != next.EpisodeRun)
                clearSoloLast = false;
            ApplyViewing(next, previous);
            UpdateEpisodeMenu();
        }

        public void OpenRoomPanel(bool keepOpen)
        {
            if (keepOpen)
                ShowSidebar(false);
            else
                ToggleSidebar(false);
        }

        public void OpenEpisodePanel()
        {
            ShowSidebar(true);
        }

        private void ToggleSidebar(bool showEpisodes)
        {
            if (Find<Border>("MembersPanel").IsVisible && showingEpisodes == showEpisodes)
                CloseSidebar();
            else
                ShowSidebar(showEpisodes);
        }

        public void PreserveFullscreenScroll(bool entering)
        {
            CancelFullscreenScrollRestore();
            var scroll = list.IsVisible ? VisualChild<ScrollViewer>(list) : null;
            if (entering)
            {
                fullscreenScrollOffset = scroll == null ? (double?)null : scroll.VerticalOffset;
                return;
            }
            var offset = fullscreenScrollOffset;
            fullscreenScrollOffset = null;
            // A taller viewport can clamp the offset at the end of the list. Wait for the
            // restored viewport before applying the old offset, unless the viewer scrolled.
            if (scroll == null || !offset.HasValue || offset.Value - scroll.VerticalOffset < 0.5 ||
                Math.Abs(scroll.VerticalOffset - scroll.ScrollableHeight) >= 0.5)
                return;

            ScrollChangedEventHandler restore = (sender, args) =>
            {
                if (args.OriginalSource != scroll || args.ViewportHeightChange >= 0 || scroll.ViewportHeight <= 0)
                    return;
                CancelFullscreenScrollRestore();
                scroll.ScrollToVerticalOffset(offset.Value);
            };
            cancelFullscreenScrollRestore = () => scroll.ScrollChanged -= restore;
            scroll.ScrollChanged += restore;
        }

        private void CancelFullscreenScrollRestore()
        {
            if (cancelFullscreenScrollRestore == null)
                return;
            cancelFullscreenScrollRestore();
            cancelFullscreenScrollRestore = null;
        }

        public void CloseSidebar()
        {
            Find<Border>("MembersPanel").Visibility = Visibility.Collapsed;
        }

        private void ShowSidebar(bool showEpisodes)
        {
            showingEpisodes = showEpisodes;
            Find<Grid>("EpisodePane").Visibility = showEpisodes ? Visibility.Visible : Visibility.Collapsed;
            UpdateRoomPanel();
            Find<Border>("MembersPanel").Visibility = Visibility.Visible;
            if (showEpisodes && list.SelectedItem != null)
                list.ScrollIntoView(list.SelectedItem);
        }

        private void ChooseVideos(int slot, bool append = false)
        {
            if (InShortVideo)
                return;
            bool importing = slot == 0;
            bool cinema = InCinema;
            var table = cinema ? Cinema : null;
            long localId = cinema && table.At(slot).Source.Kind == EpisodeKind.Local ? table.At(slot).Id : 0;
            if (cinema && localId == 0 && !(importing ? canControl : CanSetCinema(slot)))
                return;
            var original = SourceAt(slot);
            int room = roomGeneration;
            var dialog = new OpenFileDialog
            {
                FileName = original != null && original.FilePath != null && !original.IsAvailable ? original.Label : "",
                Title = importing ? append ? "追加本地视频到末尾" : "选择本地视频" :
                    "为第 " + slot + " 格选择本地视频",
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
                Import(dialog.FileNames, append);
            else if (cinema)
                SetCinemaSource(slot, new EpisodeSource(dialog.FileName));
            else
                Replace(slot, new EpisodeSource(dialog.FileName), locating: original != null &&
                    original.FilePath != null && !original.IsAvailable && ReferenceEquals(original, SourceAt(slot)));
        }

        private void ChooseBilibili(int slot, BilibiliTarget target)
        {
            if (InShortVideo)
                return;
            bool cinema = InCinema;
            if (cinema && (!canControl || (target != BilibiliTarget.Append && !CanSetCinema(slot))))
                return;
            if (RequireWebView != null && !RequireWebView())
                return;
            var table = cinema ? Cinema : null;
            int room = roomGeneration;
            long? episodeRun = state == null ? (long?)null : state.EpisodeRun;
            var existing = SourceAt(slot);
            var result = BilibiliDialog.Show(window, existing, target == BilibiliTarget.Append ? 0 : slot,
                InCinema ? CaptureCinemaSources() : sources.ToArray(), allowAppendAll: target != BilibiliTarget.SelectedSlot);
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

        private void Replace(int slot, EpisodeSource source, bool locating = false)
        {
            var replacement = new EpisodeSource[Math.Max(sources.Count, slot)];
            sources.CopyTo(replacement);
            replacement[slot - 1] = source;
            ChangeSources(replacement, new[] { slot - 1 }, reopen: slot == CurrentSlot, locating: locating);
        }

        private void Import(IEnumerable<string> files, bool append)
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
            if (append)
            {
                if (InCinema)
                    AppendCinemaSources(replacement);
                else if (replacement.Length > EpisodePlaylist.MaxSlots - sources.Count)
                    SetEpisodeNotice("追加后会超过 " + EpisodePlaylist.MaxSlots + " 格。", true);
                else
                    ChangeSources(sources.Concat(replacement), new[] { sources.Count });
                return;
            }
            string notice = "已载入 " + replacement.Length + " 格";
            if (InCinema)
                ReplaceCinemaPlaylist(replacement, archive: true, notice: notice, undoable: Cinema.Length != 0);
            else
                ReplacePlaylist(replacement, archive: true, undoNotice: sources.Count == 0 ? null : notice);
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
            int cleared = 0;
            foreach (int index in selected)
            {
                if (index >= replacement.Length || replacement[index] == null)
                    continue;
                replacement[index] = null;
                cleared++;
            }
            if (ChangeSources(replacement, selected, undoNotice: "已设为空位 · " + cleared + " 格"))
                NotifyGuideEdited();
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
                list.ScrollIntoView(list.Items[destination]);
                return;
            }
            if (ChangeSources(reordered, newSelection, followSource: true))
                NotifyGuideEdited();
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
            return selected.Length == 1 && CanSwitchSlot(selected[0] + 1);
        }

        private bool CanSwitchSlot(int slot)
        {
            if (!canControl || state == null)
                return false;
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

        private bool ReplacePlaylist(IEnumerable<EpisodeSource> replacement, bool archive, bool joining = false,
            bool followSource = false, string undoNotice = null)
        {
            return ChangeSources(replacement, new[] { CurrentSlot - 1 }, archive: archive, replaceTable: true, joining: joining,
                followSource: followSource, undoNotice: undoNotice);
        }

        private bool ChangeSources(IEnumerable<EpisodeSource> replacement, int[] selected, bool reopen = false,
            bool archive = false, bool replaceTable = false, bool joining = false, bool followSource = false,
            string undoNotice = null, bool locating = false, EpisodeLibrary.Snapshot undoExpected = null)
        {
            var next = replacement.ToArray();
            var old = sources.ToArray();
            var current = PersonalSourceAt(CurrentSlot);
            var newCurrent = CurrentSlot <= next.Length ? next[CurrentSlot - 1] : null;
            bool affectsCurrent = inRoom && !joining && undoExpected == null && !locating && current != null &&
                !ReferenceEquals(current, newCurrent);
            int destination = !inRoom && followSource && current != null ? Array.IndexOf(next, current) + 1 : 0;
            var previous = archive ? EpisodeLibrary.Snapshot.Capture(old) : null;
            var snapshot = EpisodeLibrary.Snapshot.Capture(next);
            const string failedUndo = "本机分集表已变化或无法保存，未能撤销。";
            bool saved = TryLibraryOperation(undoExpected == null ? "无法保存本机分集表。" : failedUndo,
                () => library.Save(snapshot, previous, undoExpected));
            if (!saved && !joining)
                return false;
            if (replaceTable)
                InvalidatePickers();
            clearSoloLast = !inRoom && undoExpected == null && newCurrent == null && destination == 0 &&
                !next.Skip(CurrentSlot).Any(source => source != null) && (current != null || clearSoloLast);
            ClearEpisodeUndo();
            sources.Clear();
            sources.AddRange(next);
            RefreshRows(selected);
            if (saved)
                SetEpisodeNotice("");
            // The joined room publishes the guest's adopted playlist after installing its first playback state.
            if (!joining)
            {
                feedback("", false);
                edited(Playlist, reopen, destination);
                SelectIndices(selected);
            }
            if (affectsCurrent || undoNotice != null)
            {
                string impact = affectsCurrent ? "正在看的格已换片" : null;
                string result = undoNotice == null ? impact : impact == null ? undoNotice : undoNotice + " · " + impact;
                ShowEpisodeResult(result, () =>
                {
                    if (ChangeSources(old, selected, undoExpected: snapshot))
                        ShowEpisodeResult("已撤销，原分集表已恢复。");
                    else
                        ShowEpisodeResult(failedUndo);
                });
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

        private void RefreshRows(int[] selected)
        {
            int extent = RowCount;
            UpdatePlaylistActions();
            EndEpisodeGesture();
            list.ItemsSource = Enumerable.Range(1, extent).Select(slot =>
            {
                var source = SourceAt(slot);
                bool local = InCinema && Cinema.At(slot).Source.Kind == EpisodeKind.Local;
                bool canFill = (source == null || !source.IsAvailable) && (!InCinema || local || CanSetCinema(slot));
                var row = new EpisodeRow(slot, source, local, canFill, inRoom);
                UpdateRowPlayback(row);
                return row;
            }).ToArray();
            SelectIndices(selected);
            if (list.IsVisible && list.SelectedIndex >= 0)
                list.ScrollIntoView(list.SelectedItem);
            QueueCinemaNames();
            QueueEpisodeLocator();
        }

        private bool HasCurrentEpisode
        {
            get { return InCinema ? viewing.CurrentCinemaEntryId != 0 : sources.Count > 0 || inRoom; }
        }

        private void QueueEpisodeLocator()
        {
            if (checkingCurrentRow)
                return;
            checkingCurrentRow = true;
            list.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                checkingCurrentRow = false;
                UpdateEpisodeLocator();
            }));
        }

        private void UpdateEpisodeLocator()
        {
            bool listVisible = list.IsVisible;
            var container = listVisible && HasCurrentEpisode && ReadViewport()
                ? list.ItemContainerGenerator.ContainerFromIndex(CurrentSlot - 1) as ListBoxItem : null;
            bool rowVisible = IsWithinEpisodeViewport(container, wholeElement: false);
            var content = rowVisible ? VisualChild<ContentPresenter>(container) : null;
            var fill = content == null || content.ContentTemplate == null ? null :
                content.ContentTemplate.FindName("FillEpisodeRow", content) as Button;
            bool fillVisible = IsWithinEpisodeViewport(fill, wholeElement: true);
            Find<Button>("LocateCurrentEpisode").Visibility = listVisible && HasCurrentEpisode && !rowVisible
                ? Visibility.Visible : Visibility.Collapsed;
            if (listVisible == lastListVisible && rowVisible == lastRowVisible && fillVisible == lastFillVisible)
                return;
            lastListVisible = listVisible;
            lastRowVisible = rowVisible;
            lastFillVisible = fillVisible;
            var changed = CurrentRowVisibilityChanged;
            if (changed != null)
                changed(listVisible, rowVisible, fillVisible);
        }

        private bool IsWithinEpisodeViewport(FrameworkElement element, bool wholeElement)
        {
            if (element == null || !element.IsVisible || element.ActualHeight <= 0 || !viewport.IsAncestorOf(element))
                return false;
            var bounds = element.TransformToAncestor(viewport).TransformBounds(new Rect(element.RenderSize));
            return wholeElement ? bounds.Top >= -0.5 && bounds.Bottom <= viewport.ActualHeight + 0.5 :
                bounds.Top + bounds.Height / 2 >= 0 && bounds.Top + bounds.Height / 2 < viewport.ActualHeight;
        }

        private void UpdateRowPlayback(EpisodeRow row)
        {
            row.SetPlayback(HasCurrentEpisode && row.Index + 1 == CurrentSlot,
                state != null && state.Playing, !row.IsEmpty && CanSwitchSlot(row.Index + 1));
        }

        private void UpdatePlaybackRows(int previousSlot)
        {
            QueueEpisodeLocator();
            if (previousSlot >= 1 && previousSlot != CurrentSlot && previousSlot <= list.Items.Count)
                UpdateRowPlayback((EpisodeRow)list.Items[previousSlot - 1]);
            if (CurrentSlot >= 1 && CurrentSlot <= list.Items.Count)
                UpdateRowPlayback((EpisodeRow)list.Items[CurrentSlot - 1]);
        }

        public sealed class EpisodeRow : INotifyPropertyChanged
        {
            public event PropertyChangedEventHandler PropertyChanged;
            public int Index { get; private set; }
            public string Number { get; private set; }
            public string FileName { get; private set; }
            public string Tooltip { get; private set; }
            public bool IsCurrent { get { return CurrentStatus != null; } }
            public string CurrentStatus { get; private set; }
            public bool IsEmpty { get; private set; }
            public string SourceLabel { get; private set; }
            public bool HasSourceLabel { get { return SourceLabel != null; } }
            public bool CanFill { get; private set; }
            public bool CanPlay { get; private set; }
            public string FillAction { get; private set; }
            public string FillHint { get; private set; }
            public string PlayAction { get; private set; }
            public string AccessibleName
            {
                get { return "第 " + Number + " 格，" + FileName + (IsCurrent ? "，" + CurrentStatus + "，当前分集" : ""); }
            }

            internal EpisodeRow(int slot, EpisodeSource source, bool localMissing, bool canFill, bool inRoom)
            {
                Index = slot - 1;
                Number = slot.ToString();
                IsEmpty = source == null && !localMissing;
                FileName = source == null ? localMissing ? "本地视频 · 待补片" : "空位" :
                    source.IsWeb ? ReadableWebName(source) : source.Label;
                bool lost = source != null && source.FilePath != null && !source.IsAvailable;
                SourceLabel = lost ? "找不到文件" : source != null && source.IsWeb ? source.IsBangumi ? "番剧" : "B 站" : null;
                Tooltip = source == null ? FileName : source.FilePath ?? source.Label;
                FillAction = lost ? "重新定位" : "补片";
                FillHint = FillAction + " · 第 " + Number + " 格";
                PlayAction = (inRoom ? "全房切到第 " : "播放第 ") + Number + " 格";
                CanFill = canFill;
            }

            private static string ReadableWebName(EpisodeSource source)
            {
                string title = source.Title ?? source.ShowTitle;
                return source.PartLabel + " · " + (title ?? (source.IsBangumi ? "B 站番剧" : "B 站投稿"));
            }

            internal void RefreshWebName(EpisodeSource source)
            {
                string label = ReadableWebName(source);
                if (FileName == label)
                    return;
                FileName = label;
                Tooltip = source.Label;
                Notify("FileName");
                Notify("Tooltip");
                Notify("AccessibleName");
            }

            internal void SetPlayback(bool current, bool playing, bool canPlay)
            {
                string status = !current ? null : CanFill || IsEmpty || SourceLabel == "找不到文件" ? "当前缺片" :
                    playing ? "正在播放" : "已暂停";
                if (CurrentStatus != status)
                {
                    CurrentStatus = status;
                    Notify("CurrentStatus");
                    Notify("IsCurrent");
                    Notify("AccessibleName");
                }
                if (CanPlay != canPlay)
                {
                    CanPlay = canPlay;
                    Notify("CanPlay");
                }
            }

            private void Notify(string property)
            {
                if (PropertyChanged != null)
                    PropertyChanged(this, new PropertyChangedEventArgs(property));
            }
        }
    }
}

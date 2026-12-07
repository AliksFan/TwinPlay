using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace TwinPlay
{
    internal sealed partial class EpisodePanel
    {
        private readonly Dictionary<long, EpisodeSource> cinemaSources = new Dictionary<long, EpisodeSource>();
        private RoomViewingState viewing;
        private Action<CinemaCommand, Action<CinemaResult, long>> editCinema;
        private Action cinemaFileChanged;
        private EpisodeSource[] cinemaSeedSources;

        private bool InCinema { get { return viewing != null && viewing.Mode == RoomMode.Cinema; } }
        private bool InShortVideo { get { return viewing != null && viewing.Mode == RoomMode.ShortVideo; } }
        private CinemaPlaylist Cinema { get { return viewing.Cinema; } }

        public void AttachCinema(Action<CinemaCommand, Action<CinemaResult, long>> edit, Action fileChanged)
        {
            editCinema = edit;
            cinemaFileChanged = fileChanged;
        }

        public EpisodePlaylist CaptureCinemaSeed()
        {
            cinemaSeedSources = sources.Select(source => source == null ? null : source.CopyWithOffset()).ToArray();
            return EpisodePlaylist.FromCinemaSources(cinemaSeedSources);
        }

        public void ResetCinemaSession()
        {
            cinemaSources.Clear();
            cinemaSeedSources = null;
        }

        private void ApplyViewing(PlaybackState next, PlaybackState previous)
        {
            var oldViewing = viewing;
            var nextViewing = next.Viewing;
            bool wasCinema = InCinema;
            bool wasShort = InShortVideo;
            var selection = SelectedIndices();
            bool changedPlaylist = nextViewing != null &&
                (oldViewing == null || oldViewing.Cinema.Version != nextViewing.Cinema.Version);
            viewing = nextViewing;

            if (changedPlaylist)
            {
                var retained = new HashSet<long>(Cinema.CopyEntries().Select(entry => entry.Id));
                foreach (long id in cinemaSources.Keys.Where(id => !retained.Contains(id)).ToArray())
                    cinemaSources.Remove(id);
                if (InCinema && !wasCinema && cinemaSeedSources != null)
                {
                    for (int index = 0; index < Math.Min(Cinema.Length, cinemaSeedSources.Length); index++)
                    {
                        var entry = Cinema.At(index + 1);
                        var personal = cinemaSeedSources[index];
                        if (entry.Id != 0 && personal != null &&
                            entry.Source.Equals(EpisodeReference.FromCinemaSource(personal)))
                            cinemaSources[entry.Id] = personal;
                    }
                }
            }
            if (InCinema && !wasCinema)
                cinemaSeedSources = null;

            bool changedMode = wasCinema != InCinema || wasShort != InShortVideo;
            if (changedMode)
            {
                InvalidatePickers();
                Find<Button>("ShowEpisodes").Visibility = InShortVideo ? Visibility.Collapsed : Visibility.Visible;
                AutomationProperties.SetName(list, InCinema ? "共享分集表" : "本机分集表");
                if (InShortVideo && showingEpisodes && Find<Border>("MembersPanel").IsVisible)
                    ShowSidebar(false);
                SetEpisodeNotice("");
                UpdateRoomPanel();
            }

            if (changedMode)
                RefreshRows(new[] { next.Slot - 1 });
            else if (InCinema && changedPlaylist)
            {
                var selectedIds = new HashSet<long>(selection.Select(index => oldViewing.Cinema.At(index + 1).Id)
                    .Where(id => id != 0));
                var retainedSelection = Enumerable.Range(0, Cinema.Length)
                    .Where(index => selectedIds.Contains(Cinema.At(index + 1).Id)).ToArray();
                RefreshRows(retainedSelection.Length == 0 ? new[] { next.Slot - 1 } : retainedSelection);
            }
            else if (previous == null || previous.Slot != next.Slot)
                RefreshRows(new[] { next.Slot - 1 });
            else if (previous.LastSlot != next.LastSlot && gesture == null)
                RefreshRows(selection);

            if (InCinema && (viewing.CinemaFinished || oldViewing != null && oldViewing.CinemaFinished))
                SetEpisodeNotice(viewing.CinemaFinished ? "分集已播完" : "");
        }

        private EpisodeSource CinemaSourceAt(int slot)
        {
            var entry = Cinema.At(slot);
            if (entry.Id == 0)
                return null;
            EpisodeSource source;
            if (!cinemaSources.TryGetValue(entry.Id, out source) && entry.Source.IsShareable)
            {
                source = entry.Source.ToLocalSource();
                cinemaSources.Add(entry.Id, source);
            }
            return source;
        }

        private int FindCinemaSlot(long id) { return viewing == null ? 0 : Cinema.SlotOf(id); }

        private void BindCinemaSource(long id, EpisodeSource source)
        {
            cinemaSources[id] = source;
            int slot = FindCinemaSlot(id);
            if (InCinema && slot != 0)
                RefreshCinemaBindings(id == viewing.CurrentCinemaEntryId);
        }

        private void RefreshCinemaBindings(bool includesCurrent)
        {
            RefreshRows(SelectedIndices());
            if (includesCurrent)
                cinemaFileChanged();
        }

        private bool CanSetCinema(int slot)
        {
            return InCinema && canControl && slot >= 1 && slot <= Math.Min(Cinema.Length + 1, EpisodePlaylist.MaxSlots);
        }

        private bool CanMoveCinema(int[] selected, int direction)
        {
            return canControl && selected.Length > 0 &&
                (direction < 0 ? selected[0] > 0 : selected.Last() + 1 < Cinema.Length);
        }

        private bool CheckCinemaTable(CinemaPlaylist expected)
        {
            if (!InCinema || !canControl)
                return false;
            if (Cinema.Version == expected.Version)
                return true;
            ShowCinemaFeedback("共享分集表已变化，请核对后重试。", true);
            return false;
        }

        private void SetCinemaSource(int slot, EpisodeSource source)
        {
            if (!CanSetCinema(slot))
                return;
            var entries = Cinema.CopyEntries();
            Array.Resize(ref entries, Math.Max(entries.Length, slot));
            entries[slot - 1] = NewCinemaEntry(source);
            SubmitCinemaLayout(entries, new[] { source }, selection: new[] { slot - 1 });
        }

        private void AppendCinemaSources(EpisodeSource[] additions)
        {
            if (additions.Length > EpisodePlaylist.MaxSlots - Cinema.Length)
            {
                ShowCinemaFeedback("共享分集表最多支持 " + EpisodePlaylist.MaxSlots + " 格。", true);
                return;
            }
            int first = Cinema.Length;
            ShowSidebar(true);
            SubmitCinemaLayout(Cinema.CopyEntries().Concat(additions.Select(NewCinemaEntry)).ToArray(), additions,
                selection: new[] { first });
        }

        private void InsertCinemaGap(int index)
        {
            var entries = Cinema.CopyEntries().ToList();
            entries.Insert(Math.Min(index, entries.Count), default(CinemaEntry));
            SubmitCinemaLayout(entries.ToArray(), selection: new[] { index });
        }

        private void MoveCinema(int[] selected, int boundary)
        {
            if (!canControl || selected.Length == 0 || selected.Last() >= Cinema.Length)
                return;
            var entries = Cinema.CopyEntries();
            int destination;
            var reordered = MoveLayout(entries, selected, boundary, out destination);
            var selection = Enumerable.Range(destination, selected.Length).ToArray();
            if (entries.SequenceEqual(reordered))
                SelectIndices(selection);
            else
                SubmitCinemaLayout(reordered.ToArray(), selection: selection);
        }

        private void ClearCinemaSlots(int[] selected)
        {
            var entries = Cinema.CopyEntries();
            foreach (int index in selected.Where(index => index < entries.Length))
                entries[index] = default(CinemaEntry);
            SubmitCinemaLayout(entries, selection: selected);
        }

        private EpisodeSource[] CaptureCinemaSources()
        {
            return Enumerable.Range(1, Cinema.Length).Select(slot =>
                CinemaSourceAt(slot) ?? (Cinema.At(slot).Source.Kind == EpisodeKind.Local ? new EpisodeSource((string)null) : null))
                .ToArray();
        }

        private static CinemaEntry NewCinemaEntry(EpisodeSource source)
        {
            return new CinemaEntry(0, EpisodeReference.FromCinemaSource(source));
        }

        private static string CinemaSourceKey(EpisodeSource source)
        {
            return source.IsWeb ? source.Url : "local:" + (source.FilePath ?? "").ToUpperInvariant();
        }

        private void ReplaceCinemaPlaylist(EpisodeSource[] replacement, bool archive, string notice = null)
        {
            if (!InCinema || !canControl)
                return;
            var before = CaptureCinemaSources();
            var entries = new CinemaEntry[replacement.Length];
            var retained = new HashSet<long>();
            // Prefer the original position for repeated sources, then match each remaining occurrence once.
            for (int index = 0; index < Math.Min(before.Length, replacement.Length); index++)
            {
                if (before[index] == null || replacement[index] == null ||
                    CinemaSourceKey(before[index]) != CinemaSourceKey(replacement[index]))
                    continue;
                entries[index] = Cinema.At(index + 1);
                retained.Add(entries[index].Id);
            }
            var reusable = Enumerable.Range(0, before.Length)
                .Where(index => before[index] != null && !retained.Contains(Cinema.At(index + 1).Id))
                .GroupBy(index => CinemaSourceKey(before[index]))
                .ToDictionary(group => group.Key, group => new Queue<int>(group));
            var newSources = new List<EpisodeSource>();
            for (int index = 0; index < replacement.Length; index++)
            {
                var source = replacement[index];
                if (source == null || entries[index].Id != 0)
                    continue;
                Queue<int> matches;
                if (reusable.TryGetValue(CinemaSourceKey(source), out matches) && matches.Count > 0)
                    entries[index] = Cinema.At(matches.Dequeue() + 1);
                else
                {
                    entries[index] = NewCinemaEntry(source);
                    newSources.Add(source);
                }
            }
            SubmitCinemaLayout(entries, newSources.ToArray(), archive ? EpisodeLibrary.Snapshot.Capture(before) : null,
                notice: notice);
        }

        private void OrderCinema()
        {
            var before = CaptureCinemaSources();
            List<EpisodeSource> ordered;
            if (!EpisodeOrdering.TryOrder(before, out ordered))
            {
                ShowCinemaFeedback("整理后会超过 " + EpisodePlaylist.MaxSlots + " 格，已保留原表。", true);
                return;
            }
            var bySource = new Dictionary<EpisodeSource, long>();
            for (int index = 0; index < before.Length; index++)
                if (before[index] != null)
                    bySource.Add(before[index], Cinema.At(index + 1).Id);
            var entries = ordered.Select(source => source == null ? default(CinemaEntry) :
                new CinemaEntry(bySource[source], default(EpisodeReference))).ToArray();
            SubmitCinemaLayout(entries, archive: EpisodeLibrary.Snapshot.Capture(before),
                notice: "已整理 " + ordered.Count + " 格。");
        }

        private void SubmitCinemaLayout(CinemaEntry[] entries, EpisodeSource[] newSources = null,
            EpisodeLibrary.Snapshot archive = null, int[] selection = null, string notice = null)
        {
            if (!InCinema || !canControl)
                return;
            if (newSources != null && newSources.Any(source => NewCinemaEntry(source).Source.Kind == EpisodeKind.Missing))
            {
                ShowCinemaFeedback("有片源无法加入共享分集表。", true);
                return;
            }
            var table = Cinema;
            int room = roomGeneration;
            long current = viewing.CurrentCinemaEntryId;
            long? confirmed = null;
            if (current != 0 && !entries.Any(entry => entry.Id == current))
            {
                confirmed = state.EpisodeRun;
                if (!ConfirmCinemaClear() || room != roomGeneration || !CheckCinemaTable(table))
                    return;
            }
            var command = CinemaCommand.Layout(table.Version, entries, confirmed);
            editCinema(command, (result, firstId) =>
            {
                if (result != CinemaResult.Applied || room != roomGeneration || !InCinema)
                    return;
                if (firstId != 0 && newSources != null)
                {
                    for (int i = 0; i < newSources.Length; i++)
                        if (!newSources[i].IsLocalPlaceholder)
                            cinemaSources[firstId + i] = newSources[i];
                    // A guest applies the broadcast before its acknowledgement. The host has queued its own
                    // broadcast and will pick up these bindings when that state arrives.
                    if (Cinema.Version == table.Version + 1)
                        RefreshCinemaBindings(viewing.CurrentCinemaEntryId >= firstId &&
                            viewing.CurrentCinemaEntryId - firstId < newSources.Length);
                }
                if (archive != null && !TryLibraryOperation("共享分集已更新，但无法写入历史。", () => cinemaLibrary.Save(null, archive)))
                    return;
                list.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (room != roomGeneration || !InCinema || Cinema.Version != table.Version + 1)
                        return;
                    if (selection != null && !confirmed.HasValue)
                        SelectIndices(selection);
                    if (notice != null && !viewing.CinemaFinished)
                        SetEpisodeNotice(notice);
                }));
            });
        }

        public void ShowCinemaFeedback(string message, bool error)
        {
            if (InCinema)
                SetEpisodeNotice(message, error);
            feedback(message, error);
        }

        private bool ConfirmCinemaClear()
        {
            var content = new StackPanel { Margin = new Thickness(20), Resources = window.Resources };
            content.Children.Add(new TextBlock
            {
                Text = "当前集正在播放，是否删除？", FontSize = 17, FontWeight = FontWeights.SemiBold
            });
            var actions = new StackPanel
            {
                Margin = new Thickness(0, 16, 0, 0), Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            var cancel = new Button { Content = "取消", IsCancel = true, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
            var confirm = new Button { Content = "删除当前集", Foreground = (Brush)window.FindResource("EpisodeError") };
            AutomationProperties.SetAutomationId(cancel, "CancelCinemaClear");
            AutomationProperties.SetAutomationId(confirm, "ConfirmCinemaClear");
            actions.Children.Add(cancel);
            actions.Children.Add(confirm);
            content.Children.Add(actions);
            var dialog = new Window
            {
                Owner = window, Title = "删除当前集", Content = content, Width = 370, SizeToContent = SizeToContent.Height,
                Background = window.Background, Foreground = window.Foreground, ShowInTaskbar = false,
                ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            dialog.SourceInitialized += delegate
            {
                WindowController.UseDarkTitleBar(new System.Windows.Interop.WindowInteropHelper(dialog).Handle);
            };
            confirm.Click += delegate { dialog.DialogResult = true; };
            return dialog.ShowDialog() == true;
        }

    }
}

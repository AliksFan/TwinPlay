using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using ShortPick = TwinPlay.ShortChannelRotation.Candidate;

namespace TwinPlay
{
    internal sealed partial class WindowController
    {
        private readonly ShortSourcePreferences shortSources = new ShortSourcePreferences();
        private readonly Dictionary<DouyinChannel, DouyinFeed> douyinFeeds = new Dictionary<DouyinChannel, DouyinFeed>();
        private BilibiliShortFeed biliFeed;
        private Canvas shortFeedMount;
        private ShortFlight shortFlight;
        private Guid lastAutomaticShort;
        private readonly Queue<KeyValuePair<long, bool>> shortInputs = new Queue<KeyValuePair<long, bool>>();
        private bool shortPumpScheduled;
        private bool shortNavigationApplied;
        private Guid shortNavigation;
        private long shortNavigationSelection;
        private long shortNavigationRevision;
        private bool shortNavigationForward;
        private string shortBiliUrl;
        private EpisodeSource shortBiliSource;
        private static readonly Geometry ShortLoopIcon = Geometry.Parse(
            "M4,8 A4,4 0 0 1 8,4 H16 M13,1 L16,4 13,7 M16,12 A4,4 0 0 1 12,16 H4 M7,13 L4,16 7,19 M9,10 L11,8 V12");
        private static readonly Geometry ShortAutoAdvanceIcon = Geometry.Parse(
            "M5,10 L10,5 15,10 M5,6 L10,1 15,6 M10,5 V18");

        private sealed class ShortFlight
        {
            public readonly CancellationTokenSource Cancellation = new CancellationTokenSource();
            public readonly long Selection;
            public readonly long Revision;
            public readonly Guid Automatic;
            public readonly bool StartedWithWork;
            public Guid SendToken;
            public ShortPick Pick;
            public ShortSource[] Skipped;
            public bool ReservationRejected;
            public bool ReceivedApplied;
            public bool WaitingForReservation;
            public TaskCompletionSource<bool> Result;
            public TaskCompletionSource<bool> SourcesChanged = NewShortSignal();

            public ShortFlight(long selection, long revision, Guid automatic, bool startedWithWork)
            {
                Selection = selection;
                Revision = revision;
                Automatic = automatic;
                StartedWithWork = startedWithWork;
            }
        }

        private static TaskCompletionSource<bool> NewShortSignal()
        {
            return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private void AttachShortVideos()
        {
            var mount = Get<Grid>("VideoArea");
            shortFeedMount = new Canvas
            {
                Width = 1, Height = 1, HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Hidden, IsHitTestVisible = false
            };
            mount.Children.Add(shortFeedMount);
            biliFeed = new BilibiliShortFeed(mount);
            shortRotation = new ShortChannelRotation(ReadShortSource);
            shortRotation.Updated += ConsiderShortReservation;
            AttachStartupShortPreload();
            Get<Button>("ShowShortSources").Click += delegate { ShowShortSourceSettings(); };
            Get<Button>("ShortNext").Click += delegate { StartManualShort(); };
            Get<Button>("ShortPrevious").Click += delegate { NavigateShort(false); };
            Get<Button>("StartShortRoom").Click += delegate { StartManualShort(); };
            Get<Button>("RetryShortSource").Click += delegate { StartManualShort(); };
            Get<Button>("ShortEnding").Click += delegate
            {
                if (CanSetShortEnding)
                    ChangeShortEnding(ActiveShort.EndBehavior == ShortEndBehavior.Loop
                        ? ShortEndBehavior.AutoAdvance : ShortEndBehavior.Loop);
            };
            Get<RadioButton>("ShortLoop").Checked += delegate { ChangeShortEnding(ShortEndBehavior.Loop); };
            Get<RadioButton>("ShortAutoNext").Checked += delegate { ChangeShortEnding(ShortEndBehavior.AutoAdvance); };
            player.ShortSwipe += NavigateShort;
            player.SocialNavigationChanged += UpdateShortControls;
            player.ShortForegroundReady += ConsiderShortReservation;
            window.Closed += delegate
            {
                shortRotation.Updated -= ConsiderShortReservation;
                shortRotation.Updated -= ConsiderStartupShortPreload;
                EndStartupShortPreload();
                CancelShortFlight();
                ResetShortReservations();
                biliFeed.Dispose();
                ClearDouyinFeeds();
            };
        }

        private void ClearDouyinFeeds()
        {
            foreach (var feed in douyinFeeds.Values)
            {
                if (feed.View != null)
                    shortFeedMount.Children.Remove(feed.View);
                feed.Dispose();
            }
            douyinFeeds.Clear();
        }

        private void CancelShortForProfileChange()
        {
            var flight = shortFlight;
            if (flight != null && flight.SendToken == Guid.Empty && flight.Automatic != Guid.Empty)
                lastAutomaticShort = Guid.Empty;
            shortInputs.Clear();
            shortNavigation = Guid.Empty;
            CancelUnpublishedShort();
        }

        private void ChangeShortEnding(ShortEndBehavior behavior)
        {
            if (updatingModeChoices || !CanSetShortEnding)
                return;
            if (solo != null)
            {
                if (solo.SetShortEndBehavior(behavior))
                    SetPlaybackState(solo.Playback);
            }
            else if (host != null)
                host.SetShortEndBehavior(behavior);
        }

        private ShortVideoState ActiveShort
        {
            get { return roomViewing != null && roomViewing.Mode == RoomMode.ShortVideo ? roomViewing.Short : null; }
        }

        private bool CanLeadShort
        {
            get { return !closing && ActiveShort != null && viewingCanControl && !guestReconnecting &&
                (solo != null || host != null || guest != null); }
        }

        private bool CanSetShortEnding
        {
            get { return CanLeadShort && (solo != null || host != null); }
        }

        private bool ShortAcceptancePending
        {
            get { return shortAcceptedSelection != 0 && ActiveShort != null && ActiveShort.Selection == shortAcceptedSelection; }
        }

        private void UpdateShortControls()
        {
            var active = ActiveShort;
            bool isShort = active != null;
            Get<Button>("ShowShortSources").Visibility = isShort ? Visibility.Visible : Visibility.Collapsed;
            var next = Get<Button>("ShortNext");
            var previous = Get<Button>("ShortPrevious");
            bool canLead = CanLeadShort;
            bool hasWork = isShort && active.Work != null;
            bool canStep = canLead && hasWork && !player.IsReadingWorkComments;
            bool earliest = canLead && AtEarliestShort;
            bool busy = shortFlight != null || ShortAcceptancePending || shortNavigation != Guid.Empty;
            next.Visibility = previous.Visibility = canLead && hasWork ? Visibility.Visible : Visibility.Collapsed;
            next.IsEnabled = canStep;
            previous.IsEnabled = canStep && (!earliest || busy || shortInputs.Count != 0);
            player.SetShortNavigationAccess(canLead);
            AutomationProperties.SetName(previous, earliest ? "上一条，已是最早一条" : "上一条");
            player.SetShortStepHints(earliest ? "已经是最早的一条" : "上一条（下划或向上滚动）",
                "下一条（上划或向下滚动）");
            AutomationProperties.SetName(next, "下一条");
            RefreshShortSourceNotice();

            var ending = Get<Button>("ShortEnding");
            bool canSetEnding = CanSetShortEnding;
            ending.Visibility = canSetEnding ? Visibility.Visible : Visibility.Collapsed;
            ending.IsEnabled = canSetEnding;
            bool autoAdvance = isShort && active.EndBehavior == ShortEndBehavior.AutoAdvance;
            Get<Path>("ShortEndingIcon").Data = autoAdvance ? ShortAutoAdvanceIcon : ShortLoopIcon;
            string label = autoAdvance ? "自动上划" : "单条循环";
            string hint = autoAdvance ? "自动上划 · 点击切换为单条循环" : "单条循环 · 点击切换为自动上划";
            ending.ToolTip = hint;
            AutomationProperties.SetName(ending, label);
            AutomationProperties.SetHelpText(ending, hint);
            Get<StackPanel>("ShortEndingOptions").Visibility = canSetEnding && host != null
                ? Visibility.Visible : Visibility.Collapsed;
            ToolTipService.SetShowOnDisabled(next, true);
            ToolTipService.SetShowOnDisabled(previous, true);
        }

        private void ApplyShortViewing(RoomViewingState previous)
        {
            var active = ActiveShort;
            if (active == null || !CanLeadShort)
                CancelShortInputs();
            else if (shortNavigation != Guid.Empty && shortNavigationApplied && active.Selection != shortNavigationSelection)
            {
                shortNavigation = Guid.Empty;
                ScheduleShortInputs();
            }
            if (shortFlight != null && (active == null || !CanLeadShort || shortFlight.Selection != active.Selection ||
                shortFlight.Automatic != Guid.Empty && shortFlight.Automatic != active.AutomaticRequestId))
                CancelUnpublishedShort();
            if (active == null)
            {
                lastAutomaticShort = Guid.Empty;
                shortBiliUrl = null;
                shortBiliSource = null;
                SetShortSourceNotice(null);
                player.CloseViewingFlyout(Get<Button>("ShowShortSources"));
                return;
            }

            var old = previous == null || previous.Mode != RoomMode.ShortVideo ? null : previous.Short;
            if (old == null || old.Selection != active.Selection || old.LastManualLeaderId != active.LastManualLeaderId ||
                old.EndStatus != active.EndStatus)
            {
                switch (active.EndStatus)
                {
                    case ShortEndStatus.AwaitingWork:
                        SetShortSourceNotice(solo != null ? "正在取下一条。" : "正在等待上次带刷成员取下一条。");
                        break;
                    case ShortEndStatus.LeaderUnavailable:
                        SetShortSourceNotice("上次带刷成员暂不可用。");
                        break;
                    case ShortEndStatus.FeedUnavailable:
                        if (shortSourceNotice == null)
                            SetShortSourceNotice(solo != null ? "暂时没有推荐作品，可调整来源。" :
                                "上次带刷成员没有取到作品。", retry: true);
                        break;
                    default:
                        SetShortSourceNotice(null);
                        break;
                }
            }
        }

        private EpisodeSource ResolveShortBilibili()
        {
            var active = ActiveShort;
            var work = active == null ? null : active.Work;
            string url = work == null ? null : work.Url;
            if (url != shortBiliUrl)
            {
                shortBiliUrl = url;
                shortBiliSource = work == null ? null : work.ToBilibiliSource();
            }
            return shortBiliSource;
        }

        private void StartManualShort() { NavigateShort(true); }

        private void NavigateShort(bool forward)
        {
            if (player.IsReadingWorkComments)
                return;
            if (!CanLeadShort)
                return;
            shortInputs.Enqueue(new KeyValuePair<long, bool>(ActiveShort.Selection, forward));
            if (shortFlight != null && shortFlight.Automatic != Guid.Empty)
                CancelUnpublishedShort();
            RoomLog.Write("SHORT_INPUT direction=" + (forward ? "next" : "previous") +
                " selection=" + ActiveShort.Selection + " queued=" + shortInputs.Count);
            ScheduleShortInputs();
        }

        private void ScheduleShortInputs()
        {
            if (shortPumpScheduled || shortInputs.Count == 0)
                return;
            shortPumpScheduled = true;
            window.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
            {
                shortPumpScheduled = false;
                if (!CanLeadShort || shortInputs.Count == 0 || shortNavigation != Guid.Empty ||
                    shortFlight != null || ShortAcceptancePending || AwaitingShortRecent)
                    return;
                RunShortInput(shortInputs.Dequeue().Value);
                UpdateShortControls();
                ScheduleShortInputs();
            }));
        }

        private void CancelShortInputs()
        {
            shortInputs.Clear();
            shortNavigation = Guid.Empty;
            CancelShortFlight();
        }

        private void DiscardShortInputsBefore(long selection)
        {
            while (shortInputs.Count != 0 && shortInputs.Peek().Key < selection)
                shortInputs.Dequeue();
        }

        private void FenceShortInputs(ShortReservations snapshot)
        {
            if (!snapshot.HasLookahead)
                return;
            var flight = shortFlight;
            if (flight != null && flight.SendToken != Guid.Empty && flight.SendToken == snapshot.ChangeToken &&
                snapshot.ChangeActor == ShortSelf)
                ReceiveShortResult(flight.SendToken, ShortResult.Applied);
            if (snapshot.ChangeActor == ShortSelf && shortNavigation != Guid.Empty && shortNavigation == snapshot.ChangeToken)
                ReceiveShortResult(shortNavigation, ShortResult.Applied);
            if (snapshot.ChangeActor == Guid.Empty || snapshot.ChangeActor == ShortSelf)
                return;
            DiscardShortInputsBefore(snapshot.Selection);
            if (shortNavigation != Guid.Empty && shortNavigationSelection < snapshot.Selection)
                shortNavigation = Guid.Empty;
            if (shortFlight != null && shortFlight.Selection < snapshot.Selection)
                CancelUnpublishedShort();
        }

        private void RunShortInput(bool forward)
        {
            var active = ActiveShort;
            if (active.Work == null)
            {
                if (forward)
                    StartManualShortFlight();
                else
                    SetShortSourceNotice("开始刷后可回看上一条。");
                return;
            }
            if (!forward && AtEarliestShort)
            {
                SetShortSourceNotice("已经是最早的一条。");
                return;
            }
            if (solo == null && host == null && !guest.SupportsShortHistory)
            {
                if (forward)
                    StartManualShortFlight();
                else
                    SetShortSourceNotice("房主版本暂不支持回看上一条。");
                return;
            }

            var token = Guid.NewGuid();
            shortNavigation = token;
            shortNavigationSelection = active.Selection;
            shortNavigationRevision = playback.Revision;
            shortNavigationForward = forward;
            shortNavigationApplied = false;
            SetShortSourceNotice(null);
            if (solo != null)
            {
                var result = solo.MoveShortHistory(id, active.Selection, forward, shortNavigationRevision, token);
                if (result == ShortResult.Applied)
                    SetPlaybackState(solo.Playback);
                ReceiveShortResult(token, result);
            }
            else if (host != null)
                ReceiveShortResult(token, host.MoveShortHistory(active.Selection, forward, shortNavigationRevision, token));
            else if (guest.MoveShortHistory(token, active.Selection, forward, shortNavigationRevision))
                ExpireShortNavigation(token);
            else
                ReceiveShortResult(token, ShortResult.Stale);
        }

        private async void ExpireShortNavigation(Guid token)
        {
            await Task.Delay(TimeSpan.FromSeconds(8));
            if (shortNavigation == token)
            {
                shortNavigation = Guid.Empty;
                shortInputs.Clear();
                UpdateShortControls();
                SetShortSourceNotice("房间暂未回应，可再次尝试。", retry: shortNavigationForward);
            }
        }

        private void CompleteShortNavigation(ShortResult result, bool forward, long selection, long revision)
        {
            if (result == ShortResult.Applied)
            {
                if (forward)
                    player.CloseViewingFlyout(Get<Button>("ShowShortSources"));
                return;
            }
            if (ActiveShort == null || ActiveShort.Selection != selection || !CanLeadShort)
                return;
            if (result == ShortResult.Unavailable && forward)
                StartManualShortFlight(revision);
            else if (result == ShortResult.Unavailable)
                SetShortSourceNotice("已经是最早的一条。");
            else
                SetShortSourceNotice(result == ShortResult.Forbidden ? "当前没有短视频控制权。" : "房间状态已更新，请再试一次。",
                    retry: forward && result != ShortResult.Forbidden);
        }

        private void StartManualShortFlight(long? revision = null)
        {
            if (!CanLeadShort || shortFlight != null || ShortAcceptancePending || !RequireWebView())
                return;
            if (AvailableShortSources().Length == 0)
            {
                SetShortSourceNotice(ShortSourcePrompt());
                if (sourceSettings == null || !sourceSettings.IsVisible)
                    ShowShortSourceSettings();
                return;
            }
            StartShortFlight(Guid.Empty, revision);
        }

        private void ConsiderAutomaticShort()
        {
            if (!CanLeadShort || shortFlight != null || ShortAcceptancePending || shortInputs.Count != 0 ||
                shortNavigation != Guid.Empty || AwaitingShortRecent || !webViewRuntime.State.CanUseWebView)
                return;
            var active = ActiveShort;
            if (active.EndStatus != ShortEndStatus.AwaitingWork || active.LastManualLeaderId != ShortSelf ||
                active.AutomaticRequestId == Guid.Empty || active.AutomaticRequestId == lastAutomaticShort)
                return;
            lastAutomaticShort = active.AutomaticRequestId;
            StartShortFlight(lastAutomaticShort);
        }

        private async void StartShortFlight(Guid automatic, long? revision = null)
        {
            var flight = new ShortFlight(ActiveShort.Selection, revision ?? playback.Revision, automatic, ActiveShort.Work != null);
            shortFlight = flight;
            SetShortSourceNotice(null);
            UpdateShortControls();
            RoomLog.Write("SHORT_PICK_START selection=" + flight.Selection + " automatic=" + (automatic != Guid.Empty));
            try
            {
                var pick = await FindShortPick(flight);
                if (!IsCurrentFlight(flight))
                    return;
                if (pick != null && IsShortSourceEnabled(pick.Source) && shortRotation.IsUsable(pick, ActiveShort.Work, RecentShortWorks))
                {
                    flight.Pick = pick;
                    RoomLog.Write("SHORT_PICK_READY selection=" + flight.Selection + " source=" + pick.Source +
                        " skipped=" + string.Join(",", flight.Skipped) + " url=" + pick.Work.Url);
                    bool reserved = IsAnnouncedShortPick(pick, flight.Selection);
                    await SubmitShortFlight(flight, pick.Work, reserved ? pick.Token : Guid.Empty);
                    if (flight.ReservationRejected && IsCurrentFlight(flight) && IsShortSourceEnabled(pick.Source) &&
                        shortRotation.IsUsable(pick, ActiveShort.Work, RecentShortWorks))
                        await SubmitShortFlight(flight, pick.Work);
                }
                else
                {
                    if (flight.Automatic == Guid.Empty)
                        shortInputs.Clear();
                    var ordered = AvailableShortSources();
                    SetShortSourceNotice(ShortReadNotice(ordered), retry: ordered.Length != 0);
                    if (automatic != Guid.Empty)
                        await SubmitShortFlight(flight, null);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (shortFlight == flight)
                {
                    shortFlight = null;
                    UpdateShortControls();
                    ScheduleShortInputs();
                    ConsiderAutomaticShort();
                    if (solo != null && player.ShortMemoryPressure && shortFlight == null)
                        SuspendSoloShortFeeds();
                    ConsiderShortReservation();
                }
                flight.Cancellation.Dispose();
            }
        }

        private bool IsCurrentFlight(ShortFlight flight)
        {
            return shortFlight == flight && !flight.Cancellation.IsCancellationRequested && CanLeadShort &&
                flight.Selection == ActiveShort.Selection &&
                (flight.Automatic == Guid.Empty || flight.Automatic == ActiveShort.AutomaticRequestId);
        }

        private async Task SubmitShortFlight(ShortFlight flight, ShortWork work, Guid reservation = default(Guid))
        {
            flight.SendToken = Guid.NewGuid();
            flight.ReservationRejected = false;
            flight.WaitingForReservation = reservation != Guid.Empty;
            if (solo != null)
            {
                var before = solo.Playback;
                var result = flight.WaitingForReservation ? solo.UseShortReservation(id, flight.Selection, reservation,
                    flight.Automatic, flight.Revision, excludeRecent: true, requestToken: flight.SendToken) : work == null ?
                    solo.FailShortAdvance(id, flight.Selection, flight.Automatic, flight.Revision) :
                    solo.PublishShortWork(id, flight.Selection, work, flight.Automatic, flight.Revision, excludeRecent: true, token: flight.SendToken);
                ReceiveShortResult(flight.SendToken, result);
                if (solo.Playback != before)
                    SetPlaybackState(solo.Playback);
                return;
            }
            if (host != null)
            {
                var result = flight.WaitingForReservation ? host.UseShortReservation(flight.Selection, reservation, flight.Automatic, flight.Revision, flight.SendToken) :
                    work == null ? host.FailShortAdvance(flight.Selection, flight.Automatic, flight.Revision) :
                    host.PublishShortWork(flight.Selection, work, flight.Automatic, flight.Revision, flight.SendToken);
                ReceiveShortResult(flight.SendToken, result);
                return;
            }
            var session = guest;
            flight.Result = NewShortSignal();
            bool queued = flight.WaitingForReservation ?
                session.UseShortReservation(flight.SendToken, flight.Selection, reservation, flight.Automatic, flight.Revision) :
                work == null ? session.FailShortAdvance(flight.SendToken, flight.Selection, flight.Automatic, flight.Revision) :
                session.PublishShortWork(flight.SendToken, flight.Selection, work, flight.Automatic, flight.Revision);
            if (!queued)
            {
                if (flight.WaitingForReservation)
                {
                    flight.ReservationRejected = true;
                    return;
                }
                if (IsCurrentFlight(flight))
                    SetShortSourceNotice("当前连接无法提交短视频，恢复连接后可重试。", retry: true);
                return;
            }
            var timeout = Task.Delay(TimeSpan.FromSeconds(8), flight.Cancellation.Token);
            if (await Task.WhenAny(flight.Result.Task, timeout) == timeout && !timeout.IsCanceled && shortFlight == flight)
            {
                if (IsCurrentFlight(flight) && (flight.Pick == null || !flight.Pick.Invalidated))
                    SetShortSourceNotice("尚未收到上划结果，请核对房间正在播放的作品。");
                // The request may still be adopted. Keep its receipt eligible to advance the source cursor.
                shortInputs.Clear();
                await Task.WhenAny(flight.Result.Task, Task.Delay(Timeout.Infinite, flight.Cancellation.Token));
            }
        }

        private void ReceiveShortResult(Guid token, ShortResult result)
        {
            if (shortNavigation == token)
            {
                shortNavigationApplied = result == ShortResult.Applied;
                if (!shortNavigationApplied || ActiveShort == null || ActiveShort.Selection != shortNavigationSelection)
                    shortNavigation = Guid.Empty;
                if (result == ShortResult.Stale || result == ShortResult.Forbidden)
                    DiscardShortInputsBefore(shortNavigationSelection + 1);
                UpdateShortControls();
                if (shortNavigationApplied && shortNavigationForward)
                    player.CompleteGuide(GuideTopic.ShortNext);
                CompleteShortNavigation(result, shortNavigationForward, shortNavigationSelection, shortNavigationRevision);
                ScheduleShortInputs();
                ConsiderAutomaticShort();
                return;
            }
            var flight = shortFlight;
            if (flight == null || flight.SendToken != token || flight.Cancellation.IsCancellationRequested)
                return;
            if (result == ShortResult.Applied && !flight.ReceivedApplied)
            {
                flight.ReceivedApplied = true;
                if (flight.Automatic == Guid.Empty && flight.Pick != null && flight.StartedWithWork)
                    player.CompleteGuide(GuideTopic.ShortNext);
                CommitShortPick(flight);
                if (flight.Pick != null && !flight.Pick.Invalidated && ActiveShort != null &&
                    (ActiveShort.Selection == flight.Selection || ActiveShort.Work != null && ActiveShort.Work.Url == flight.Pick.Work.Url))
                    player.CloseViewingFlyout(Get<Button>("ShowShortSources"));
            }
            else if (result != ShortResult.Applied && IsCurrentFlight(flight) && (flight.Pick == null || !flight.Pick.Invalidated))
            {
                if (result == ShortResult.Unavailable && flight.WaitingForReservation)
                    flight.ReservationRejected = true;
                else
                    SetShortSourceNotice(result == ShortResult.Forbidden ? "你当前没有短视频控制权。" :
                        "当前无法上划，可重试取片。", retry: result != ShortResult.Forbidden);
            }
            if (result != ShortResult.Applied && !flight.ReservationRejected && flight.Automatic == Guid.Empty)
                DiscardShortInputsBefore(flight.Selection + 1);
            if (flight.Result != null)
                flight.Result.TrySetResult(true);
        }

        private void CancelShortFlight()
        {
            var flight = shortFlight;
            if (flight != null)
                flight.Cancellation.Cancel();
        }

        private void CancelUnpublishedShort()
        {
            if (shortFlight != null && shortFlight.SendToken == Guid.Empty)
                CancelShortFlight();
        }

        private async Task<ShortAttempt> ReadShortSource(ShortSource choice, ShortWork current, ShortWork[] recent,
            bool refresh, CancellationToken cancellation)
        {
            if (choice == ShortSource.BilibiliRecommended)
            {
                var result = await biliFeed.NextAsync(BilibiliShortFeed.Recommended,
                    current == null ? null : current.ToBilibiliSource(), cancellation, consume: false,
                    recentUrls: recent.Where(previous => previous.Platform != ShortPlatform.Douyin).Select(previous => previous.Url).ToArray(),
                    refresh: refresh);
                cancellation.ThrowIfCancellationRequested();
                RoomLog.Write("SHORT_FEED source=" + choice + " result=" + result.Status);
                if (result.Status == BilibiliFeedStatus.LoginRequired)
                    bilibiliAccount.Refresh(true);
                var source = result.Source;
                var work = source == null ? null : source.IsBangumi
                    ? ShortWork.Bangumi(source.EpisodeId, Math.Max(1, source.Part)) : ShortWork.Bilibili(source.Bvid, source.Part);
                var miss = result.Status == BilibiliFeedStatus.Empty ? ShortFeedMiss.Empty : result.Status == BilibiliFeedStatus.LoginRequired
                    ? ShortFeedMiss.LoginRequired : ShortFeedMiss.Unavailable;
                return ShortSourceAttempt(work, source == null ? null : source.Title, result.CoverUrl, miss);
            }

            var channel = ToDouyinChannel(choice);
            DouyinFeed feed;
            if (!douyinFeeds.TryGetValue(channel, out feed))
                douyinFeeds.Add(channel, feed = new DouyinFeed());
            if (feed.View == null || feed.View.Parent == null)
            {
                var view = feed.PrepareView();
                view.Width = 1260;
                view.Height = 760;
                shortFeedMount.Children.Add(view);
                refresh = false;
                if (!await feed.OpenAsync(channel))
                {
                    cancellation.ThrowIfCancellationRequested();
                    DouyinFeed assigned;
                    if (douyinFeeds.TryGetValue(channel, out assigned) && assigned == feed)
                    {
                        douyinFeeds.Remove(channel);
                        shortFeedMount.Children.Remove(view);
                        feed.Dispose();
                    }
                    RoomLog.Write("SHORT_FEED source=" + choice + " result=OpenFailed");
                    return new ShortAttempt(null);
                }
            }
            cancellation.ThrowIfCancellationRequested();
            string currentId = current == null ? null : current.DouyinId;
            var recentIds = recent.Where(work => work.Platform == ShortPlatform.Douyin).Select(work => work.DouyinId).ToArray();
            if (refresh)
                RoomLog.Write("SHORT_FEED_REFRESH source=" + choice);
            var resultDouyin = await feed.NextAsync(cancellation, consume: false, currentWorkId: currentId,
                recentWorkIds: recentIds, refresh: refresh);
            cancellation.ThrowIfCancellationRequested();
            RoomLog.Write("SHORT_FEED source=" + choice + " result=" + resultDouyin.Status);
            if (resultDouyin.Status == DouyinFeedStatus.LoginRequired && ShortSourcePreferences.RequiredAccount(choice).HasValue &&
                !cancellation.IsCancellationRequested)
                douyinAccount.Refresh(true);
            return ShortSourceAttempt(resultDouyin.Work == null ? null : ShortWork.Douyin(resultDouyin.Work.Id),
                resultDouyin.Title, resultDouyin.CoverUrl, DouyinFeedMiss(resultDouyin.Status));
        }

        private static ShortFeedMiss DouyinFeedMiss(DouyinFeedStatus status)
        {
            switch (status)
            {
                case DouyinFeedStatus.Empty: return ShortFeedMiss.Empty;
                case DouyinFeedStatus.LoginRequired: return ShortFeedMiss.LoginRequired;
                case DouyinFeedStatus.RateLimited: return ShortFeedMiss.RateLimited;
                default: return ShortFeedMiss.Unavailable;
            }
        }

        private static ShortAttempt ShortSourceAttempt(ShortWork work, string title, string coverUrl, ShortFeedMiss miss)
        {
            if (work != null)
            {
                work = work.WithMetadata(title, coverUrl);
                RoomLog.Write("SHORT_METADATA platform=" + work.Platform + " title=" + (work.Title != null) +
                    " cover=" + (work.CoverUrl != null) + " url=" + work.Url);
            }
            return new ShortAttempt(work, miss);
        }

        private static DouyinChannel ToDouyinChannel(ShortSource source)
        {
            switch (source)
            {
                case ShortSource.DouyinRecommended: return DouyinChannel.Recommend;
                case ShortSource.DouyinFollowing: return DouyinChannel.Following;
                case ShortSource.DouyinNearby: return DouyinChannel.Nearby;
                default: return DouyinChannel.Featured;
            }
        }

    }
}

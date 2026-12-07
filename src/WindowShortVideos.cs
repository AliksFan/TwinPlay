using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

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
        private string shortBiliUrl;
        private EpisodeSource shortBiliSource;
        private StackPanel sourceSettings;
        private ContextMenu shortEndingMenu;

        private sealed class ShortFlight
        {
            public readonly CancellationTokenSource Cancellation = new CancellationTokenSource();
            public readonly long Selection;
            public readonly Guid Automatic;
            public Guid SendToken;
            public ShortPick Pick;
            public bool Accepted;
            public bool ReservationRejected;
            public bool WaitingForReservation;
            public TaskCompletionSource<bool> Result;

            public ShortFlight(long selection, Guid automatic)
            {
                Selection = selection;
                Automatic = automatic;
            }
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
            BilibiliLoginWindow.AccountPageClosed += RefreshBilibiliShortFeed;
            Get<Button>("ShowShortSources").Click += delegate { ShowShortSourceSettings(); };
            Get<Button>("ShortNext").Click += delegate { StartManualShort(); };
            Get<Button>("ShortEnding").Click += delegate { OpenShortEnding(); };
            Get<RadioButton>("ShortLoop").Checked += delegate { ChangeShortEnding(ShortEndBehavior.Loop); };
            Get<RadioButton>("ShortAutoNext").Checked += delegate { ChangeShortEnding(ShortEndBehavior.AutoAdvance); };
            player.ShortSwipe += StartManualShort;
            player.ShortForegroundReady += ConsiderShortReservation;
            window.Closed += delegate
            {
                BilibiliLoginWindow.AccountPageClosed -= RefreshBilibiliShortFeed;
                CancelShortFlight();
                ResetShortReservations();
                biliFeed.Dispose();
                ClearDouyinFeeds();
            };
        }

        private void RefreshBilibiliShortFeed()
        {
            CancelShortForProfileChange();
            biliFeed.Reset();
            InvalidateShortMedia(ShortPlatform.Bilibili);
        }

        private void ClearDouyinFeeds()
        {
            foreach (var feed in douyinFeeds.Values)
            {
                shortFeedMount.Children.Remove(feed.View);
                feed.Dispose();
            }
            douyinFeeds.Clear();
        }

        private void RefreshDouyinShortFeeds()
        {
            CancelShortForProfileChange();
            ClearDouyinFeeds();
            InvalidateShortMedia(ShortPlatform.Douyin);
        }

        private void CancelShortForProfileChange()
        {
            var flight = shortFlight;
            if (flight != null && flight.SendToken == Guid.Empty && flight.Automatic != Guid.Empty)
                lastAutomaticShort = Guid.Empty;
            CancelUnpublishedShort();
        }

        private void ChangeShortEnding(ShortEndBehavior behavior)
        {
            if (!updatingModeChoices && host != null && roomViewing != null && roomViewing.Mode == RoomMode.ShortVideo)
                host.SetShortEndBehavior(behavior);
        }

        private ShortVideoState ActiveShort
        {
            get { return roomViewing != null && roomViewing.Mode == RoomMode.ShortVideo ? roomViewing.Short : null; }
        }

        private bool CanLeadShort
        {
            get { return !closing && ActiveShort != null && viewingCanControl && !guestReconnecting && (host != null || guest != null); }
        }

        private void UpdateShortControls()
        {
            var active = ActiveShort;
            bool isShort = active != null;
            Get<Button>("ShowShortSources").Visibility = isShort ? Visibility.Visible : Visibility.Collapsed;
            var next = Get<Button>("ShortNext");
            next.Visibility = isShort ? Visibility.Visible : Visibility.Collapsed;
            next.IsEnabled = CanLeadShort && shortFlight == null;
            player.SetShortNextHint(!CanLeadShort ? "跟随观看，获得控制权后可上划" : "上划或向下滚动看下一条");
            Get<TextBlock>("ShortNextLabel").Text = shortFlight == null ? "下一条" : "取片中…";
            AutomationProperties.SetName(next, Get<TextBlock>("ShortNextLabel").Text);

            var ending = Get<Button>("ShortEnding");
            ending.Visibility = isShort ? Visibility.Visible : Visibility.Collapsed;
            ending.IsEnabled = isShort && host != null;
            ending.Content = isShort && active.EndBehavior == ShortEndBehavior.AutoAdvance ? "自动上划" : "单条循环";
            ending.ToolTip = host == null ? "房主可设置播完后的行为" : "播完以后";
            ToolTipService.SetShowOnDisabled(next, true);
            ToolTipService.SetShowOnDisabled(ending, true);
            if (!ending.IsEnabled && shortEndingMenu != null)
                shortEndingMenu.IsOpen = false;
        }

        private void ApplyShortViewing(RoomViewingState previous)
        {
            var active = ActiveShort;
            if (shortFlight != null && (active == null || !CanLeadShort || shortFlight.Selection != active.Selection ||
                shortFlight.Automatic != Guid.Empty && shortFlight.Automatic != active.AutomaticRequestId))
                CancelUnpublishedShort();
            if (active == null)
            {
                lastAutomaticShort = Guid.Empty;
                shortBiliUrl = null;
                shortBiliSource = null;
                player.CloseViewingFlyout(Get<Button>("ShowShortSources"));
                return;
            }

            var old = previous == null ? null : previous.Short;
            if (old == null || old.EndStatus != active.EndStatus)
            {
                switch (active.EndStatus)
                {
                    case ShortEndStatus.AwaitingWork:
                        ShowFeedback("正在从上次带刷成员的来源获取下一条。");
                        break;
                    case ShortEndStatus.LeaderUnavailable:
                        ShowFeedback("上次带刷成员暂不可用。可由其他有控制权的成员上划。", true);
                        break;
                    case ShortEndStatus.FeedUnavailable:
                        ShowFeedback("上次带刷成员的来源暂时无法取片，可手动上划继续。", true);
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

        private void StartManualShort()
        {
            if (!CanLeadShort || shortFlight != null)
                return;
            if (shortSources.Rotation().Length == 0)
            {
                ShowFeedback("先在「我的来源」选择至少一个频道。");
                ShowShortSourceSettings();
                return;
            }
            StartShortFlight(Guid.Empty);
        }

        private void ConsiderAutomaticShort()
        {
            if (!CanLeadShort || shortFlight != null)
                return;
            var active = ActiveShort;
            var self = host != null ? id : guest.Id;
            if (active.EndStatus != ShortEndStatus.AwaitingWork || active.LastManualLeaderId != self ||
                active.AutomaticRequestId == Guid.Empty || active.AutomaticRequestId == lastAutomaticShort)
                return;
            lastAutomaticShort = active.AutomaticRequestId;
            StartShortFlight(lastAutomaticShort);
        }

        private async void StartShortFlight(Guid automatic)
        {
            var flight = new ShortFlight(ActiveShort.Selection, automatic);
            shortFlight = flight;
            UpdateShortControls();
            RoomLog.Write("SHORT_PICK_START selection=" + flight.Selection + " automatic=" + (automatic != Guid.Empty));
            try
            {
                var pick = ownShortPick;
                if (pick != null && IsAnnouncedShortPick(pick, flight.Selection))
                {
                    flight.Pick = pick;
                    await SubmitShortFlight(flight, pick.Work, pick.Token);
                    if (!flight.ReservationRejected || !IsCurrentFlight(flight))
                        return;
                    flight.SendToken = Guid.Empty;
                    WithdrawShortPick();
                    pick = null;
                }
                if (pick == null)
                    pick = await FindShortPick(true);
                if (!IsCurrentFlight(flight))
                    return;
                if (pick != null && pick.Work != null)
                {
                    flight.Pick = pick;
                    // A slow recommendation still takes the ordinary room publication path.
                    await SubmitShortFlight(flight, pick.Work);
                }
                else
                {
                    ShowFeedback(pick == null ? "没有可用的短视频来源。" : pick.Message, true);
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
                    ConsiderAutomaticShort();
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
            if (host != null)
            {
                var result = flight.WaitingForReservation ? host.UseShortReservation(flight.Selection, reservation, flight.Automatic) :
                    work == null ? host.FailShortAdvance(flight.Selection, flight.Automatic) :
                    host.PublishShortWork(flight.Selection, work, flight.Automatic);
                ReceiveShortResult(flight.SendToken, result);
                return;
            }
            var session = guest;
            flight.Result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool queued = flight.WaitingForReservation ? session.UseShortReservation(flight.SendToken, flight.Selection, reservation, flight.Automatic) :
                work == null ? session.FailShortAdvance(flight.SendToken, flight.Selection, flight.Automatic) :
                session.PublishShortWork(flight.SendToken, flight.Selection, work, flight.Automatic);
            if (!queued)
            {
                if (flight.WaitingForReservation)
                {
                    flight.ReservationRejected = true;
                    return;
                }
                ShowFeedback("当前连接无法提交短视频。", true);
                return;
            }
            var timeout = Task.Delay(TimeSpan.FromSeconds(8), flight.Cancellation.Token);
            if (await Task.WhenAny(flight.Result.Task, timeout) == timeout && !timeout.IsCanceled && shortFlight == flight)
                ShowFeedback("尚未收到上划结果，请核对房间正在播放的作品。", true);
        }

        private void ReceiveShortResult(Guid token, ShortResult result)
        {
            var flight = shortFlight;
            if (flight == null || flight.SendToken != token)
                return;
            if (result == ShortResult.Applied)
            {
                CommitShortPick(flight);
            }
            else if (result == ShortResult.Unavailable && flight.WaitingForReservation)
                flight.ReservationRejected = true;
            else if (result == ShortResult.Stale)
                ShowFeedback("房间已切换作品，此次上划已失效。");
            else
                ShowFeedback(result == ShortResult.Forbidden ? "你当前没有短视频控制权。" : "当前无法上划。", true);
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

        private sealed class ShortAttempt
        {
            public readonly ShortWork Work;
            public readonly string Message;
            public ShortAttempt(ShortWork work, string message)
            {
                Work = work;
                Message = message;
            }
        }

        private async Task<ShortAttempt> ReadShortSource(ShortSource choice, ShortWork current, CancellationToken cancellation)
        {
            if (choice == ShortSource.BilibiliRecommended)
            {
                var result = await biliFeed.NextAsync(BilibiliShortFeed.Recommended,
                    current == null ? null : current.ToBilibiliSource(), cancellation, consume: false);
                RoomLog.Write("SHORT_FEED source=" + choice + " result=" + result.Status);
                var source = result.Source;
                var work = source == null ? null : source.IsBangumi
                    ? ShortWork.Bangumi(source.EpisodeId, Math.Max(1, source.Part)) : ShortWork.Bilibili(source.Bvid, source.Part);
                return new ShortAttempt(work, result.Message);
            }

            var channel = ToDouyinChannel(choice);
            if (!DouyinFeed.SupportsRotation(channel))
                return new ShortAttempt(null, "该抖音频道暂不能用于同看。");
            DouyinFeed feed;
            if (!douyinFeeds.TryGetValue(channel, out feed))
            {
                feed = new DouyinFeed();
                var view = feed.View;
                view.Width = 1260;
                view.Height = 760;
                shortFeedMount.Children.Add(view);
                douyinFeeds.Add(channel, feed);
                if (!await feed.OpenAsync(channel))
                {
                    string error = feed.Error;
                    DouyinFeed assigned;
                    if (douyinFeeds.TryGetValue(channel, out assigned) && assigned == feed)
                    {
                        douyinFeeds.Remove(channel);
                        shortFeedMount.Children.Remove(view);
                        feed.Dispose();
                    }
                    RoomLog.Write("SHORT_FEED source=" + choice + " result=OpenFailed");
                    return new ShortAttempt(null, error);
                }
            }
            string currentId = current == null ? null : current.DouyinId;
            var resultDouyin = await feed.NextAsync(cancellation, consume: false, currentWorkId: currentId);
            if (resultDouyin.Status == DouyinFeedStatus.Failed && !cancellation.IsCancellationRequested)
            {
                RoomLog.Write("SHORT_FEED source=" + choice + " result=Failed retrying=true");
                if (await feed.OpenAsync(channel))
                    resultDouyin = await feed.NextAsync(cancellation, consume: false, currentWorkId: currentId);
            }
            RoomLog.Write("SHORT_FEED source=" + choice + " result=" + resultDouyin.Status);
            return new ShortAttempt(resultDouyin.Work == null ? null : ShortWork.Douyin(resultDouyin.Work.Id), resultDouyin.Message);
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

        private void OpenShortEnding()
        {
            var state = ActiveShort;
            if (state == null || host == null)
                return;
            var anchor = Get<Button>("ShortEnding");
            var menu = new ContextMenu
            {
                PlacementTarget = anchor, Placement = PlacementMode.Top,
                Background = window.Background, Foreground = window.Foreground
            };
            AutomationProperties.SetName(menu, "播完以后");
            AddShortEndingOption(menu, "单条循环", ShortEndBehavior.Loop, state.EndBehavior);
            AddShortEndingOption(menu, "自动上划", ShortEndBehavior.AutoAdvance, state.EndBehavior);
            menu.Items.Add(new MenuItem
            {
                Header = "自动上划沿用最近一次手动带刷者的来源。", IsEnabled = false
            });
            shortEndingMenu = menu;
            menu.Closed += delegate { if (shortEndingMenu == menu) shortEndingMenu = null; };
            menu.IsOpen = true;
        }

        private void AddShortEndingOption(ContextMenu menu, string label, ShortEndBehavior choice, ShortEndBehavior current)
        {
            var option = new MenuItem { Header = label, IsCheckable = true, IsChecked = choice == current };
            AutomationProperties.SetAutomationId(option, "ShortEnding" + choice);
            option.Click += delegate { ChangeShortEnding(choice); };
            menu.Items.Add(option);
        }

        private void ShowShortSourceSettings()
        {
            if (sourceSettings == null)
            {
                sourceSettings = player.CreateViewingFlyout("我的来源", "CloseShortSources");
                AddShortOption(sourceSettings, ShortSource.DouyinRecommended, "抖音 · 推荐", "需要抖音登录，可在账号管理中操作。");
                AddShortOption(sourceSettings, ShortSource.DouyinFollowing, "抖音 · 关注", "需要抖音登录，可在账号管理中操作。");
                AddShortOption(sourceSettings, ShortSource.DouyinFeatured, "抖音 · 精选", null);
                AddShortOption(sourceSettings, ShortSource.DouyinNearby, "抖音 · 同城", "暂不支持同城同看。");
                AddShortOption(sourceSettings, ShortSource.BilibiliRecommended, "B 站 · 推荐", "需要 B 站登录，可在账号管理中操作。");
            }
            player.ToggleViewingFlyout(sourceSettings, Get<Button>("ShowShortSources"));
        }

        private void AddShortOption(Panel options, ShortSource source, string label, string hint)
        {
            bool supported = source == ShortSource.BilibiliRecommended || DouyinFeed.SupportsRotation(ToDouyinChannel(source));
            var toggle = new CheckBox
            {
                Content = label, IsEnabled = supported, IsChecked = supported && shortSources.Contains(source),
                Foreground = supported ? window.Foreground : Muted, Padding = new Thickness(6, 4, 0, 4), MinHeight = 30
            };
            AutomationProperties.SetAutomationId(toggle, "ShortSource" + source);
            AutomationProperties.SetHelpText(toggle, hint ?? "");
            options.Children.Add(toggle);
            if (hint != null)
                options.Children.Add(new TextBlock
                {
                    Text = hint, Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(22, 0, 0, 4)
                });
            RoutedEventHandler save = delegate
            {
                if (!shortSources.Set(source, toggle.IsChecked == true))
                    ShowFeedback("来源选择无法保存，当前窗口仍会使用本次选择。", true);
                CancelShortForProfileChange();
                WithdrawShortPick();
                ConsiderShortReservation();
            };
            toggle.Checked += save;
            toggle.Unchecked += save;
        }
    }
}

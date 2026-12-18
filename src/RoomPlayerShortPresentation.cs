using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private const double ShortSlideSeconds = .250;
        private const double ShortFastSlideSeconds = .095;
        private readonly Queue<ShortSlide> shortSlides = new Queue<ShortSlide>();
        private readonly Dictionary<string, ShortArtwork> shortArtwork = new Dictionary<string, ShortArtwork>();
        private readonly LinkedList<string> shortArtworkOrder = new LinkedList<string>();
        private readonly ShortNativeMotion shortNativeMotion = new ShortNativeMotion();
        private ShortPage shortOutgoing, shortIncoming;
        private ShortSlide shortSlide;
        private ShortWork shortDisplay, shortForwardPreview, shortBackPreview;
        private long shortDisplaySelection;
        private double shortSlideStarted, shortSlideDuration, shortOffset, shortSlideOrigin;
        private bool shortDrag, shortReturning, shortRendering;
        private bool shortForegroundInViewport;
        private long shortDirectionSelection;
        private bool shortDirectionForward;
        private double shortInputAt;
        private bool shortInputForward;
        private long shortInputSelection;
        private long shortArtworkGeneration = -1, shortOpeningArtworkGeneration = -1;

        private sealed class ShortArtwork
        {
            public string Title, CoverAddress;
            public ShortPlatform Platform;
            public ImageSource Cover, Frame;
        }

        private sealed class ShortSlide
        {
            public ShortWork From, To;
            public bool Forward;
            public long FromSelection, Selection;
        }

        private sealed class ShortPage
        {
            public readonly Grid Root = new Grid { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
            public readonly Image Art = new Image();
            public readonly TextBlock Label = new TextBlock
            {
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brushes.Gainsboro, FontSize = 16, TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(60, 0, 60, 0)
            };
            public readonly TranslateTransform Offset = new TranslateTransform();

            public ShortPage(string id, Grid layers)
            {
                Root.RenderTransform = Offset;
                Root.Children.Add(Art);
                Root.Children.Add(Label);
                AutomationProperties.SetAutomationId(Label, id);
                layers.Children.Add(Root);
            }

            public void Show(string label, ImageSource art, bool native, double offset, VerticalAlignment visibleEdge)
            {
                Offset.Y = offset;
                Root.Visibility = native ? Visibility.Collapsed : Visibility.Visible;
                if (native)
                    return;
                Root.Background = ShortCinemaBlack;
                Label.VerticalAlignment = visibleEdge;
                Label.Margin = new Thickness(60, 20, 60, 20);
                if (Art.Source != art)
                    Art.Source = art;
                Art.Visibility = art == null ? Visibility.Collapsed : Visibility.Visible;
                if (Label.Text != label)
                    Label.Text = label;
                Label.Visibility = art == null ? Visibility.Visible : Visibility.Collapsed;
            }

            public void Hide()
            {
                Root.Visibility = Visibility.Collapsed;
                Art.Source = null;
            }
        }

        private static readonly Brush ShortCinemaBlack = new SolidColorBrush(Color.FromRgb(8, 9, 10));

        private bool CanMeasureShortPresentation
        {
            get { return shortForegroundRevealed && (!IsShortVideo || !shortTransitionOwnsBackdrop || shortForegroundInViewport); }
        }

        private void InitializeShortPresentation()
        {
            SetShortTransitionOwnsBackdrop(true);
            var layers = new Grid { ClipToBounds = true, IsHitTestVisible = false };
            Panel.SetZIndex(layers, -1);
            chrome.Children.Add(layers);
            shortOutgoing = new ShortPage("ShortOutgoingWork", layers);
            shortIncoming = new ShortPage("ShortIncomingWork", layers);
            layers.SizeChanged += delegate { RenderShortPages(); };
            mainWindow.Closed += delegate { ResetShortPresentation(); };
        }

        public void SetShortPresentationDirection(long selection, bool forward)
        {
            shortDirectionSelection = selection;
            shortDirectionForward = forward;
        }

        public void SetShortPresentationPreview(bool forward, ShortWork work)
        {
            if (forward)
                shortForwardPreview = work;
            else
                shortBackPreview = work;
            RequestShortPreviewArtwork(work);
            if (shortDrag || shortReturning)
                RenderShortPages();
        }

        public void SetShortPresentationArtwork(ShortWork work, string title, ImageSource coverImage)
        {
            if (work == null)
                return;
            var art = GetShortArtwork(work);
            if (!string.IsNullOrWhiteSpace(title))
                art.Title = title.Trim();
            if (coverImage != null && coverImage.IsFrozen)
                art.Cover = coverImage;
            if (IsShortVideo && SameShort(state.Viewing.Short.Work, work))
                UpdateShortLeaderLabel();
            RenderShortPages();
        }

        public async void SetShortPresentationMetadata(ShortWork work, string title, string coverAddress)
        {
            SetShortPresentationArtwork(work, title, null);
            if (work == null || string.IsNullOrWhiteSpace(coverAddress))
                return;
            if (coverAddress.StartsWith("//", StringComparison.Ordinal))
                coverAddress = "https:" + coverAddress;
            coverAddress = work.WithMetadata(null, coverAddress).CoverUrl;
            if (coverAddress == null)
                return;
            var art = GetShortArtwork(work);
            if (art.Cover != null || art.CoverAddress == coverAddress)
                return;
            art.CoverAddress = coverAddress;
            var image = await ShortArtworkCapture.ReadCover(coverAddress);
            ShortArtwork current;
            if (image != null && shortArtwork.TryGetValue(work.Url, out current) && current == art &&
                current.CoverAddress == coverAddress)
            {
                SetShortPresentationArtwork(work, null, image);
                RoomLog.Write("SHORT_UI_COVER url=" + work.Url);
            }
        }

        private void ClearShortArtwork(ShortPlatform platform)
        {
            for (var node = shortArtworkOrder.First; node != null;)
            {
                var next = node.Next;
                if (shortArtwork[node.Value].Platform == platform ||
                    platform == ShortPlatform.Bilibili && shortArtwork[node.Value].Platform == ShortPlatform.Bangumi)
                {
                    shortArtwork.Remove(node.Value);
                    shortArtworkOrder.Remove(node);
                }
                node = next;
            }
            RenderShortPages();
        }

        private ShortArtwork GetShortArtwork(ShortWork work)
        {
            ShortArtwork art;
            if (shortArtwork.TryGetValue(work.Url, out art))
                return art;
            if (shortArtworkOrder.Count == 8)
            {
                shortArtwork.Remove(shortArtworkOrder.First.Value);
                shortArtworkOrder.RemoveFirst();
            }
            art = new ShortArtwork { Platform = work.Platform };
            shortArtwork.Add(work.Url, art);
            shortArtworkOrder.AddLast(work.Url);
            return art;
        }

        private static bool SameShort(ShortWork a, ShortWork b)
        {
            return a != null && b != null && a.Url == b.Url;
        }

        private static string ShortIdentity(ShortWork work)
        {
            if (work.Platform == ShortPlatform.Douyin)
                return "抖音 · " + work.DouyinId;
            if (work.Platform == ShortPlatform.Bangumi)
                return "B 站番剧 · ep" + work.EpisodeId;
            return "B 站 · " + work.Bvid + (work.Part > 1 ? " · P" + work.Part : "");
        }

        private string ShortPresentationTitle(ShortWork work)
        {
            ShortArtwork art;
            return shortArtwork.TryGetValue(work.Url, out art) && art.Title != null ? art.Title : ShortIdentity(work);
        }

        private void ApplyShortPresentation(ShortVideoState previous, ShortVideoState accepted, bool joining)
        {
            if (accepted == null || accepted.Work == null)
            {
                shortArtwork.Clear();
                shortArtworkOrder.Clear();
                ResetShortPresentation();
                return;
            }

            if (previous == null || previous.Work == null || joining)
            {
                ResetShortPresentation();
                shortDisplay = accepted.Work;
                shortDisplaySelection = accepted.Selection;
                return;
            }

            if (SameShort(previous.Work, accepted.Work))
                return;
            bool forward = shortDirectionSelection == accepted.Selection ? shortDirectionForward :
                !inRoom && shortInputSelection == previous.Selection && PlaybackState.Now - shortInputAt < 3 ? shortInputForward : true;
            shortDirectionSelection = 0;
            shortInputSelection = 0;
            shortSlides.Enqueue(new ShortSlide
            {
                From = previous.Work, To = accepted.Work, Forward = forward,
                FromSelection = previous.Selection, Selection = accepted.Selection
            });
            shortDrag = shortReturning = false;
            if (shortSlide == null)
                StartShortSlide();
            else
                shortSlideDuration = Math.Min(shortSlideDuration, Math.Max(PlaybackState.Now - shortSlideStarted + .03, ShortFastSlideSeconds));
        }

        private void StartShortSlide()
        {
            shortSlide = shortSlides.Dequeue();
            shortDisplay = shortSlide.From;
            shortDisplaySelection = shortSlide.FromSelection;
            shortSlideOrigin = Math.Sign(shortOffset) == (shortSlide.Forward ? -1 : 1) ? shortOffset : 0;
            shortSlideStarted = PlaybackState.Now;
            shortSlideDuration = shortSlides.Count == 0 && shortSlideOrigin == 0 ? ShortSlideSeconds :
                Math.Max(.075, (shortSlides.Count != 0 ? ShortFastSlideSeconds : ShortSlideSeconds) *
                    (1 - Math.Abs(shortSlideOrigin)));
            RoomLog.Write("SHORT_UI_SLIDE selection=" + shortSlide.Selection + " direction=" +
                (shortSlide.Forward ? "next" : "previous") + " from=" + shortSlide.From.Url + " to=" + shortSlide.To.Url);
            TrackShortRendering();
        }

        private void TrackShortRendering()
        {
            if (shortRendering)
                return;
            shortRendering = true;
            CompositionTarget.Rendering += UpdateShortSlide;
        }

        private void StopShortRendering()
        {
            if (!shortRendering)
                return;
            shortRendering = false;
            CompositionTarget.Rendering -= UpdateShortSlide;
        }

        private void UpdateShortSlide(object sender, EventArgs args)
        {
            if (shortDrag)
            {
                RenderShortPages();
                return;
            }
            var x = Math.Max(0, Math.Min(1, (PlaybackState.Now - shortSlideStarted) / shortSlideDuration));
            var easing = 1 - Math.Pow(1 - x, 3);
            shortOffset = shortSlideOrigin * (1 - easing) +
                (shortSlide == null ? 0 : shortSlide.Forward ? -1 : 1) * easing;
            if (x == 1)
            {
                shortOffset = 0;
                shortReturning = false;
                if (shortSlide != null)
                {
                    shortDisplay = shortSlide.To;
                    shortDisplaySelection = shortSlide.Selection;
                    RoomLog.Write("SHORT_UI_SLIDE_END selection=" + shortSlide.Selection + " url=" + shortDisplay.Url);
                    shortSlide = null;
                }
                if (shortSlides.Count > 0)
                    StartShortSlide();
                else
                    StopShortRendering();
            }
            RenderShortPages();
        }

        private void RenderShortPages()
        {
            shortForegroundInViewport = false;
            if (shortOutgoing == null || shortDisplay == null)
                return;
            if (web != null && web.Settings)
            {
                shortNativeMotion.Reset();
                shortOutgoing.Hide();
                shortIncoming.Hide();
                return;
            }
            double height = chrome.ActualHeight;
            long actualSelection = IsShortVideo ? state.Viewing.Short.Selection : 0;
            var native = (web == null ? douyin == null ? null : douyin.View : web.View) as HwndHost;
            bool ready = actualSelection != 0 && shortForegroundRevealed && !playbackFailed && native != null && native.IsVisible;
            double y = shortOffset * height;
            bool outgoingNative = ready && shortDisplaySelection == actualSelection;
            var next = shortSlide == null ? (y < 0 ? shortForwardPreview : shortBackPreview) : shortSlide.To;
            double nextY = y + (shortSlide == null ? (y < 0 ? height : -height) : shortSlide.Forward ? height : -height);
            bool two = shortSlide != null || (shortDrag || shortReturning) && Math.Abs(y) > 0;
            bool incomingNative = ready && shortSlide != null && shortSlide.Selection == actualSelection;
            shortForegroundInViewport = height > 0 &&
                (outgoingNative && Math.Abs(y) < height || incomingNative && Math.Abs(nextY) < height);
            if (!ready || outgoingNative && y == 0)
                shortNativeMotion.Reset();
            else
                shortNativeMotion.Position(native, surface, outgoingNative ? y : incomingNative ? nextY : height);
            // Keep the cached image over the positioned browser until its first video frame arrives.
            PaintShortPage(shortOutgoing, shortDisplay, outgoingNative && shortForegroundPresented, y, VerticalAlignment.Center);
            if (two)
                PaintShortPage(shortIncoming, next, incomingNative && shortForegroundPresented, nextY,
                    nextY > 0 ? VerticalAlignment.Top : VerticalAlignment.Bottom);
            else
                shortIncoming.Hide();
        }

        private void PaintShortPage(ShortPage page, ShortWork work, bool native, double y, VerticalAlignment visibleEdge)
        {
            bool current = IsShortVideo && SameShort(work, state.Viewing.Short.Work);
            if (current && playbackFailed)
            {
                page.Hide();
                return;
            }
            ShortArtwork art;
            ImageSource image = work != null && shortArtwork.TryGetValue(work.Url, out art) ?
                art.Frame ?? art.Cover : null;
            string label = work == null ? (y > 0 ? "暂无下一条预览" : "暂无上一条预览") :
                current ? "画面准备中" : ShortPresentationTitle(work);
            page.Show(label, image, native, y, visibleEdge);
        }

        private void ResetShortPresentation()
        {
            StopShortRendering();
            shortNativeMotion.Reset();
            shortSlides.Clear();
            shortDisplay = shortForwardPreview = shortBackPreview = null;
            shortDisplaySelection = 0;
            shortSlide = null;
            shortOffset = 0;
            shortInputSelection = shortDirectionSelection = 0;
            shortDrag = shortReturning = false;
            if (shortOutgoing == null)
                return;
            shortOutgoing.Hide();
            shortIncoming.Hide();
        }

        private void PrepareShortMediaSwitch()
        {
            // The cache still owns its unmodified view. Clear the native region before it parks the view.
            shortForegroundInViewport = false;
            shortForegroundRevealed = false;
            shortNativeMotion.Reset();
        }

        private void NoticeShortInput(bool forward)
        {
            if (!IsShortVideo || !canNavigateShort)
                return;
            shortInputSelection = state.Viewing.Short.Selection;
            shortInputForward = forward;
            shortInputAt = PlaybackState.Now;
        }

        private void MoveShortDrag(double distance)
        {
            if (shortSlide != null || !canNavigateShort || !IsCurrentShortGesture() || !CanSwipeSurface() || shortDisplay == null ||
                chrome.ActualHeight <= 0)
                return;
            shortReturning = false;
            shortDrag = true;
            TrackShortRendering();
            shortOffset = Math.Max(-.94, Math.Min(.94, distance / chrome.ActualHeight));
            RenderShortPages();
        }

        private void ReleaseShortDrag()
        {
            if (!shortDrag)
                return;
            shortDrag = false;
            if (shortOffset == 0)
            {
                StopShortRendering();
                RenderShortPages();
                return;
            }
            shortReturning = true;
            shortSlideOrigin = shortOffset;
            shortSlideStarted = PlaybackState.Now;
            shortSlideDuration = .185;
            TrackShortRendering();
        }

        private void RequestShortOpeningPoster()
        {
            if (!IsShortVideo || shortForegroundPresented || shortOpeningArtworkGeneration == mediaGeneration ||
                (web == null ? douyin == null || douyin.NavigationStamp == 0 : web.NavigationStamp == 0))
                return;
            var work = state.Viewing.Short.Work;
            if (work == null)
                return;
            var generation = shortOpeningArtworkGeneration = mediaGeneration;
            CaptureShortArtwork(work, web, douyin, () => generation == mediaGeneration && IsShortVideo &&
                SameShort(state.Viewing.Short.Work, work), "opening", posterOnly: true);
        }

        private void OnShortPresentationVisible()
        {
            RenderShortPages();
            if (!IsShortVideo || !shortForegroundPresented || shortArtworkGeneration == mediaGeneration)
                return;
            var work = state.Viewing.Short.Work;
            if (work == null || GetShortArtwork(work).Frame != null || web == null && douyin == null)
                return;
            var generation = shortArtworkGeneration = mediaGeneration;
            CaptureShortArtwork(work, web, douyin, () => generation == mediaGeneration && IsShortVideo &&
                SameShort(state.Viewing.Short.Work, work), "foreground");
        }

        private bool IsShortPreview(ShortWork work)
        {
            return SameShort(shortForwardPreview, work) || SameShort(shortBackPreview, work);
        }

        private void RequestShortPreviewArtwork(ShortWork work)
        {
            if (work == null || !IsShortVideo || !CanBeginShortPreload || !inRoom && !IsShortPreview(work))
                return;
            ShortPreload entry;
            if (!shortPreloads.TryGetValue(work.Url, out entry))
                entry = shortHistoryViews.FirstOrDefault(candidate => SameShort(candidate.Work, work));
            if (entry == null || !HasShortPreloadView(entry) || !entry.Ready || entry.ArtworkRequested ||
                GetShortArtwork(work).Frame != null)
                return;
            entry.ArtworkRequested = true;
            var bili = entry.Bilibili;
            var dy = entry.Douyin;
            var stamp = entry.Stamp;
            CaptureShortArtwork(work, bili, dy, () =>
            {
                ShortPreload current;
                bool stillPrepared = shortPreloads.TryGetValue(work.Url, out current) && current == entry ||
                    shortHistoryViews.Contains(entry);
                bool stillOpening = IsShortVideo && SameShort(state.Viewing.Short.Work, work) &&
                    (bili != null ? web == bili : douyin == dy);
                return IsShortVideo && entry.Bilibili == bili && entry.Douyin == dy && entry.Stamp == stamp &&
                    entry.Ready && (stillOpening || stillPrepared && (inRoom || IsShortPreview(work)));
            }, "cache");
        }

        private async void CaptureShortArtwork(ShortWork work, BilibiliBrowser bili, DouyinPlayer dy,
            Func<bool> valid, string source, bool posterOnly = false)
        {
            var art = GetShortArtwork(work);
            var captured = await (bili != null ? bili.ReadShortArtwork(work, posterOnly) : dy.ReadShortArtwork(work, posterOnly));
            if (captured == null || !valid())
                return;
            var frame = await captured.DecodeFrame();
            ShortArtwork current;
            if (!valid() || !shortArtwork.TryGetValue(work.Url, out current) || current != art)
                return;
            if (frame != null && art.Frame == null)
            {
                art.Frame = frame;
                RoomLog.Write("SHORT_UI_FRAME source=" + source + " url=" + work.Url);
            }
            SetShortPresentationMetadata(work, art.Title ?? captured.Title, art.CoverAddress ?? captured.CoverAddress);
        }
    }
}

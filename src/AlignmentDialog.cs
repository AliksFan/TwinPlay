using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TwinPlay
{
    internal sealed class AlignmentDialog
    {
        public readonly AlignmentMedia Media;
        public readonly AlignmentRequest Request;
        private readonly Window owner;
        private readonly Window window;
        private readonly Slider shift;
        private readonly TextBox locateAt;
        private readonly Button locate;
        private readonly TextBlock locateStatus;
        private readonly Button apply;
        private readonly Button earlier;
        private readonly Button later;
        private readonly TextBlock progress;
        private readonly TextBlock previewCaption;
        private readonly TextBlock candidate;
        private readonly TextBlock trial;
        private readonly TextBlock previewFeedback;
        private readonly Image referenceImage;
        private readonly Image previewImage;
        private readonly Button[] buttons = new Button[AlignmentRequest.Count];
        private readonly Image[] thumbnails = new Image[AlignmentRequest.Count];
        private readonly TextBlock[] thumbnailStatus = new TextBlock[AlignmentRequest.Count];
        private readonly ComparisonFrame[] received = new ComparisonFrame[AlignmentRequest.Count];
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private IAlignmentPreview preview;
        private AlignmentSample local;
        private int selected = -1;
        private int count;
        private double basePosition;
        private double knownDuration;
        private int previewVersion;
        private bool previewing;
        private bool settingRange;
        private string previewError;

        public AlignmentDialog(Window owner, AlignmentMedia media, AlignmentRequest request,
            Action<AlignmentDialog, double> commit, Action<AlignmentDialog> closed)
        {
            this.owner = owner;
            Media = media;
            Request = request;
            using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("TwinPlay.FrameAlignment.xaml"))
                window = (Window)XamlReader.Load(xaml);
            window.Owner = owner;
            window.Resources.MergedDictionaries.Add(owner.Resources);
            window.SourceInitialized += delegate { WindowController.UseDarkTitleBar(new WindowInteropHelper(window).Handle); };
            window.PreviewKeyDown += delegate(object sender, KeyEventArgs args)
            {
                if (args.Key == Key.Escape)
                {
                    args.Handled = true;
                    Close();
                }
            };
            window.Closed += delegate
            {
                lifetime.Cancel();
                if (preview != null)
                    preview.Dispose();
                closed(this);
            };
            shift = Find<Slider>("PreviewShift");
            locateAt = Find<TextBox>("PreviewPosition");
            locate = Find<Button>("LocatePreview");
            locateStatus = Find<TextBlock>("LocateStatus");
            earlier = Find<Button>("PreviewEarlier");
            later = Find<Button>("PreviewLater");
            apply = Find<Button>("ApplyAlignment");
            progress = Find<TextBlock>("HostProgress");
            previewCaption = Find<TextBlock>("PreviewCaption");
            candidate = Find<TextBlock>("CandidateOffset");
            trial = Find<TextBlock>("TrialShift");
            previewFeedback = Find<TextBlock>("PreviewFeedback");
            referenceImage = Find<Image>("ReferenceImage");
            previewImage = Find<Image>("PreviewImage");
            BuildFrames(Find<UniformGrid>("AlignmentFrames"));
            Find<TextBlock>("AlignmentAnchor").Text = "第 " + request.Source.Slot + " 集 · 固定房间时刻 " + Clock(request.Center)
                + " · 原个人偏移 " + RoomPlayer.SignedOffset(media.Offset) + " 秒";
            progress.Text = "正在读取房主的 11 个参考时刻…";
            Find<TextBlock>("ReferenceCaption").Text = "房主参照 · 请选择一张";
            var origin = request.Center + media.Offset;
            SetRange(media.Duration, origin, origin);
            shift.ValueChanged += delegate { if (!settingRange) UpdatePreview(); };
            earlier.Click += delegate { shift.Value = Math.Round(shift.Value - 0.1, 3); };
            later.Click += delegate { shift.Value = Math.Round(shift.Value + 0.1, 3); };
            locate.Click += delegate { LocatePreview(); };
            locateAt.KeyDown += delegate(object sender, KeyEventArgs args)
            {
                if (args.Key == Key.Enter)
                {
                    args.Handled = true;
                    LocatePreview();
                }
            };
            apply.Click += delegate { if (apply.IsEnabled) commit(this, Offset); };
            var cancel = Find<Button>("CancelAlignment");
            cancel.Click += delegate { Close(); };
            window.ContentRendered += delegate { UpdatePreview(); };
        }

        private double Offset { get { return local.Position - Request.PositionAt(selected); } }
        private double Target { get { return basePosition + shift.Value; } }

        public void Show() { window.Show(); shift.Focus(); }
        public void Close() { window.Close(); }
        public void Activate() { window.Activate(); }

        private T Find<T>(string name) where T : FrameworkElement { return (T)window.FindName(name); }

        private void BuildFrames(UniformGrid filmstrip)
        {
            for (int index = 0; index < buttons.Length; index++)
            {
                int imageIndex = index;
                var panel = new StackPanel { Margin = new Thickness(2, 3, 2, 2) };
                var image = new Image { Height = 34, Stretch = Stretch.Uniform };
                var placeholder = new TextBlock
                {
                    Text = PlaybackState.IsValidPosition(Request.PositionAt(index)) ? "待取" : "越界",
                    FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                };
                var picture = new Grid { Height = 34, Background = Brushes.Black };
                picture.Children.Add(image);
                picture.Children.Add(placeholder);
                panel.Children.Add(picture);
                panel.Children.Add(new TextBlock
                {
                    Text = RoomPlayer.SignedOffset(index - AlignmentRequest.Radius) + " 秒", FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0)
                });
                var button = new Button
                {
                    Padding = new Thickness(0), Margin = new Thickness(0, 0, 4, 0), MinWidth = 0,
                    IsEnabled = false, Content = panel
                };
                AutomationProperties.SetAutomationId(button, "ReferenceSlot" + index);
                AutomationProperties.SetName(button, "房主参照 " + Clock(Request.PositionAt(index)));
                button.Click += delegate { Select(imageIndex); };
                buttons[index] = button;
                thumbnails[index] = image;
                thumbnailStatus[index] = placeholder;
                filmstrip.Children.Add(button);
            }
        }

        public void Receive(ComparisonFrame frame)
        {
            if (received[frame.Index] == null && PlaybackState.IsValidPosition(Request.PositionAt(frame.Index)))
                received[frame.Index] = frame;
        }

        public void Receive(AlignmentStatus status)
        {
            for (int index = 0; index < received.Length; index++)
            {
                if (received[index] == null || buttons[index].IsEnabled)
                    continue;
                var picture = Decode(received[index].Jpeg);
                if (picture == null)
                    continue;
                thumbnails[index].Source = picture;
                thumbnailStatus[index].Visibility = Visibility.Collapsed;
                buttons[index].IsEnabled = true;
                buttons[index].ToolTip = "房间 " + Clock(Request.PositionAt(index)) + " · 房主片内 " + Clock(received[index].LocalPosition);
                count++;
            }
            if (selected < 0 && count > 0)
            {
                int closest = AlignmentRequest.Radius;
                for (int distance = 0; distance <= AlignmentRequest.Radius; distance++)
                {
                    if (buttons[closest - distance].IsEnabled) { Select(closest - distance); break; }
                    if (buttons[closest + distance].IsEnabled) { Select(closest + distance); break; }
                }
            }
            if (status != AlignmentStatus.Partial)
            {
                for (int index = 0; index < buttons.Length; index++)
                    if (!buttons[index].IsEnabled && PlaybackState.IsValidPosition(Request.PositionAt(index)))
                        thumbnailStatus[index].Text = "缺格";
            }
            switch (status)
            {
                case AlignmentStatus.Unavailable:
                    progress.Text = "房主视频无法取帧，可能受保护或当前播放器未能读到画面。";
                    break;
                case AlignmentStatus.Stale:
                    progress.Text = "房主的当前集或片源已改变。请关闭后重新对齐。";
                    break;
                case AlignmentStatus.Busy:
                    progress.Text = "上一次请求刚结束。请关闭后重新对齐。";
                    break;
                case AlignmentStatus.Partial:
                    progress.Text = "房主画面 " + count + " / 11 · 正在补取剩余时刻";
                    break;
                case AlignmentStatus.Complete:
                    progress.Text = "房主画面 " + count + " / 11" +
                        (count == 11 ? "" : " · 缺格表示越界或无法取得");
                    break;
            }
            var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(progress);
            if (peer != null)
                peer.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
            RoomLog.Write("GUEST_ALIGNMENT_BATCH id=" + Request.Id.ToString("N") + " frames=" + count + " status=" + status);
        }

        private void Select(int index)
        {
            if (selected >= 0)
                buttons[selected].ClearValue(Control.BorderBrushProperty);
            selected = index;
            buttons[index].BorderBrush = (Brush)owner.FindResource("Ice");
            referenceImage.Source = thumbnails[index].Source;
            Find<TextBlock>("ReferenceCaption").Text = "房主参照 · 房间 " + Clock(Request.PositionAt(index)) +
                " · 片内 " + Clock(received[index].LocalPosition);
            UpdateCandidate();
        }

        private void SetRange(double duration, double center, double position)
        {
            knownDuration = duration;
            double last = duration > 0 ? Math.Max(0, duration - 0.001) : double.PositiveInfinity;
            basePosition = Math.Max(0, Math.Min(center, last));
            settingRange = true;
            shift.Minimum = -Math.Min(5, basePosition);
            shift.Maximum = Math.Min(5, last - basePosition);
            shift.Value = Math.Max(shift.Minimum, Math.Min(shift.Maximum, position - basePosition));
            settingRange = false;
            if (!locateAt.IsKeyboardFocusWithin)
                locateAt.Text = Seconds(basePosition);
            locateStatus.Text = duration > 0 ? "片内时长 " + Seconds(duration) + " 秒" : "正在读取片源时长…";
        }

        private void LocatePreview()
        {
            double position;
            if (!(double.TryParse(locateAt.Text.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out position) && position >= 0 && position < knownDuration))
            {
                locateStatus.Text = "请输入小于 " + Seconds(knownDuration) + " 的非负秒数。";
                locateAt.Focus();
                locateAt.SelectAll();
                return;
            }

            SetRange(knownDuration, position, position);
            locateAt.Text = Seconds(basePosition);
            UpdatePreview();
        }

        private static string Seconds(double position) { return position.ToString("0.###", CultureInfo.InvariantCulture); }

        private async void UpdatePreview()
        {
            previewVersion++;
            local = null;
            previewImage.Source = null;
            RefreshPreviewLabels();
            UpdateCandidate();
            if (previewing || previewError != null || lifetime.IsCancellationRequested)
                return;

            bool failed = false;
            var token = lifetime.Token;
            previewing = true;
            try
            {
                if (preview == null)
                    preview = Media.Open(owner);
                while (!token.IsCancellationRequested)
                {
                    int version = previewVersion;
                    await System.Threading.Tasks.Task.Delay(55, token);
                    if (version != previewVersion)
                        continue;
                    double target = Target;
                    var result = await preview.ReadAsync(target, TimeSpan.FromSeconds(Media.Source.IsWeb ? 6 : 2.5), token);
                    token.ThrowIfCancellationRequested();
                    if (preview.Duration > 0 && preview.Duration != knownDuration)
                        SetRange(preview.Duration, basePosition, Target);
                    if (version != previewVersion || Math.Abs(target - Target) > 0.001)
                        continue;
                    if (AlignmentCapture.IsUsable(result, target))
                    {
                        previewImage.Source = Decode(result.Jpeg);
                        if (previewImage.Source != null)
                        {
                            local = result;
                            RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                                "GUEST_ALIGNMENT_PREVIEW id={0:N} target={1:F3} local={2:F3}",
                                Request.Id, target, local.Position));
                        }
                    }
                    failed = local == null;
                    break;
                }
            }
            catch (Exception error)
            {
                if (error is OperationCanceledException && token.IsCancellationRequested)
                    return;
                previewError = error is InvalidOperationException ? error.Message : "当前片源无法读取本机试调画面。";
                RoomLog.Write("GUEST_ALIGNMENT_PREVIEW_FAILED " + error.GetType().Name + " " + error.Message);
            }
            finally { previewing = false; }
            if (!token.IsCancellationRequested)
            {
                RefreshPreviewLabels(failed);
                UpdateCandidate();
            }
        }

        private void RefreshPreviewLabels(bool failed = false)
        {
            previewCaption.Text = "本机预览 · 片内 " + Clock(local == null ? Target : local.Position);
            trial.Text = RoomPlayer.SignedOffset(shift.Value) + " 秒";
            previewFeedback.Text = previewError ?? (failed ? "这个时刻暂时无法取帧，请试试相邻位置。"
                : local != null ? "仅在应用后修改当前片源的个人偏移。" : "正在读取本机试调画面…");
            locateAt.IsEnabled = locate.IsEnabled = previewError == null && knownDuration > 0;
            shift.IsEnabled = previewError == null && shift.Minimum < shift.Maximum;
            earlier.IsEnabled = shift.IsEnabled && shift.Value > shift.Minimum;
            later.IsEnabled = shift.IsEnabled && shift.Value < shift.Maximum;
        }

        private void UpdateCandidate()
        {
            bool hasCandidate = selected >= 0 && local != null;
            apply.IsEnabled = hasCandidate && Math.Abs(Offset) <= RoomPlayer.MaxPersonalOffset;
            candidate.Text = "新个人偏移 " + (apply.IsEnabled ? RoomPlayer.SignedOffset(Offset) + " 秒"
                : hasCandidate ? "超出 ±" + Seconds(RoomPlayer.MaxPersonalOffset) + " 秒" : "—");
        }

        private static BitmapSource Decode(byte[] jpeg)
        {
            try
            {
                using (var bytes = new MemoryStream(jpeg, false))
                {
                    var picture = new JpegBitmapDecoder(bytes, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                    if (picture.PixelWidth < 1 || picture.PixelHeight < 1 || picture.PixelWidth > ComparisonFrame.MaxDimension ||
                        picture.PixelHeight > ComparisonFrame.MaxDimension)
                        return null;
                    picture.Freeze();
                    return picture;
                }
            }
            catch (Exception error)
            {
                if (!(error is FileFormatException || error is NotSupportedException || error is ArgumentException ||
                    error is InvalidOperationException))
                    throw;
                return null;
            }
        }

        private static string Clock(double seconds)
        {
            string sign = seconds < 0 ? "−" : "";
            var rounded = TimeSpan.FromSeconds(Math.Abs(seconds));
            string clock = rounded.TotalHours >= 1
                ? ((long)rounded.TotalHours).ToString(CultureInfo.InvariantCulture) + rounded.ToString(@"\:mm\:ss\.fff")
                : rounded.ToString(@"mm\:ss\.fff");
            return sign + clock;
        }
    }
}

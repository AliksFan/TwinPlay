using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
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
        private const int Radius = 5;
        private const int Count = Radius * 2 + 1;

        public readonly AlignmentMedia Media;
        public readonly AlignmentRequest Request;
        private readonly Window owner;
        private readonly Window window;
        private readonly Button apply;
        private readonly TextBlock anchor;
        private readonly TextBlock hostStatus;
        private readonly TextBlock referenceCaption;
        private readonly TextBlock previewCaption;
        private readonly TextBlock trial;
        private readonly TextBlock progress;
        private readonly Image referenceImage;
        private readonly Image previewImage;
        private readonly Button[] buttons = new Button[Count];
        private readonly Image[] thumbnails = new Image[Count];
        private readonly TextBlock[] empty = new TextBlock[Count];
        private readonly TextBlock[] labels = new TextBlock[Count];
        private readonly PreviewFrame[] frames = new PreviewFrame[Count];
        private ComparisonFrame reference;
        private IAlignmentPreview preview;
        private CancellationTokenSource pending;
        private double center;
        private bool closed;

        public AlignmentDialog(Window owner, AlignmentMedia media, AlignmentRequest request,
            Action<AlignmentDialog, double> commit, Action<AlignmentDialog> onClosed)
        {
            this.owner = owner;
            Media = media;
            Request = request;
            center = Media.Offset;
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
                closed = true;
                if (pending != null)
                    pending.Cancel();
                if (preview != null)
                    preview.Dispose();
                onClosed(this);
            };
            apply = Find<Button>("ApplyAlignment");
            anchor = Find<TextBlock>("AlignmentAnchor");
            hostStatus = Find<TextBlock>("HostProgress");
            referenceCaption = Find<TextBlock>("ReferenceCaption");
            previewCaption = Find<TextBlock>("PreviewCaption");
            trial = Find<TextBlock>("CandidateOffset");
            progress = Find<TextBlock>("PreviewFeedback");
            referenceImage = Find<Image>("ReferenceImage");
            previewImage = Find<Image>("PreviewImage");
            BuildFrames(Find<UniformGrid>("AlignmentFrames"));
            BindShift("PreviewBackTen", -10);
            BindShift("PreviewEarlier", -0.1);
            BindShift("PreviewLater", 0.1);
            BindShift("PreviewForwardTen", 10);
            apply.Click += delegate
            {
                if (apply.IsEnabled)
                    commit(this, frames[Radius].Offset);
            };
            Find<Button>("CancelAlignment").Click += delegate { Close(); };
            anchor.Text = "第 " + request.Source.Slot + " 集";
            hostStatus.Text = "正在获取房主当前画面…";
            UpdateLabels();
        }

        public async void Show()
        {
            window.Show();
            var waiting = hostStatus.Text;
            await Task.Delay(8000);
            if (!closed && reference == null && hostStatus.Text == waiting)
                SetStatus(hostStatus, "等待房主画面超时，可以关闭后重新同步。");
        }
        public void Close() { window.Close(); }
        public void Activate() { window.Activate(); }

        private T Find<T>(string name) where T : FrameworkElement { return (T)window.FindName(name); }

        private void BindShift(string name, double step)
        {
            Find<Button>(name).Click += delegate
            {
                var current = frames[Radius] == null ? center : frames[Radius].Offset;
                ChangeCenter(Math.Max(-RoomPlayer.MaxPersonalOffset, Math.Min(RoomPlayer.MaxPersonalOffset, current + step)));
            };
        }

        private void BuildFrames(UniformGrid filmstrip)
        {
            for (int index = 0; index < Count; index++)
            {
                int slot = index;
                var panel = new StackPanel { Margin = new Thickness(2, 3, 2, 3) };
                var image = new Image { Stretch = Stretch.Uniform };
                var placeholder = new TextBlock
                {
                    FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                };
                var picture = new Grid { Height = 38, Background = Brushes.Black };
                picture.Children.Add(image);
                picture.Children.Add(placeholder);
                panel.Children.Add(picture);
                var label = new TextBlock { FontSize = 12, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 3, 0, 0) };
                panel.Children.Add(label);
                var button = new Button { Padding = new Thickness(0), Margin = new Thickness(0, 0, 4, 0), MinWidth = 0,
                    IsEnabled = false, Content = panel };
                AutomationProperties.SetAutomationId(button, "LocalSlot" + index);
                button.Click += delegate { ChangeCenter(frames[slot].Offset); };
                buttons[index] = button;
                thumbnails[index] = image;
                empty[index] = placeholder;
                labels[index] = label;
                filmstrip.Children.Add(button);
            }
            buttons[Radius].BorderBrush = (Brush)owner.FindResource("Ice");
        }

        public void Receive(ComparisonFrame frame)
        {
            if (closed || reference != null)
                return;
            var picture = Decode(frame.Jpeg);
            if (picture == null)
                return;
            reference = frame;
            referenceImage.Source = picture;
            anchor.Text += " · 固定房间时刻 " + Clock(frame.RoomPosition);
            referenceCaption.Text = "房主参照 · 片内 " + Clock(frame.LocalPosition);
            hostStatus.Text = "";
            RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                "GUEST_ALIGNMENT_REFERENCE id={0:N} room={1:F3} local={2:F3}", Request.Id, frame.RoomPosition, frame.LocalPosition));
            ChangeCenter(center);
        }

        public void Receive(AlignmentStatus status)
        {
            if (reference != null)
                return;
            switch (status)
            {
                case AlignmentStatus.Unavailable:
                case AlignmentStatus.Complete:
                    SetStatus(hostStatus, "未取得房主当前画面。请确认房主的视频已经显示，再重新同步。");
                    break;
                case AlignmentStatus.Stale:
                    SetStatus(hostStatus, "房主的当前集或片源已改变，请重新同步。");
                    break;
                case AlignmentStatus.Busy:
                    SetStatus(hostStatus, "上一次请求刚结束，请稍后重新同步。");
                    break;
            }
        }

        private async void ChangeCenter(double offset)
        {
            center = Math.Round(offset, 3);
            if (pending != null)
                pending.Cancel();
            var previous = (PreviewFrame[])frames.Clone();
            Array.Clear(frames, 0, Count);
            UpdateLabels();
            if (reference == null)
                return;

            var batch = new CancellationTokenSource();
            pending = batch;
            var token = batch.Token;
            int available = 0;
            int inRange = 0;
            var trialCenter = center;
            RoomLog.Write("GUEST_ALIGNMENT_TRIAL id=" + Request.Id.ToString("N") + " center=" + RoomPlayer.SignedOffset(trialCenter));
            SetStatus(progress, "正在读取我的画面…");
            try
            {
                preview = preview ?? Media.Open(owner);
                // Paint previously verified frames whose media time matches this group before starting new seeks.
                for (int index = 0; index < Count; index++)
                {
                    var offsetAtSlot = OffsetAt(index);
                    var frame = Array.Find(previous, item => item != null && item.Offset == offsetAtSlot) ??
                        Array.Find(previous, item => item != null && item.RequestedOffset == offsetAtSlot);
                    if (frame != null)
                    {
                        Paint(index, frame);
                        available++;
                    }
                }

                bool firstRead = true;
                for (int step = 0; step < Count; step++)
                {
                    int index = Radius + (step % 2 == 0 ? step / 2 : -(step + 1) / 2);
                    double target = reference.RoomPosition + OffsetAt(index);
                    if (IsOutside(target, preview.Duration))
                    {
                        var boundary = BoundaryLabel(target, preview.Duration);
                        empty[index].Text = boundary;
                        buttons[index].ToolTip = boundary;
                        continue;
                    }
                    inRange++;
                    if (frames[index] != null)
                        continue;

                    double seconds = Media.Source.IsWeb ? (firstRead ? 7 : 2.4) : 1.3;
                    firstRead = false;
                    var sample = await preview.ReadAsync(target, TimeSpan.FromSeconds(seconds), token);
                    token.ThrowIfCancellationRequested();
                    var picture = sample == null ? null : Decode(sample.Jpeg);
                    if (picture == null)
                    {
                        bool outside = IsOutside(target, preview.Duration);
                        if (outside)
                            inRange--;
                        empty[index].Text = outside ? BoundaryLabel(target, preview.Duration) : "无画面";
                        buttons[index].ToolTip = outside ? empty[index].Text : "无法读取该时刻";
                        continue;
                    }
                    var actualOffset = Math.Round(sample.Position - reference.RoomPosition, 3);
                    var result = new PreviewFrame(OffsetAt(index), actualOffset, sample.Position, picture);
                    Paint(index, result);
                    available++;
                    RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                        "GUEST_ALIGNMENT_PREVIEW id={0:N} center={1:F3} index={2} target={3:F3} local={4:F3} offset={5:F3}",
                        Request.Id, trialCenter, index, target, sample.Position, actualOffset));
                }
                SetStatus(progress, inRange == 0 ? "这组时刻超出我的视频范围。" :
                    available == 0 ? "这组时刻没有可读画面，请试试其他偏移。" :
                    available < inRange ? "部分时刻无法读取。" : "");
            }
            catch (Exception error)
            {
                if (token.IsCancellationRequested)
                    return;
                for (int index = 0; index < Count; index++)
                    if (frames[index] == null)
                        empty[index].Text = BoundaryLabel(reference.RoomPosition + OffsetAt(index), PreviewDuration) ?? "无画面";
                SetStatus(progress, error is InvalidOperationException ? error.Message : "无法读取我的视频画面。");
                RoomLog.Write("GUEST_ALIGNMENT_PREVIEW_FAILED id=" + Request.Id.ToString("N") + " " +
                    error.GetType().Name + " " + error.Message);
            }
            finally
            {
                if (pending == batch)
                    pending = null;
                batch.Dispose();
            }
        }

        private double OffsetAt(int index) { return Math.Round(center + index - Radius, 3); }

        private static bool IsOutside(double target, double duration)
        {
            return BoundaryLabel(target, duration) != null;
        }

        private static string BoundaryLabel(double target, double duration)
        {
            if (target < 0)
                return "片头前";
            return !PlaybackState.IsValidPosition(target) || duration > 0 && target >= duration ? "片尾后" : null;
        }

        private double PreviewDuration { get { return preview == null ? Media.Duration : preview.Duration; } }

        private void UpdateLabels()
        {
            for (int index = 0; index < Count; index++)
            {
                thumbnails[index].Source = null;
                buttons[index].IsEnabled = false;
                buttons[index].ToolTip = null;
                if (reference != null)
                {
                    var boundary = BoundaryLabel(reference.RoomPosition + OffsetAt(index), PreviewDuration);
                    empty[index].Text = boundary ?? "读取中";
                    buttons[index].ToolTip = boundary;
                }
                else
                    empty[index].Text = "";
                Label(index, OffsetAt(index));
            }
            UpdatePreview();
        }

        private void Paint(int index, PreviewFrame frame)
        {
            frames[index] = frame;
            thumbnails[index].Source = frame.Picture;
            empty[index].Text = "";
            buttons[index].IsEnabled = Math.Abs(frame.Offset) <= RoomPlayer.MaxPersonalOffset;
            buttons[index].ToolTip = "我的片内 " + Clock(frame.Position);
            Label(index, frame.Offset);
            if (index == Radius)
                UpdatePreview();
        }

        private void Label(int index, double offset)
        {
            labels[index].Text = RoomPlayer.SignedOffset(offset) + " 秒";
            AutomationProperties.SetName(buttons[index], "我的画面 " + labels[index].Text);
        }

        private void UpdatePreview()
        {
            var frame = frames[Radius];
            previewImage.Source = frame == null ? null : frame.Picture;
            previewCaption.Text = frame == null ? "我的画面" : "我的画面 · 片内 " + Clock(frame.Position);
            var offset = frame == null ? center : frame.Offset;
            if (reference == null)
                trial.Text = "等待房主参照 · 仅自己";
            else
            {
                var target = frame == null ? reference.RoomPosition + offset : frame.Position;
                trial.Text = "房主 " + Clock(reference.RoomPosition, compact: true) + " → 我 " +
                    (BoundaryLabel(target, PreviewDuration) ?? Clock(target, compact: true)) + "（" +
                    RoomPlayer.SignedOffset(offset) + " 秒）· 仅自己";
            }
            apply.IsEnabled = frame != null && Math.Abs(frame.Offset) <= RoomPlayer.MaxPersonalOffset;
        }

        private static void SetStatus(TextBlock block, string message)
        {
            block.Text = message;
            var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(block);
            if (peer != null)
                peer.RaiseAutomationEvent(System.Windows.Automation.Peers.AutomationEvents.LiveRegionChanged);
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

        private static string Clock(double seconds, bool compact = false)
        {
            var rounded = TimeSpan.FromSeconds(seconds);
            var time = (rounded.TotalHours >= 1 ? ((long)rounded.TotalHours).ToString(CultureInfo.InvariantCulture) + ":" : "") +
                rounded.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
            return compact && rounded.Milliseconds == 0 ? time :
                time + "." + rounded.Milliseconds.ToString("000", CultureInfo.InvariantCulture);
        }

        private sealed class PreviewFrame
        {
            public readonly double RequestedOffset;
            public readonly double Offset;
            public readonly double Position;
            public readonly BitmapSource Picture;

            public PreviewFrame(double requestedOffset, double offset, double position, BitmapSource picture)
            {
                RequestedOffset = requestedOffset;
                Offset = offset;
                Position = position;
                Picture = picture;
            }
        }
    }
}

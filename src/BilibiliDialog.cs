using System;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Threading;

namespace TwinPlay
{
    internal sealed class BilibiliDialog
    {
        private readonly Window window;
        private readonly Grid surface;
        private readonly Button settings;
        private readonly Button addCurrent;
        private readonly Button addAll;
        private readonly Button usePart;
        private readonly TextBox url;
        private readonly ComboBox parts;
        private readonly TextBlock feedback;
        private readonly DispatcherTimer timer;
        private BilibiliBrowser browser;
        private EpisodeSource requested;
        private EpisodeSource ready;
        private EpisodeSource[] entries;
        private double opening;
        private bool sampling;
        private bool selecting;
        private bool rejectedPart;

        private BilibiliDialog(Window owner, int slot, EpisodeSource existing, bool replaceOnly)
        {
            using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("TwinPlay.BilibiliDialog.xaml"))
                window = (Window)XamlReader.Load(xaml);
            window.Owner = owner;
            window.Resources.MergedDictionaries.Add(owner.Resources);
            window.SourceInitialized += delegate
            {
                WindowController.UseDarkTitleBar(new WindowInteropHelper(window).Handle);
            };
            surface = Get<Grid>("PreviewSurface");
            settings = Get<Button>("PreviewSettings");
            addCurrent = Get<Button>("AddBiliCurrent");
            addAll = Get<Button>("AddBiliAll");
            usePart = Get<Button>("UseBiliPart");
            url = Get<TextBox>("VideoUrl");
            parts = Get<ComboBox>("BiliParts");
            feedback = Get<TextBlock>("BiliFeedback");
            usePart.Content = "设为第 " + slot + " 集";
            if (replaceOnly)
                addCurrent.Visibility = addAll.Visibility = Visibility.Collapsed;
            parts.DisplayMemberPath = "Label";
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(210) };
            timer.Tick += Sample;
            BilibiliAccount.Attach(window, Get<Button>("PickerBilibiliLogin"), manage =>
            {
                var current = requested;
                BilibiliLoginWindow.Show(window, manage);
                if (current != null && current.IsBangumi && current == requested)
                    Open(current, true);
            });
            Get<Button>("LoadBilibili").Click += delegate
            {
                EpisodeSource source;
                if (!EpisodeSource.TryBilibili(url.Text, out source))
                    feedback.Text = "请输入 B 站的 HTTPS 投稿 BV、番剧 ep 或季度 ss 链接。";
                else
                    Open(source, false);
            };
            url.TextChanged += delegate
            {
                if (requested != null && !requested.MatchesUrl(url.Text))
                {
                    CloseBrowser();
                    UpdateActions(false);
                    feedback.Text = "";
                }
            };
            parts.SelectionChanged += delegate
            {
                var chosen = parts.SelectedItem as EpisodeSource;
                if (!selecting && chosen != null)
                    Open(chosen, true);
            };
            settings.Click += delegate
            {
                if (browser == null)
                    return;
                var open = !browser.Settings;
                browser.SetSettings(open);
                settings.Content = open ? "返回预览" : (requested.IsBangumi ? "B 站设置" : "B 站清晰度");
                feedback.Text = open ? "可在官方页面查看播放提示和清晰度。" : "";
                if (!open)
                {
                    opening = PlaybackState.Now;
                    settings.Focus();
                }
                UpdateActions(false);
            };
            addCurrent.Click += delegate { Finish(new[] { CurrentEntry }, false); };
            addAll.Click += delegate { Finish(entries, false); };
            usePart.Click += delegate { Finish(new[] { CurrentEntry }, true); };
            window.Closed += delegate { timer.Stop(); CloseBrowser(); };
            window.Loaded += delegate
            {
                if (existing != null && existing.IsWeb)
                    Open(existing, false);
                else
                    url.Focus();
            };
        }

        public EpisodeSource[] Result { get; private set; }
        public bool Replace { get; private set; }

        public static BilibiliDialog Show(Window owner, int slot, EpisodeSource existing, bool replaceOnly)
        {
            var dialog = new BilibiliDialog(owner, slot, existing, replaceOnly);
            dialog.window.ShowDialog();
            return dialog;
        }

        private T Get<T>(string name) where T : FrameworkElement { return (T)window.FindName(name); }
        private EpisodeSource CurrentEntry { get { return requested != null && requested.IsBangumi ? parts.SelectedItem as EpisodeSource : ready; } }

        private async void Open(EpisodeSource source, bool preserveParts)
        {
            var showSettings = browser != null && browser.Settings;
            CloseBrowser();
            requested = source;
            selecting = true;
            if (!preserveParts)
            {
                entries = null;
                parts.ItemsSource = null;
            }
            url.Text = source.Url;
            selecting = false;
            var opened = new BilibiliBrowser();
            browser = opened;
            surface.Children.Add(opened.View);
            opened.SetSettings(showSettings);
            opening = PlaybackState.Now;
            rejectedPart = false;
            feedback.Text = "正在打开 " + source.PartLabel + "…";
            addCurrent.Content = source.IsBangumi ? "加入当前集" : "加入当前 P";
            addAll.Content = source.IsBangumi ? "加入全部正片" : "加入全部 P";
            settings.Content = showSettings ? "返回预览" : (source.IsBangumi ? "B 站设置" : "B 站清晰度");
            settings.IsEnabled = false;
            UpdateActions(false);
            timer.Start();
            if (browser == opened)
                await opened.OpenAsync(source);
        }

        private async void Sample(object sender, EventArgs args)
        {
            var current = browser;
            var source = requested;
            if (current == null || source == null || sampling)
                return;
            if (current.Error != null)
            {
                feedback.Text = current.Error;
                UpdateActions(false);
                return;
            }
            settings.IsEnabled = current.RuntimeVersion != null;
            sampling = true;
            BilibiliSample sample;
            try { sample = await current.StepAsync(0, false, 0, entries == null); }
            finally { sampling = false; }
            if (current != browser || source != requested)
                return;
            if (entries == null && sample != null && sample.Parts != null && sample.Parts.Length > 0 &&
                sample.Parts.Length <= EpisodePlaylist.MaxSlots &&
                sample.Parts.All(part => part.Part > 0 && part.Cid > 0) &&
                sample.Parts.Select(part => part.Part).Distinct().Count() == sample.Parts.Length &&
                (!source.IsBangumi || sample.SeasonId > 0 && sample.Parts.All(part => part.EpisodeId > 0 && part.Bvid != null) &&
                    sample.Parts.Select(part => part.EpisodeId).Distinct().Count() == sample.Parts.Length))
            {
                entries = source.IsBangumi
                    ? sample.Parts.Select(part => new EpisodeSource(part.EpisodeId, sample.SeasonId,
                        part.Bvid, part.Part, part.Cid, part.Title, sample.ShowTitle)).ToArray()
                    : sample.Parts.Select(part => new EpisodeSource(source.Bvid, part.Part, part.Cid, part.Title, sample.ShowTitle)).ToArray();
                selecting = true;
                try
                {
                    parts.ItemsSource = entries;
                    parts.SelectedItem = entries.FirstOrDefault(part => source.IsBangumi
                        ? part.EpisodeId == (source.EpisodeId > 0 ? source.EpisodeId : sample.EpisodeId)
                        : part.Part == source.Part);
                    if (source.IsBangumi && source.EpisodeId == 0 && sample.EpisodeId == 0)
                        parts.SelectedItem = entries[0];
                }
                finally { selecting = false; }
                if (current != browser || source != requested)
                    return;
                if (source.IsBangumi && source.EpisodeId == 0 && sample.EpisodeId == 0)
                {
                    Open(entries[0], true);
                    return;
                }
            }
            if (sample != null && sample.Ready && !sample.Mismatch && sample.Paused && sample.Position < 0.25 && entries != null)
            {
                var matched = entries.FirstOrDefault(part => part.Cid == sample.Cid &&
                    (source.IsBangumi ? part.EpisodeId == sample.EpisodeId : part.Part == source.Part));
                if (ready == null && matched != null)
                    RoomLog.Write("BILI_PREVIEW_OPENED " + matched.WebIdentity + " p=" + matched.Part + " cid=" + matched.Cid +
                        " frame=" + sample.Width + "x" + sample.Height + " elapsed=" + (PlaybackState.Now - opening).ToString("F2",
                            System.Globalization.CultureInfo.InvariantCulture));
                ready = matched;
            }
            else
                ready = null;
            if (sample != null && (sample.MissingPart || sample.Mismatch))
                rejectedPart = true;
            if (!current.Settings)
            {
                if (ready != null)
                    feedback.Text = (source.IsBangumi ? ready.PartLabel : "P" + ready.Part) + " 已就绪";
                else if (source.IsBangumi && sample != null && sample.ListUnavailable)
                    feedback.Text = "未能读取官方正片分集，请重新打开链接。";
                else if (source.IsBangumi && entries != null && CurrentEntry == null)
                    feedback.Text = "该链接指向的集不在正片分集中，可从下拉框选集。";
                else if (rejectedPart)
                    feedback.Text = source.IsBangumi ? "页面没有打开指定的番剧，请检查链接。" : "页面没有打开请求的 P，请检查分 P 序号。";
                else if (sample != null && sample.AccessMessage != null)
                    feedback.Text = sample.AccessMessage;
                else
                    feedback.Text = PlaybackState.Now - opening > 20 ? "视频还未就绪。可登录 B 站或打开官方页面检查播放提示。" :
                        "正在打开 " + (CurrentEntry ?? source).PartLabel + "…";
            }
            UpdateActions(ready != null || source.IsBangumi && CurrentEntry != null && !rejectedPart);
        }

        private void UpdateActions(bool playable)
        {
            bool selectingPart = browser != null && !browser.Settings && entries != null;
            parts.IsEnabled = selectingPart && entries.Length > 1;
            addCurrent.IsEnabled = usePart.IsEnabled = selectingPart && playable;
            addAll.IsEnabled = selectingPart && (playable || requested.IsBangumi);
        }

        private void Finish(EpisodeSource[] result, bool replace)
        {
            if (result == null || result.Any(source => source == null))
                return;
            Result = result;
            Replace = replace;
            window.DialogResult = true;
        }

        private void CloseBrowser()
        {
            // WebView2 disposal can dispatch queued UI work. Retire the preview before touching WPF or COM.
            var closing = browser;
            browser = null;
            requested = null;
            ready = null;
            settings.IsEnabled = false;
            if (closing == null)
                return;
            surface.Children.Remove(closing.View);
            closing.Dispose();
        }
    }
}

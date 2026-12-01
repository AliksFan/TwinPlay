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
        private readonly Button addCurrent;
        private readonly Button addAll;
        private readonly TextBox url;
        private readonly ComboBox parts;
        private readonly TextBlock feedback;
        private readonly DispatcherTimer timer;
        private BilibiliBrowser browser;
        private EpisodeSource requested;
        private EpisodeSource ready;
        private EpisodeSource[] entries;
        private double opening;
        private BilibiliBrowser sampling;
        private int generation;
        private bool selecting;
        private bool rejectedPart;
        private bool catalogRequested;

        private BilibiliDialog(Window owner, EpisodeSource existing, bool replaceOnly)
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
            addCurrent = Get<Button>("AddBiliCurrent");
            addAll = Get<Button>("AddBiliAll");
            url = Get<TextBox>("VideoUrl");
            parts = Get<ComboBox>("BiliParts");
            feedback = Get<TextBlock>("BiliFeedback");
            if (replaceOnly)
                addAll.Visibility = Visibility.Collapsed;
            parts.DisplayMemberPath = "Label";
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(210) };
            timer.Tick += Sample;
            BilibiliAccount.Attach(window, Get<Button>("PickerBilibiliLogin"), manage =>
            {
                var current = requested;
                BilibiliLoginWindow.Show(window, manage);
                if (current != null && current == requested)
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
                if (!selecting && requested != null && !requested.MatchesUrl(url.Text))
                {
                    int closing = generation + 1;
                    CloseBrowser();
                    if (closing != generation)
                        return;
                    entries = null;
                    parts.ItemsSource = null;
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
            addCurrent.Click += delegate
            {
                if (addCurrent.IsEnabled)
                    Finish(new[] { CurrentEntry });
            };
            addAll.Click += delegate { if (addAll.IsEnabled) Finish(entries, all: true); };
            window.Closed += delegate { timer.Stop(); CloseBrowser(); };
            window.Loaded += delegate
            {
                if (existing != null && existing.IsWeb)
                    Open(existing, false);
                else
                    url.Focus();
            };
        }

        public sealed class Import
        {
            public readonly EpisodeSource[] Sources;
            public readonly bool All;

            public Import(EpisodeSource[] sources, bool all)
            {
                Sources = sources;
                All = all;
            }
        }

        private Import result;

        public static Import Show(Window owner, EpisodeSource existing, bool replaceOnly)
        {
            var dialog = new BilibiliDialog(owner, existing, replaceOnly);
            dialog.window.ShowDialog();
            return dialog.result;
        }

        private T Get<T>(string name) where T : FrameworkElement { return (T)window.FindName(name); }
        private EpisodeSource CurrentEntry { get { return requested != null && requested.IsBangumi ? parts.SelectedItem as EpisodeSource : ready; } }

        private async void Open(EpisodeSource source, bool preserveParts)
        {
            var revision = generation + 1;
            CloseBrowser();
            if (generation != revision)
                return;
            requested = source;
            selecting = true;
            if (!preserveParts)
            {
                entries = null;
                catalogRequested = false;
                parts.ItemsSource = null;
            }
            url.Text = source.Url;
            selecting = false;
            var opened = new BilibiliBrowser();
            browser = opened;
            surface.Children.Add(opened.View);
            opening = PlaybackState.Now;
            rejectedPart = false;
            feedback.Text = "正在打开 " + source.PartLabel + "…";
            addCurrent.Content = source.IsBangumi ? "加入当前集" : "加入当前 P";
            addAll.Content = source.IsBangumi ? "加入全部正片" : "加入全部 P";
            UpdateActions(false);
            timer.Start();
            if (browser == opened)
                await opened.OpenAsync(source);
        }

        private async void Sample(object sender, EventArgs args)
        {
            var current = browser;
            var source = requested;
            if (current == null || source == null || sampling == current)
                return;
            if (current.Error != null)
            {
                feedback.Text = current.Error;
                UpdateActions(false);
                TryLoadOfficialCatalog(current, source);
                return;
            }
            sampling = current;
            BilibiliSample sample;
            try { sample = await current.StepAsync(0, false, 0, entries == null); }
            finally { if (sampling == current) sampling = null; }
            if (current != browser || source != requested)
                return;
            bool catalogAdded = SetEntries(source, sample);
            if (current != browser || source != requested)
                return;
            if (catalogAdded && source.IsBangumi && source.EpisodeId == 0 && sample.EpisodeId == 0)
            {
                Open(entries[0], true);
                return;
            }
            if ((sample != null && (sample.Mismatch || sample.ListUnavailable)) || PlaybackState.Now - opening > 8)
                TryLoadOfficialCatalog(current, source);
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
            if (ready != null)
                rejectedPart = false;
            else if (sample != null && (sample.MissingPart || sample.Mismatch))
                rejectedPart = true;
            var access = sample == null ? null : sample.AccessMessage;
            if (ready != null)
                feedback.Text = ready.PartLabel + " 已就绪";
            else if (source.IsBangumi && entries == null && sample != null && sample.ListUnavailable)
                feedback.Text = "未能读取官方正片分集，请重新打开链接。";
            else if (source.IsBangumi && entries != null && CurrentEntry == null)
                feedback.Text = "该链接指向的集不在正片分集中，可从下拉框选集。";
            else if (source.IsBangumi && rejectedPart && entries != null && addAll.Visibility == Visibility.Visible)
                feedback.Text = "当前集无法预览，可加入官方正片分集。";
            else if (rejectedPart)
                feedback.Text = source.IsBangumi ? "页面没有打开指定的番剧，请检查链接。" :
                    "页面没有打开请求的 P，请检查分 P 序号。";
            else if (access != null)
                feedback.Text = access;
            else
                feedback.Text = PlaybackState.Now - opening > 20 ? "视频还未就绪。可登录 B 站或重新打开链接。" :
                    "正在打开 " + (CurrentEntry ?? source).PartLabel + "…";
            bool verifiedRestricted = source.IsBangumi && access != null && CurrentEntry != null &&
                sample.EpisodeId == CurrentEntry.EpisodeId;
            UpdateActions(!rejectedPart && (ready != null || verifiedRestricted));
        }

        private bool SetEntries(EpisodeSource source, BilibiliSample sample)
        {
            if (entries != null || sample == null || sample.Parts == null || sample.Parts.Length == 0 ||
                sample.Parts.Length > EpisodePlaylist.MaxSlots || sample.Parts.Any(part => part.Part <= 0 || part.Cid <= 0) ||
                sample.Parts.Select(part => part.Part).Distinct().Count() != sample.Parts.Length ||
                source.IsBangumi && (sample.SeasonId <= 0 || sample.Parts.Any(part => part.EpisodeId <= 0 || !EpisodeSource.IsBvid(part.Bvid)) ||
                    sample.Parts.Select(part => part.EpisodeId).Distinct().Count() != sample.Parts.Length))
                return false;
            entries = source.IsBangumi
                ? sample.Parts.Select(part => new EpisodeSource(part.EpisodeId, sample.SeasonId,
                    part.Bvid, part.Part, part.Cid, part.Title, sample.ShowTitle)).ToArray()
                : sample.Parts.Select(part => new EpisodeSource(source.Bvid, part.Part, part.Cid, part.Title, sample.ShowTitle)).ToArray();
            selecting = true;
            try
            {
                parts.ItemsSource = entries;
                parts.SelectedItem = source.IsBangumi
                    ? entries.FirstOrDefault(part => part.EpisodeId == (source.EpisodeId > 0 ? source.EpisodeId : sample.EpisodeId))
                    : entries.FirstOrDefault(part => part.Part == source.Part);
                if (source.IsBangumi && source.EpisodeId == 0 && sample.EpisodeId == 0)
                    parts.SelectedItem = entries[0];
            }
            finally { selecting = false; }
            return true;
        }

        private async void TryLoadOfficialCatalog(BilibiliBrowser current, EpisodeSource source)
        {
            if (!source.IsBangumi || entries != null || catalogRequested || addAll.Visibility != Visibility.Visible)
                return;
            catalogRequested = true;
            var sample = await BilibiliSeasonCatalog.LoadAsync(source);
            if (current != browser || source != requested)
                return;
            if (!SetEntries(source, sample) || current != browser || source != requested)
                return;
            UpdateActions(false);
            RoomLog.Write("BILI_OFFICIAL_CATALOG " + source.WebIdentity + " season=" + sample.SeasonId + " episodes=" + sample.Parts.Length);
            if (source.EpisodeId == 0 && current.Error == null)
                Open(entries[0], true);
        }

        private void UpdateActions(bool canAddCurrent)
        {
            bool selectingPart = browser != null && entries != null;
            parts.IsEnabled = selectingPart && entries.Length > 1;
            addCurrent.IsEnabled = selectingPart && canAddCurrent;
            addAll.IsEnabled = selectingPart && (canAddCurrent || requested.IsBangumi);
        }

        private void Finish(EpisodeSource[] sources, bool all = false)
        {
            if (sources == null || sources.Any(source => source == null))
                return;
            result = new Import(sources, all);
            window.DialogResult = true;
        }

        private void CloseBrowser()
        {
            // WebView2 disposal can dispatch queued UI work. Retire the preview before touching WPF or COM.
            generation++;
            var closing = browser;
            browser = null;
            requested = null;
            ready = null;
            UpdateActions(false);
            if (closing == null)
                return;
            surface.Children.Remove(closing.View);
            closing.Dispose();
        }
    }
}

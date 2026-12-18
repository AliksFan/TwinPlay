using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Net;
using System.Threading;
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
        private readonly int targetSlot;
        private readonly bool allowAppendAll;
        private readonly HashSet<string> existingSources;
        private CancellationTokenSource resolving;
        private const string LinkHelp = "请在 B 站用「分享 → 复制链接」，粘贴包含单个投稿、番剧或 b23.tv 短链接的内容。";

        private BilibiliDialog(Window owner, EpisodeSource existing, int slot, EpisodeSource[] existingSources, bool allowAppendAll)
        {
            using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("TwinPlay.BilibiliDialog.xaml"))
                window = (Window)XamlReader.Load(xaml);
            window.Owner = owner;
            window.Resources.MergedDictionaries.Add(owner.Resources);
            CinemaControls.Apply(window);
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
            targetSlot = slot;
            this.allowAppendAll = allowAppendAll;
            this.existingSources = new HashSet<string>(existingSources.Where(item => item != null && item.IsWeb)
                .Select(item => item.Url), StringComparer.Ordinal);
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(210) };
            timer.Tick += Sample;
            Get<Button>("LoadBilibili").Click += delegate { LoadLink(); };
            url.TextChanged += delegate
            {
                if (selecting)
                    return;
                CancelResolution();
                feedback.Text = "";
                if (requested != null && !requested.MatchesUrl(url.Text))
                {
                    int closing = generation + 1;
                    CloseBrowser();
                    if (closing != generation)
                        return;
                    entries = null;
                    parts.ItemsSource = null;
                    UpdateActions(false);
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
            window.Closed += delegate { CancelResolution(); timer.Stop(); CloseBrowser(); };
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

        public static Import Show(Window owner, EpisodeSource existing, int slot, EpisodeSource[] existingSources, bool allowAppendAll)
        {
            var dialog = new BilibiliDialog(owner, existing, slot, existingSources, allowAppendAll);
            dialog.window.ShowDialog();
            return dialog.result;
        }

        private T Get<T>(string name) where T : FrameworkElement { return (T)window.FindName(name); }
        private EpisodeSource CurrentEntry { get { return requested != null && requested.IsBangumi ? parts.SelectedItem as EpisodeSource : ready; } }

        private void CancelResolution()
        {
            var previous = resolving;
            resolving = null;
            if (previous != null)
            {
                previous.Cancel();
                feedback.Text = "";
            }
        }

        private async void LoadLink()
        {
            CancelResolution();
            Uri uri;
            var issue = BilibiliShareLink.Inspect(url.Text, out uri);
            if (issue != BilibiliShareLink.LinkIssue.None)
            {
                CloseBrowser();
                if (issue == BilibiliShareLink.LinkIssue.InvalidPart)
                    feedback.Text = "P 参数无效。请输入 1–" + EpisodePlaylist.MaxSlots + " 之间的整数。";
                else if (issue == BilibiliShareLink.LinkIssue.UnsupportedDomain)
                    feedback.Text = "链接域名不受支持。请输入 B 站投稿、番剧或 b23.tv 短链接。";
                else
                    feedback.Text = LinkHelp;
                return;
            }
            EpisodeSource source;
            if (BilibiliShareLink.TryEpisode(uri, out source))
            {
                OpenLink(source);
                return;
            }
            CloseBrowser();
            feedback.Text = "正在展开 B 站短链接…";
            using (var attempt = new CancellationTokenSource())
            {
                resolving = attempt;
                try { source = await BilibiliShareLink.ResolveAsync(uri, attempt.Token); }
                catch (WebException) { source = null; }
                catch (OperationCanceledException) { source = null; }
                if (resolving != attempt)
                    return;
                resolving = null;
            }
            if (source == null)
                feedback.Text = "短链接未能打开。请在 B 站打开作品，复制地址栏中的完整投稿或番剧链接。";
            else
                OpenLink(source);
        }

        private void OpenLink(EpisodeSource source)
        {
            ViewerFocus.ReturnToSurface(url);
            Open(source, false, preserveLinkText: true);
        }

        private async void Open(EpisodeSource source, bool preserveParts, bool preserveLinkText = false)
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
            if (!preserveLinkText)
                url.Text = source.Url;
            selecting = false;
            var opened = new BilibiliBrowser();
            browser = opened;
            surface.Children.Add(opened.View);
            opening = PlaybackState.Now;
            rejectedPart = false;
            feedback.Text = "正在打开 " + source.PartLabel + "…";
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
            if (ReportMissingPostPart(source))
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
            if (current != browser || source != requested || ReportMissingPostPart(source))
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
            else if (source.IsBangumi && rejectedPart && entries != null && allowAppendAll)
                feedback.Text = "当前集无法预览，可加入官方正片分集。";
            else if (rejectedPart)
                feedback.Text = source.IsBangumi ? "页面没有打开指定的番剧，请检查链接。" :
                    "该视频未打开 P" + source.Part + "。请核对分 P 序号或修改链接。";
            else if (access != null)
                feedback.Text = sample.Access == "trial"
                    ? "B 站当前仅提供试看。请关闭此窗口，在右上角账号管理检查登录状态，并确认会员权益。"
                    : access;
            else
                feedback.Text = PlaybackState.Now - opening > 20 ? "视频还未就绪，可重新打开链接。" :
                    "正在打开 " + (CurrentEntry ?? source).PartLabel + "…";
            bool verifiedRestricted = source.IsBangumi && access != null && CurrentEntry != null &&
                sample.EpisodeId == CurrentEntry.EpisodeId;
            UpdateActions(!rejectedPart && (ready != null || verifiedRestricted));
        }

        private bool ReportMissingPostPart(EpisodeSource source)
        {
            if (source.IsBangumi || entries == null || parts.SelectedIndex >= 0)
                return false;
            ready = null;
            feedback.Text = "该视频没有 P" + source.Part + "。目录共 " + entries.Length + " P，可从下方选取。";
            UpdateActions(false);
            return true;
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
            if (!source.IsBangumi || entries != null || catalogRequested || !allowAppendAll)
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
            parts.IsEnabled = selectingPart && (entries.Length > 1 || parts.SelectedIndex < 0);
            Get<DockPanel>("BiliPartsRow").Visibility = parts.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            addCurrent.IsEnabled = selectingPart && canAddCurrent;
            addAll.IsEnabled = allowAppendAll && selectingPart && (canAddCurrent || requested.IsBangumi);
            addCurrent.Visibility = addCurrent.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            addAll.Visibility = addAll.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            if (targetSlot > 0)
                addCurrent.Content = "补到第 " + targetSlot + " 格";
            else
                addCurrent.Content = requested != null && requested.IsBangumi ? "追加当前集" : "追加当前 P";
            addAll.Content = selectingPart ? requested.IsBangumi ? "追加全部 " + entries.Length + " 集正片" :
                "追加全部 " + entries.Length + " P" : "追加全部";
            int duplicates = selectingPart && addAll.Visibility == Visibility.Visible ? entries.Count(IsDuplicate) : 0;
            addCurrent.ToolTip = targetSlot == 0 ? AddHint(CurrentEntry != null && IsDuplicate(CurrentEntry) ? 1 : 0) : addCurrent.Content;
            addAll.ToolTip = AddHint(duplicates);
            var repeatNotice = Get<TextBlock>("BiliDuplicateNotice");
            repeatNotice.Text = duplicates == 0 ? "" : "已有 " + duplicates + " 条相同来源，仍可追加";
            repeatNotice.Visibility = duplicates == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        private bool IsDuplicate(EpisodeSource addition)
        {
            return existingSources.Contains(addition.Url);
        }

        private static string AddHint(int duplicates)
        {
            return duplicates == 0 ? "追加到分集表末尾" : "已有 " + duplicates + " 条相同来源，仍可追加";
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

using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using Microsoft.Win32;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private static readonly string[] SubtitleExtensions = { ".srt", ".ass", ".ssa" };
        private readonly List<string> subtitleFiles = new List<string>();
        private readonly Dictionary<string, int> subtitleTracks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private string localSubtitle;
        private string loadingSubtitle;
        private HashSet<int> previousTracks;
        private double subtitleDeadline;
        private string subtitleError;
        private bool refreshSubtitleFrame;
        private bool choosingSubtitle;
        private string webSubtitle = "";
        private string webSubtitleObserved;
        private BilibiliSubtitleOption[] webSubtitles;
        private bool webSubtitlesKnown;
        private bool webSubtitlesNeedLogin;

        private void ResetSubtitles()
        {
            if (settingsFrom == subtitles)
                ShowSettingsHome();
            subtitleFiles.Clear();
            subtitleTracks.Clear();
            localSubtitle = loadingSubtitle = null;
            embeddedSubtitle = null;
            previousTracks = null;
            subtitleError = null;
            refreshSubtitleFrame = false;
            ResetWebSubtitles();
        }

        private void ResetWebSubtitles()
        {
            webSubtitle = "";
            webSubtitles = null;
            webSubtitlesKnown = false;
            webSubtitlesNeedLogin = false;
            webSubtitleObserved = null;
            if (morePanel.IsVisible && settingsFrom == subtitles && web != null)
                OpenSubtitleSettings();
        }

        private void FindLocalSubtitles(string video)
        {
            string stem = Path.GetFileNameWithoutExtension(video);
            try
            {
                foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(video)))
                {
                    var candidate = Path.GetFileNameWithoutExtension(path);
                    if (IsSubtitle(path) && (candidate.Equals(stem, StringComparison.OrdinalIgnoreCase) ||
                        candidate.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase)))
                        subtitleFiles.Add(path);
                }
                subtitleFiles.Sort(StringComparer.OrdinalIgnoreCase);
                if (subtitleFiles.Count == 1)
                    SelectLocalSubtitle(subtitleFiles[0]);
            }
            catch (IOException)
            {
                subtitleError = "读不到同目录的字幕。可以手动导入。";
            }
            catch (UnauthorizedAccessException)
            {
                subtitleError = "读不到同目录的字幕。可以手动导入。";
            }
        }

        private static bool IsSubtitle(string path)
        {
            return Array.Exists(SubtitleExtensions, extension =>
                extension.Equals(Path.GetExtension(path), StringComparison.OrdinalIgnoreCase));
        }

        private string CurrentSubtitleLabel()
        {
            if (web != null)
            {
                var id = webSubtitleObserved ?? webSubtitle;
                if (id.Length == 0)
                    return "关闭";
                var option = webSubtitles == null ? null : Array.Find(webSubtitles, candidate =>
                    candidate != null && candidate.Id == id);
                return option == null ? "开启" : option.Label;
            }
            int selected = player.Spu;
            foreach (var file in subtitleTracks)
                if (file.Value == selected)
                    return Path.GetFileName(file.Key);
            return selected < 0 ? "关闭" : "开启";
        }

        private void OpenSubtitleSettings()
        {
            settingsOptions.Children.Clear();
            if (web != null)
            {
                var selected = webSubtitleObserved ?? webSubtitle;
                AddSettingsOption("关闭字幕", () => SelectWebSubtitle(""), selected.Length == 0, stayOpen: true);
                if (webSubtitles != null)
                    foreach (var option in webSubtitles)
                        if (option != null && !string.IsNullOrEmpty(option.Id) && !string.IsNullOrEmpty(option.Label))
                            AddSettingsOption(option.Label, () => SelectWebSubtitle(option.Id), selected == option.Id,
                                automationId: "WebSubtitle:" + option.Id, stayOpen: true);
                if (webSubtitlesNeedLogin)
                {
                    AddSettingsOption("未登录 · 登录后查看 CC 字幕", null);
                    HintAccountLogin("B 站");
                }
                else if (webSubtitles == null || webSubtitles.Length == 0)
                {
                    var episode = source.IsBangumi ? "当前集" : "当前分 P";
                    AddSettingsOption(webSubtitlesKnown || duration > 0 && PlaybackState.Now - webOpening > 8
                        ? episode + " 暂无可用 CC 字幕" : "正在读取" + episode + "的 CC 字幕…", null);
                }
            }
            else if (player != null)
            {
                int selectedTrack = player.Spu;
                AddSettingsOption("关闭字幕", () => SelectLocalSubtitle(null), selectedTrack < 0,
                    stayOpen: true, updateSelection: false);
                foreach (var path in subtitleFiles)
                {
                    int track;
                    AddSettingsOption(Path.GetFileName(path), () => SelectLocalSubtitle(path),
                        subtitleTracks.TryGetValue(path, out track) && selectedTrack == track,
                        stayOpen: true, updateSelection: false);
                }
                if (duration > 0)
                    foreach (var track in player.SpuDescription)
                        if (track.Id >= 0 && !subtitleTracks.ContainsValue(track.Id))
                            AddSettingsOption(track.Name, () => SelectEmbeddedSubtitle(track.Id),
                                selectedTrack == track.Id, stayOpen: true, updateSelection: false);
                AddSettingsOption("导入字幕文件…", QueueSubtitleImport, stayOpen: true, updateSelection: false);
            }
            OpenSettingsOptions("字幕", subtitles);
        }

        private void SelectWebSubtitle(string id)
        {
            webSubtitle = id;
            webSampleAfter = 0;
        }

        public Action CaptureBilibiliAccountRefresh()
        {
            var current = web;
            if (current == null)
                return null;
            // Only refresh the browser that was open when the account check started.
            return () =>
            {
                if (web == current && source != null)
                    OpenWeb(source);
            };
        }

        private void ReadWebSubtitles(BilibiliSample sample)
        {
            var previous = webSubtitles;
            var previousKnown = webSubtitlesKnown;
            var previousLogin = webSubtitlesNeedLogin;
            var previousSelected = webSubtitleObserved ?? webSubtitle;
            if (sample.SubtitleLoginRequired && !webSubtitlesNeedLogin)
                RoomLog.Write("BILI_CC_LOGIN_REQUIRED cid=" + sample.Cid);
            webSubtitlesNeedLogin = sample.SubtitleLoginRequired;
            if (webSubtitlesNeedLogin)
            {
                webSubtitles = null;
                webSubtitlesKnown = false;
            }
            if (sample.SubtitleAvailable && !webSubtitlesNeedLogin)
            {
                if (!webSubtitlesKnown)
                    RoomLog.Write("BILI_CC_OPTIONS cid=" + sample.Cid + " count=" +
                        (sample.SubtitleOptions == null ? 0 : sample.SubtitleOptions.Length));
                webSubtitlesKnown = true;
                webSubtitles = sample.SubtitleOptions;
            }
            webSubtitleObserved = sample.Subtitle;
            if (morePanel.IsVisible && settingsFrom == subtitles &&
                (previousKnown != webSubtitlesKnown || previousLogin != webSubtitlesNeedLogin ||
                    previousSelected != (webSubtitleObserved ?? webSubtitle) || !SameWebSubtitles(previous, webSubtitles)))
                OpenSubtitleSettings();
        }

        private static bool SameWebSubtitles(BilibiliSubtitleOption[] first, BilibiliSubtitleOption[] second)
        {
            if (first == second)
                return true;
            if (first == null || second == null || first.Length != second.Length)
                return false;
            for (int i = 0; i < first.Length; i++)
                if (first[i] != second[i] && (first[i] == null || second[i] == null ||
                    first[i].Id != second[i].Id || first[i].Label != second[i].Label))
                    return false;
            return true;
        }

        private void QueueSubtitleImport()
        {
            if (choosingSubtitle || player == null || source == null || state == null)
                return;
            var selectedPlayer = player;
            var selectedSource = source;
            int generation = mediaGeneration;
            long episodeRun = state.EpisodeRun;
            Func<bool> stillCurrent = () => selectedPlayer == player && selectedSource == source &&
                generation == mediaGeneration && state != null && state.EpisodeRun == episodeRun;
            choosingSubtitle = true;
            mainWindow.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                try
                {
                    if (!stillCurrent() || !morePanel.IsVisible || settingsFrom != subtitles)
                        return;
                    var dialog = new OpenFileDialog
                    {
                        Title = "导入外挂字幕", Filter = "字幕文件 (*.srt;*.ass;*.ssa)|*.srt;*.ass;*.ssa",
                        CheckFileExists = true, InitialDirectory = Path.GetDirectoryName(selectedSource.FilePath)
                    };
                    if (dialog.ShowDialog(mainWindow) != true || !stillCurrent())
                        return;
                    if (!IsSubtitle(dialog.FileName))
                    {
                        subtitleError = "请选择 SRT、ASS 或 SSA 字幕文件。";
                        return;
                    }
                    if (!subtitleFiles.Exists(path => path.Equals(dialog.FileName, StringComparison.OrdinalIgnoreCase)))
                        subtitleFiles.Add(dialog.FileName);
                    SelectLocalSubtitle(dialog.FileName);
                }
                finally { choosingSubtitle = false; }
            }));
        }

        private int? embeddedSubtitle;

        private void SelectEmbeddedSubtitle(int track)
        {
            SelectLocalSubtitle(null);
            embeddedSubtitle = track;
        }

        private void SelectLocalSubtitle(string path)
        {
            localSubtitle = path;
            embeddedSubtitle = path == null ? (int?)-1 : null;
            subtitleError = null;
            refreshSubtitleFrame = true;
        }

        private void UpdateLocalSubtitles(double now)
        {
            if (loadingSubtitle != null)
            {
                foreach (var track in player.SpuDescription)
                {
                    if (track.Id < 0 || previousTracks.Contains(track.Id))
                        continue;
                    subtitleTracks.Add(loadingSubtitle, track.Id);
                    RoomLog.Write("VLC_SUBTITLE_LOADED track=" + track.Id + " format=" + Path.GetExtension(loadingSubtitle));
                    loadingSubtitle = null;
                    break;
                }
                if (loadingSubtitle != null && now < subtitleDeadline)
                    return;
                if (loadingSubtitle != null)
                    FailSubtitle(loadingSubtitle);
            }
            if (localSubtitle == null)
            {
                if (embeddedSubtitle.HasValue)
                    ApplySubtitleTrack(embeddedSubtitle.Value, now);
                return;
            }
            int id;
            if (subtitleTracks.TryGetValue(localSubtitle, out id))
            {
                ApplySubtitleTrack(id, now);
                return;
            }
            previousTracks = new HashSet<int>();
            foreach (var track in player.SpuDescription)
                previousTracks.Add(track.Id);
            if (!player.AddSlave(MediaSlaveType.Subtitle, new Uri(localSubtitle).AbsoluteUri, true))
            {
                FailSubtitle(localSubtitle);
                return;
            }
            loadingSubtitle = localSubtitle;
            subtitleDeadline = now + 4;
        }

        private void ApplySubtitleTrack(int track, double now)
        {
            if (player.Spu != track)
            {
                player.SetSpu(track);
                if (player.Spu != track)
                    return;
            }
            if (!refreshSubtitleFrame)
                return;
            refreshSubtitleFrame = false;
            if (morePanel.IsVisible && settingsFrom == subtitles)
                OpenSubtitleSettings();
            // VLC composites subtitles on decoded frames. Refresh the paused picture locally.
            if (!state.Playing && !atEnd)
                SeekVlc(LocalPosition(state.PositionAt(now) + PersonalOffset, duration), now);
        }

        private void FailSubtitle(string path)
        {
            loadingSubtitle = null;
            if (string.Equals(localSubtitle, path, StringComparison.OrdinalIgnoreCase))
            {
                SelectLocalSubtitle(null);
                subtitleError = "VLC 未能载入字幕 " + Path.GetFileName(path);
                RoomLog.Write("VLC_SUBTITLE_LOAD_FAILED format=" + Path.GetExtension(path));
            }
        }
    }
}

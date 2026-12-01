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
        private string webSubtitle = "";
        private string webSubtitleObserved;
        private BilibiliSubtitleOption[] webSubtitles;
        private bool webSubtitlesKnown;
        private bool webSubtitlesNeedLogin;

        private void ResetSubtitles()
        {
            if (settingsFrom == subtitles)
                ShowSettingsHome(closeMore);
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
            if (localSubtitle != null)
                return Path.GetFileName(localSubtitle);
            return player.Spu < 0 ? "关闭" : "开启";
        }

        private void OpenSubtitleSettings()
        {
            settingsOptions.Children.Clear();
            if (web != null)
            {
                var selected = webSubtitleObserved ?? webSubtitle;
                AddSettingsOption("关闭字幕", () => SelectWebSubtitle(""), selected.Length == 0);
                if (webSubtitles != null)
                    foreach (var option in webSubtitles)
                        if (option != null && !string.IsNullOrEmpty(option.Id) && !string.IsNullOrEmpty(option.Label))
                            AddSettingsOption(option.Label, () => SelectWebSubtitle(option.Id), selected == option.Id);
                if (webSubtitlesNeedLogin)
                    AddSettingsOption("登录 B 站查看 CC 字幕…", () =>
                        mainWindow.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(LoginForSubtitle)));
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
                AddSettingsOption("关闭字幕", () => SelectLocalSubtitle(null), localSubtitle == null && selectedTrack < 0);
                foreach (var path in subtitleFiles)
                    AddSettingsOption(Path.GetFileName(path), () => SelectLocalSubtitle(path),
                        string.Equals(localSubtitle, path, StringComparison.OrdinalIgnoreCase));
                if (duration > 0)
                    foreach (var track in player.SpuDescription)
                        if (track.Id >= 0 && !subtitleTracks.ContainsValue(track.Id))
                            AddSettingsOption(track.Name, () => SelectEmbeddedSubtitle(track.Id),
                                localSubtitle == null && selectedTrack == track.Id);
                AddSettingsOption("导入字幕文件…", () =>
                    mainWindow.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ImportSubtitle)));
            }
            OpenSettingsOptions("字幕", subtitles);
        }

        private void SelectWebSubtitle(string id)
        {
            webSubtitle = id;
            webSampleAfter = 0;
        }

        private void LoginForSubtitle()
        {
            LoginBilibili(reopenSubmission: true);
        }

        public void LoginBilibili(bool reopenSubmission = false, bool manageAccount = false)
        {
            var current = web;
            BilibiliLoginWindow.Show(mainWindow, manageAccount);
            if (web == current && web != null && source != null && (source.IsBangumi || reopenSubmission))
                OpenWeb(source);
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
            if (sample.SubtitleLoginRequired && !webSubtitlesNeedLogin)
                RoomLog.Write("BILI_CC_LOGIN_REQUIRED cid=" + sample.Cid);
            webSubtitlesNeedLogin = sample.SubtitleLoginRequired;
            if (webSubtitlesNeedLogin)
            {
                webSubtitles = null;
                webSubtitlesKnown = false;
            }
            if (sample.SubtitleAvailable)
            {
                if (!webSubtitlesKnown)
                    RoomLog.Write("BILI_CC_OPTIONS cid=" + sample.Cid + " count=" +
                        (sample.SubtitleOptions == null ? 0 : sample.SubtitleOptions.Length));
                webSubtitlesKnown = true;
                webSubtitles = sample.SubtitleOptions;
            }
            webSubtitleObserved = sample.Subtitle;
        }

        private void ImportSubtitle()
        {
            if (player == null || source == null)
                return;
            var dialog = new OpenFileDialog
            {
                Title = "导入外挂字幕", Filter = "字幕文件 (*.srt;*.ass;*.ssa)|*.srt;*.ass;*.ssa",
                CheckFileExists = true, InitialDirectory = Path.GetDirectoryName(source.FilePath)
            };
            var selectedPlayer = player;
            if (dialog.ShowDialog(mainWindow) != true || player != selectedPlayer)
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

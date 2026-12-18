using System;
using System.Collections.Generic;
using System.Linq;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private const int ShortHistoryViewLimit = 2;
        private readonly LinkedList<ShortPreload> shortHistoryViews = new LinkedList<ShortPreload>();
        private readonly HashSet<string> shortHistoryOrder = new HashSet<string>(StringComparer.Ordinal);
        private bool hasShortHistoryPlan;
        private bool parkShortAhead;
        private ulong shortPlayableStamp;

        public void SetShortRetainedWorks(IEnumerable<ShortWork> previous)
        {
            hasShortHistoryPlan = IsShortVideo;
            shortHistoryOrder.Clear();
            if (!hasShortHistoryPlan)
                return;
            var active = state.Viewing.Short.Work;
            foreach (var url in previous.Where(work => work != null && (active == null || work.Url != active.Url))
                .Select(work => work.Url).Distinct(StringComparer.Ordinal).Take(ShortHistoryViewLimit))
                shortHistoryOrder.Add(url);
        }

        private bool IsShortBehind(string url)
        {
            return hasShortHistoryPlan ? shortHistoryOrder.Contains(url) :
                shortHistoryViews.Any(entry => entry.Work.Url == url);
        }

        private void MoveShortPreloadsBehindCursor()
        {
            if (!hasShortHistoryPlan)
                return;
            foreach (var entry in shortPreloads.Values.Where(entry =>
                entry.FromHistory && entry.Ready && shortHistoryOrder.Contains(entry.Work.Url)).ToArray())
            {
                shortPreloads.Remove(entry.Work.Url);
                shortPreloadOrder.Remove(entry.Work.Url);
                shortHistoryViews.AddFirst(entry);
            }
        }

        private void PruneShortHistoryViews()
        {
            if (!hasShortHistoryPlan)
                return;
            foreach (var entry in shortHistoryViews.Where(entry => !shortHistoryOrder.Contains(entry.Work.Url)).ToArray())
            {
                RemoveShortHistoryView(entry.Work.Url);
                ReleaseShortPreload(entry);
            }
        }

        private bool StartingHistoryReplay
        {
            get { return shortOpeningPath == ShortOpeningPath.History && !shortForegroundPresented; }
        }

        private ShortPreload TakeShortPlayback(ShortWork work)
        {
            parkShortAhead = work != null && IsShortBehind(work.Url);
            var soloPage = TakeSoloShortPage(work);
            if (soloPage != null)
                return soloPage;
            if (work != null)
            {
                var entry = RemoveShortHistoryView(work.Url);
                if (entry != null)
                {
                    if (entry.Ready)
                        return entry;
                    RoomLog.Write("SHORT_HISTORY_STALE url=" + work.Url);
                    ReleaseShortPreload(entry);
                }
            }
            return TakeShortPreload(work);
        }

        private void ParkShortHistoryView(ShortWork work)
        {
            bool ahead = parkShortAhead;
            parkShortAhead = false;
            if (work == null || openingShortUrl != work.Url || shortPlayableStamp == 0 || playbackFailed)
                return;
            var entry = new ShortPreload(work)
            {
                Bilibili = web,
                Douyin = douyin,
                Stamp = shortPlayableStamp,
                FromHistory = true,
                Attempted = true
            };
            if (!HasShortPreloadView(entry) || !entry.Ready || web != null && (web.Settings || webAccess != null))
                return;

            PositionShortPreload(entry.View);
            if (web != null)
            {
                web.MediaInput -= OnMediaInput;
                web.ShortcutInput -= OnWebShortcut;
                entry.Pending = web.HoldFrame(rewind: true);
                web = null;
            }
            else
            {
                douyin.MediaInput -= OnMediaInput;
                douyin.ShortcutInput -= OnWebShortcut;
                entry.Pending = douyin.HoldFrame(rewind: true);
                douyin = null;
                douyinWork = null;
            }
            var replaced = RemoveShortHistoryView(work.Url);
            if (replaced != null)
                ReleaseShortPreload(replaced);
            ShortPreload duplicate;
            if (shortPreloads.TryGetValue(work.Url, out duplicate))
                RemoveShortPreload(duplicate);
            if (ahead)
            {
                if (shortPreloads.Count >= ShortForwardLimit)
                    RemoveShortPreload(shortPreloads[shortPreloadOrder.Last()]);
                shortPreloads.Add(work.Url, entry);
                shortPreloadOrder.Insert(0, work.Url);
                RoomLog.Write("SHORT_HISTORY_FORWARD count=" + shortPreloads.Count + " url=" + work.Url);
                return;
            }
            if (shortHistoryViews.Count >= ShortHistoryViewLimit)
            {
                ReleaseShortPreload(shortHistoryViews.Last.Value);
                shortHistoryViews.RemoveLast();
            }
            shortHistoryViews.AddFirst(entry);
            RoomLog.Write("SHORT_HISTORY_PARK count=" + shortHistoryViews.Count + " url=" + work.Url);
        }

        private ShortPreload RemoveShortHistoryView(string url)
        {
            for (var node = shortHistoryViews.First; node != null; node = node.Next)
            {
                if (node.Value.Work.Url != url)
                    continue;
                shortHistoryViews.Remove(node);
                return node.Value;
            }
            return null;
        }

        private void ClearShortHistoryViews(ShortPlatform? platform = null)
        {
            if (!platform.HasValue)
            {
                hasShortHistoryPlan = false;
                shortHistoryOrder.Clear();
                parkShortAhead = false;
            }
            for (var node = shortHistoryViews.First; node != null;)
            {
                var next = node.Next;
                var entry = node.Value;
                if (!platform.HasValue || ShortUsesPlatform(entry.Work, platform.Value))
                {
                    shortHistoryViews.Remove(node);
                    ReleaseShortPreload(entry);
                    RoomLog.Write("SHORT_HISTORY_DROP url=" + entry.Work.Url);
                }
                node = next;
            }
        }
    }
}

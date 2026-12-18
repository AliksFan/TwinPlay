using System;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private ShortPreload startupShortPage, soloShortResumePage;
        private long soloShortResumeSelection;
        private bool shortMemoryPressure;
        private double nextShortMemoryCheck;
        private SafeWaitHandle shortMemoryNotification;

        public bool ShortMemoryPressure { get { return shortMemoryPressure; } }
        public event Action<bool> ShortMemoryPressureChanged;

        private bool CanLoadStartupShort
        {
            get { return !inRoom && !shortMemoryPressure && !holdingForSolo &&
                (!IsShortVideo || state.Viewing.Short.Work == null); }
        }

        private bool CanPumpStartupShort
        {
            get { return startupShortPage != null && !startupShortPage.Attempted && CanLoadStartupShort; }
        }

        public void SetStartupShortWork(ShortWork work)
        {
            if (startupShortPage != null && work != null && startupShortPage.Work.Url == work.Url)
                return;
            DropSoloShortPage(ref startupShortPage, "startup-change");
            if (work == null || !CanLoadStartupShort || soloShortResumePage != null)
                return;
            startupShortPage = new ShortPreload(work);
            PumpShortPreloads();
        }

        private bool CheckingRetainedShortStamp
        {
            get { return !shortForegroundPresented &&
                (shortOpeningPath == ShortOpeningPath.History || shortOpeningPath == ShortOpeningPath.Resume); }
        }

        private bool StartingShortAtSavedPosition
        {
            get { return StartingHistoryReplay || IsShortVideo && !shortForegroundPresented &&
                state.Viewing.Short.Selection == soloShortResumeSelection; }
        }

        private ShortPreload TakeSoloShortPage(ShortWork work)
        {
            if (work == null || inRoom)
                return null;
            var resume = soloShortResumePage;
            if (resume != null)
            {
                soloShortResumePage = null;
                if (state.Viewing.Short.Selection == soloShortResumeSelection && resume.Work.Url == work.Url && resume.Ready)
                {
                    RoomLog.Write("SHORT_SOLO_RESUME stamp=" + resume.Stamp + " url=" + work.Url);
                    return resume;
                }
                RoomLog.Write("SHORT_SOLO_PAGE_DROP reason=resume-stale url=" + resume.Work.Url);
                ReleaseShortPreload(resume);
            }
            var startup = startupShortPage;
            startupShortPage = null;
            if (startup == null)
                return null;
            if (startup.Work.Url != work.Url || !startup.Ready && !startup.CanTakeInFlight)
            {
                RoomLog.Write("SHORT_SOLO_PAGE_DROP reason=startup-miss url=" + startup.Work.Url);
                ReleaseShortPreload(startup);
                return null;
            }
            // The old pump has lost ownership before cancellation can wake its continuation.
            var loading = startup.Loading;
            startup.Loading = null;
            if (loading != null)
                loading.Cancel();
            RoomLog.Write("SHORT_STARTUP_TAKE status=" + (startup.Ready ? "warm" : "inflight") +
                " leadMs=" + (long)((PlaybackState.Now - startup.StartedAt) * 1000) + " url=" + work.Url);
            return startup;
        }

        private void ParkSoloShort(ShortWork work)
        {
            DropSoloShortPage(ref soloShortResumePage, "replace");
            if (shortMemoryPressure || work == null || work.Url != openingShortUrl || !shortForegroundPresented ||
                playbackFailed || shortPlayableStamp == 0 || web != null && (web.Settings || webAccess != null))
                return;
            var entry = new ShortPreload(work)
            {
                Bilibili = web, Douyin = douyin, Stamp = shortPlayableStamp, FromSoloResume = true, Attempted = true
            };
            if (!entry.Ready)
                return;

            // Clear old interaction handlers and viewport state before the renderer is parked.
            PrepareShortMediaSwitch();
            ResetWorkSocial();
            PositionShortPreload(entry.View);
            if (web != null)
            {
                web.MediaInput -= OnMediaInput;
                web.ShortcutInput -= OnWebShortcut;
                entry.Pending = web.HoldFrame(park: true);
                web = null;
            }
            else
            {
                douyin.MediaInput -= OnMediaInput;
                douyin.ShortcutInput -= OnWebShortcut;
                entry.Pending = douyin.HoldFrame(park: true);
                douyin = null;
                douyinWork = null;
            }
            soloShortResumePage = entry;
            RoomLog.Write(string.Format(CultureInfo.InvariantCulture,
                "SHORT_SOLO_PARK stamp={0} position={1:F3} rate={2} playing={3} url={4}", entry.Stamp,
                webPosition ?? state.PositionAt(PlaybackState.Now), state.Rate, state.Playing && !atEnd, work.Url));
        }

        private void DropSoloShortPage(ref ShortPreload page, string reason)
        {
            var entry = page;
            page = null;
            if (entry == null)
                return;
            RoomLog.Write("SHORT_SOLO_PAGE_DROP reason=" + reason + " url=" + entry.Work.Url);
            ReleaseShortPreload(entry);
        }

        private void ClearSoloShortPages(string reason)
        {
            DropSoloShortPage(ref startupShortPage, reason);
            DropSoloShortPage(ref soloShortResumePage, reason);
        }

        private void DropSoloShortPlatform(ShortPlatform platform)
        {
            if (startupShortPage != null && ShortUsesPlatform(startupShortPage.Work, platform))
                DropSoloShortPage(ref startupShortPage, "account");
            if (soloShortResumePage != null && ShortUsesPlatform(soloShortResumePage.Work, platform))
                DropSoloShortPage(ref soloShortResumePage, "account");
        }

        public void SetShortMemoryPressure(bool pressure)
        {
            if (shortMemoryPressure == pressure)
                return;
            shortMemoryPressure = pressure;
            RoomLog.Write("SHORT_MEMORY_PRESSURE active=" + pressure);
            if (pressure && !inRoom)
            {
                ClearSoloShortPages("memory");
                ClearShortHistoryViews();
                foreach (var entry in shortPreloads.Values)
                {
                    ReleaseShortPreload(entry);
                    entry.Attempted = false;
                }
            }
            else if (!pressure)
                PumpShortPreloads();
            var changed = ShortMemoryPressureChanged;
            if (changed != null)
                changed(pressure);
        }

        private void CheckShortMemoryPressure()
        {
            var now = PlaybackState.Now;
            if (now < nextShortMemoryCheck)
                return;
            nextShortMemoryCheck = now + 1;
            if (soloShortResumePage != null && !soloShortResumePage.Ready)
                DropSoloShortPage(ref soloShortResumePage, "navigation");
            if (shortMemoryNotification == null)
                shortMemoryNotification = CreateMemoryResourceNotification(0); // LowMemoryResourceNotification
            bool pressure;
            if (!shortMemoryNotification.IsInvalid && QueryMemoryResourceNotification(shortMemoryNotification, out pressure))
                SetShortMemoryPressure(pressure);
        }

        [DllImport("kernel32.dll")]
        private static extern SafeWaitHandle CreateMemoryResourceNotification(int notificationType);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryMemoryResourceNotification(SafeWaitHandle notification,
            [MarshalAs(UnmanagedType.Bool)] out bool signaled);
    }
}

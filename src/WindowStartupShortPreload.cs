using System;
using System.Linq;
using ShortPick = TwinPlay.ShortChannelRotation.Candidate;

namespace TwinPlay
{
    internal sealed partial class WindowController
    {
        private bool startupShortAllowed, startupShortFinished;
        private ShortPick startupShortPick;

        private void AttachStartupShortPreload()
        {
            AttachStartupShortCompatibility();
            player.ShortMemoryPressureChanged += OnShortMemoryPressureChanged;
            shortRotation.Updated += ConsiderStartupShortPreload;
        }

        private void OnShortMemoryPressureChanged(bool pressure)
        {
            if (!pressure)
            {
                ConsiderStartupShortPreload();
                ConsiderShortReservation();
            }
            else if (solo != null && shortFlight == null)
            {
                startupShortPick = null;
                SuspendSoloShortFeeds();
            }
        }

        private void SuspendSoloShortFeeds()
        {
            shortRotation.Invalidate(source => true, forgetMisses: false);
            biliFeed.SuspendPage();
            foreach (var feed in douyinFeeds.Values)
            {
                if (feed.View != null)
                    shortFeedMount.Children.Remove(feed.View);
                feed.SuspendPage();
            }
        }

        partial void AttachStartupShortCompatibility();

        partial void OnStartupShortPreloadAllowed()
        {
            AllowStartupShortPreload();
        }

        internal void AllowStartupShortPreload()
        {
            if (closing || solo == null || host != null || guest != null || startupShortFinished)
                return;
            startupShortAllowed = true;
            ConsiderStartupShortPreload();
        }

        private void ConsiderStartupShortPreload()
        {
            if (!startupShortAllowed || startupShortFinished || closing || solo == null || host != null || guest != null)
                return;
            var active = ActiveShort;
            if (active != null && active.Work != null)
                return;
            var ordered = AvailableShortSources();
            if (startupShortPick != null &&
                (!ordered.Contains(startupShortPick.Source) || !shortRotation.IsUsable(startupShortPick, null)))
            {
                startupShortPick = null;
                player.SetStartupShortWork(null);
            }
            // Foreground activity owns further reads once the user enters short-video mode.
            if (active != null || player.ShortMemoryPressure || !webViewRuntime.State.CanUseWebView)
                return;
            shortRotation.Prepare(ordered, 0, null, retryFailures: false);
            if (startupShortPick == null)
            {
                ShortSource[] skipped;
                startupShortPick = shortRotation.Choose(ordered, null, out skipped);
                if (startupShortPick != null)
                    RoomLog.Write("SHORT_STARTUP_CANDIDATE source=" + startupShortPick.Source + " url=" + startupShortPick.Work.Url);
            }
            if (startupShortPick != null)
                player.SetStartupShortWork(startupShortPick.Work);
        }

        private ShortPick ChooseShortPick(ShortSource[] ordered, ShortWork current, out ShortSource[] skipped, ShortWork[] recent)
        {
            if (current == null && startupShortPick != null && ordered.Contains(startupShortPick.Source) &&
                shortRotation.IsUsable(startupShortPick, null, recent))
            {
                skipped = ordered.TakeWhile(source => source != startupShortPick.Source)
                    .Where(source => shortRotation.Pending(new[] { source }).Any()).ToArray();
                return startupShortPick;
            }
            return shortRotation.Choose(ordered, current, out skipped, recent);
        }

        private void EndStartupShortPreload(bool preservePage = false)
        {
            if (startupShortFinished)
                return;
            startupShortFinished = true;
            startupShortPick = null;
            if (!preservePage)
                player.SetStartupShortWork(null);
        }
    }
}

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace TwinPlay
{
    internal sealed partial class WindowController
    {
        private Room suspendedSolo;
        private PlaybackState personalPlayhead;

        private void OpenSoloModeMenu()
        {
            if (solo == null)
                return;
            var menu = NewRoomMenu(Get<Button>("SoloModeButton"));
            AutomationProperties.SetName(menu, "观看模式");
            foreach (var mode in new[] { RoomMode.Free, RoomMode.Cinema, RoomMode.ShortVideo })
            {
                var choice = new MenuItem
                {
                    Header = ViewingModeName(mode), IsCheckable = true, IsChecked = solo.Playback.Viewing.Mode == mode
                };
                AutomationProperties.SetAutomationId(choice, "SoloMode" + mode);
                choice.Click += delegate { ChangeSoloMode(mode); };
                menu.Items.Add(choice);
            }
            menu.IsOpen = true;
        }

        private void ChangeSoloMode(RoomMode mode)
        {
            if (solo == null || playback == null || solo.Playback.Viewing.Mode == mode)
                return;

            bool leavingShort = ActiveShort != null;
            if (leavingShort)
                EndStartupShortPreload();
            SaveSoloProgress();
            solo.SetSoloPlayhead(player.SnapshotForSolo());
            EpisodePlaylist seed = null;
            PlaybackState restoreFree = null;
            var longPlayback = solo.LongPlayback;
            if (mode == RoomMode.Cinema && solo.LongMode == RoomMode.Free)
            {
                // The saved long playhead in short mode is already frozen.
                personalPlayhead = ActiveShort != null ? longPlayback : longPlayback.SnapshotAt(PlaybackState.Now);
                seed = episodes.CaptureCinemaSeed();
            }
            else if (mode == RoomMode.Free && solo.LongMode == RoomMode.Cinema)
            {
                int slot = episodes.PersonalSlotForCinema(longPlayback.Slot);
                if (slot == 0)
                    restoreFree = personalPlayhead ?? new PlaybackState(0, false, 0, PlaybackState.Now, 1, 0, 0, false, 1);
                else
                {
                    double position = ActiveShort != null ? longPlayback.Position : longPlayback.PositionAt(PlaybackState.Now);
                    restoreFree = new PlaybackState(longPlayback.Revision, longPlayback.Playing, position, PlaybackState.Now,
                        slot, longPlayback.EpisodeRun, longPlayback.Timeline, longPlayback.AutoAdvance, slot,
                        longPlayback.Rate, longPlayback.SkipIntroSeconds);
                }
                personalPlayhead = null;
            }

            if (solo.SetMode(mode, seed, restoreFree))
            {
                player.CompleteGuide(GuideTopic.Mode);
                Get<Button>("RestartSoloEpisode").Visibility = Visibility.Collapsed;
                RoomLog.Write("SOLO_MODE " + mode + " " + solo.Playback);
                SetPlaybackState(solo.Playback);
                if (leavingShort)
                    SuspendSoloShortFeeds();
            }
        }

        private void SuspendSoloForRoom(bool asHost)
        {
            if (!startupShortFinished)
            {
                EndStartupShortPreload();
                ResetShortReservations();
                SuspendSoloShortFeeds();
            }
            SaveSoloProgress();
            if (!asHost)
            {
                CancelShortFlight();
                ResetShortReservations();
            }
            var displayed = player.SnapshotForSolo();
            solo.SetSoloPlayhead(displayed.PausedAt(displayed.Position));
            episodes.SuspendSoloCinema(asHost);
            suspendedSolo = solo;
            solo = null;
        }
    }
}

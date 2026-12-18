using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Brushes = System.Windows.Media.Brushes;
using LibVLCSharp.Shared;
using LibVLCSharp.Shared.Structures;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private static readonly TrackDescription[] NoAudioTracks = new TrackDescription[0];
        private Button audioTracksButton;
        private TextBlock audioTracksValue;
        private TrackDescription[] audioTracks = NoAudioTracks;
        private int observedAudioTrack = -1;
        private int? requestedAudioTrack;
        private double readAudioTracksAfter, audioTrackDeadline;

        private void InitializeAudioTracks()
        {
            audioTracksButton = Find<Button>("AudioTracks");
            audioTracksValue = Find<TextBlock>("AudioTracksValue");
            audioTracksButton.Click += delegate
            {
                readAudioTracksAfter = 0;
                UpdateAudioTracks();
                if (audioTracks.Length < 2)
                    return;
                RenderAudioTracks();
                OpenSettingsOptions("音轨", audioTracksButton);
            };
        }

        private void ResetAudioTracks()
        {
            audioTracks = NoAudioTracks;
            observedAudioTrack = -1;
            requestedAudioTrack = null;
            readAudioTracksAfter = 0;
            audioTracksButton.Visibility = Visibility.Collapsed;
            audioTracksValue.Text = "";
            if (settingsFrom == audioTracksButton)
                ShowSettingsHome();
        }

        private void UpdateAudioTracks()
        {
            if (player == null || duration <= 0 || playbackFailed)
                return;

            double now = PlaybackState.Now;
            if (requestedAudioTrack.HasValue)
            {
                if (player.AudioTrack == requestedAudioTrack.Value)
                {
                    requestedAudioTrack = null;
                    readAudioTracksAfter = 0;
                }
                else if (now >= audioTrackDeadline)
                {
                    requestedAudioTrack = null;
                    ShowRoomFeedback("VLC 未能切换音轨。", Brushes.White);
                }
            }

            if (!morePanel.IsVisible || now < readAudioTracksAfter)
                return;
            readAudioTracksAfter = now + 0.5;
            var tracks = (player.AudioTrackDescription ?? NoAudioTracks).Where(track => track.Id >= 0)
                .GroupBy(track => track.Id).Select(group => group.First()).ToArray();
            int selected = player.AudioTrack;
            bool changed = selected != observedAudioTrack || !audioTracks.SequenceEqual(tracks);
            audioTracks = tracks;
            observedAudioTrack = selected;
            audioTracksButton.Visibility = tracks.Length >= 2 ? Visibility.Visible : Visibility.Collapsed;
            if (tracks.Length < 2)
            {
                if (settingsFrom == audioTracksButton)
                    ShowSettingsHome();
                return;
            }

            int current = Array.FindIndex(tracks, track => track.Id == selected);
            string label = current < 0 ? "未选中" : AudioTrackLabel(current);
            audioTracksValue.Text = label;
            AutomationProperties.SetName(audioTracksButton, "音轨 " + label);
            if (changed && settingsFrom == audioTracksButton)
                RenderAudioTracks();
        }

        private string AudioTrackLabel(int index)
        {
            string name = audioTracks[index].Name;
            string number = (index + 1).ToString(CultureInfo.CurrentCulture);
            if (string.IsNullOrWhiteSpace(name))
                return "音轨 " + number;
            return audioTracks.Count(track => track.Name == name) > 1 ? name + "（音轨 " + number + "）" : name;
        }

        private void RenderAudioTracks()
        {
            settingsOptions.Children.Clear();
            var mediaPlayer = player;
            for (var index = 0; index < audioTracks.Length; index++)
            {
                int id = audioTracks[index].Id;
                AddSettingsOption(AudioTrackLabel(index), () => SelectAudioTrack(mediaPlayer, id),
                    observedAudioTrack == id, "AudioTrack" + id.ToString(CultureInfo.InvariantCulture),
                    stayOpen: true, updateSelection: false);
            }
        }

        private void SelectAudioTrack(MediaPlayer mediaPlayer, int id)
        {
            if (player != mediaPlayer || !audioTracks.Any(track => track.Id == id) ||
                !requestedAudioTrack.HasValue && mediaPlayer.AudioTrack == id)
                return;
            if (!mediaPlayer.SetAudioTrack(id))
            {
                ShowRoomFeedback("VLC 未能切换音轨。", Brushes.White);
                return;
            }

            requestedAudioTrack = id;
            audioTrackDeadline = PlaybackState.Now + 2;
            UpdateAudioTracks();
        }
    }
}

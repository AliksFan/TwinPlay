using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace TwinPlay
{
    internal static class PublicShortRoomDriver
    {
        public static int Main()
        {
            var streams = new List<Stream>();
            HostSession session = null;
            PlaybackState state = null;
            Guid reservation = Guid.Empty;
            using (var relay = RelayHostTransport.OpenWithRoomCode(stream =>
            {
                var owner = Volatile.Read(ref session);
                if (owner == null)
                {
                    stream.Dispose();
                    return;
                }
                lock (streams)
                    streams.Add(stream);
                owner.AcceptRelay(stream);
            }, null, () => new byte[0]))
            {
                var room = new HostSession(null, Guid.NewGuid(), "Public playback QA",
                    EpisodePlaylist.FromSources(new EpisodeSource[0]), null, (s, m) => { },
                    (s, next) => Volatile.Write(ref state, next), (s, l) => { }, (s, j) => { }, relay,
                    settings: new RoomSettings(RoomMode.ShortVideo, false));
                Volatile.Write(ref session, room);
                Console.WriteLine(relay.RoomCode);
                try
                {
                    string command;
                    while ((command = Console.ReadLine()) != null)
                    {
                        var current = Volatile.Read(ref state);
                        switch (command)
                        {
                            case "bilibili":
                                Console.WriteLine(room.PublishShortWork(current.Viewing.Short.Selection,
                                    ShortWork.Bilibili("BV1Kb411W75N", 2)));
                                break;
                            case "douyin":
                            case "douyin-portrait":
                                Console.WriteLine(room.PublishShortWork(current.Viewing.Short.Selection,
                                    ShortWork.Douyin(command == "douyin" ? "7712737964660477224" : "7714327072948194560")));
                                break;
                            case "pause":
                                room.RequestPlayback(PlaybackAction.Pause, 0, current.EpisodeRun);
                                Console.WriteLine("Paused");
                                break;
                            case "reserve-bilibili":
                            case "reserve-douyin":
                            case "reserve-douyin-early":
                                reservation = Guid.NewGuid();
                                room.ReserveShortWork(current.Viewing.Short.Selection, reservation,
                                    command == "reserve-bilibili" ? ShortWork.Bilibili("BV1Kb411W75N", 2) :
                                        ShortWork.Douyin(command == "reserve-douyin-early" ? "7695019583799495931" : "7712737964660477224"));
                                Console.WriteLine("Reserved");
                                break;
                            case "use-reservation":
                                Console.WriteLine(room.UseShortReservation(current.Viewing.Short.Selection, reservation, Guid.Empty));
                                break;
                            case "reset-short":
                                room.SetRoomMode(RoomMode.Free);
                                Console.WriteLine(room.SetRoomMode(RoomMode.ShortVideo));
                                break;
                            case "drop-first":
                                lock (streams)
                                    streams[0].Dispose();
                                Console.WriteLine("Dropped");
                                break;
                            case "chat":
                                Console.WriteLine(room.SendChat(Guid.NewGuid(), "Public replay test chat"));
                                break;
                            default:
                                throw new ArgumentException(command);
                        }
                    }
                }
                finally { room.End(); }
            }
            return 0;
        }
    }
}

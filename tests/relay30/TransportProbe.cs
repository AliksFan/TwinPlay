using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TwinPlay
{
    internal static class TransportProbe
    {
        public static void Main()
        {
            var primaryPeers = new BlockingCollection<Stream>();
            var otherPeers = new BlockingCollection<Stream>();
            var primaryStatus = new BlockingCollection<string>();
            var otherStatus = new BlockingCollection<string>();
            using (var primary = RelayHostTransport.Open(primaryPeers.Add, primaryStatus.Add))
            using (var other = RelayHostTransport.Open(otherPeers.Add, otherStatus.Add))
            {
                var original = primary.Invitation;
                Check(original != other.Invitation && RelayTransport.IsInvitation(" " + original + "\r\n"), "invite encoding");
                ExpectFailure("TPR1.bad", RelayFailure.InvalidInvitation);
                CheckCertificateRejections(original);
                Coordinate("AUTH " + original + " " + other.Invitation);

                // Start two joins concurrently. Identify each accepted pair using a guest-side marker.
                var joins = new[] { Task.Run(() => JoinWithMarker(original, 1)), Task.Run(() => JoinWithMarker(original, 2)) };
                Check(Task.WaitAll(joins, 15000), "simultaneous joins");
                var hosts = new Stream[2];
                foreach (var ignored in joins)
                {
                    var peer = Take(primaryPeers);
                    int marker = peer.ReadByte();
                    Check(marker >= 1 && marker <= 2 && hosts[marker - 1] == null, "one callback per routed guest");
                    hosts[marker - 1] = peer;
                }

                using (var guest1 = joins[0].Result)
                using (var guest2 = joins[1].Result)
                using (var host1 = hosts[0])
                using (var host2 = hosts[1])
                using (var independent = RelayTransport.Connect(other.Invitation, CancellationToken.None))
                using (var independentHost = Take(otherPeers))
                {
                    var transfers = new[] { Task.Run(() => Exchange(host1, guest1, 1)),
                                            Task.Run(() => Exchange(host2, guest2, 3)) };
                    Check(Task.WaitAll(transfers, 20000), "both guests completed duplex Wire transfers");
                    OneByte(independentHost, independent, 33);
                    Console.WriteLine("PASS two simultaneous guests, a separate room, and distinct duplex Wire payloads");

                    Coordinate("MARK_HEALTHY");
                    CheckSlowGuest(original, primaryPeers, host1, guest1, host2, guest2);
                    Coordinate("DROP_CONTROL");
                    WaitForStatus(primaryStatus, "中断");
                    OneByte(host1, guest1, 41);
                    OneByte(host2, guest2, 42);
                    WaitForStatus(primaryStatus, "已重新连接");
                    Check(primary.Invitation == original, "stable invitation after control disconnect");
                    using (var joinedAgain = RelayTransport.Connect(original, CancellationToken.None))
                    using (var newHostSide = Take(primaryPeers))
                        OneByte(newHostSide, joinedAgain, 43);
                    Console.WriteLine("PASS isolated slow peer and recovery of the same invitation after control loss");

                    Coordinate("RESTART");
                    CheckDisconnected(guest1);
                    CheckDisconnected(guest2);
                    CheckDisconnected(independent);
                    WaitForStatus(primaryStatus, "已重新连接");
                    WaitForStatus(otherStatus, "已重新连接");
                    using (var restoredGuest = RelayTransport.Connect(original, CancellationToken.None))
                    using (var restoredHost = Take(primaryPeers))
                    {
                        OneByte(restoredHost, restoredGuest, 51);
                        primary.Dispose();
                        CheckDisconnected(restoredGuest);
                        ExpectFailure(original, RelayFailure.Ended);
                    }
                    using (var independentGuest = RelayTransport.Connect(other.Invitation, CancellationToken.None))
                    using (var otherHost = Take(otherPeers))
                        OneByte(otherHost, independentGuest, 52);
                    other.Dispose();
                    ExpectFailure(other.Invitation, RelayFailure.Ended);
                    Coordinate("CHECK_CLEANUP");
                    Console.WriteLine("PASS restart, both stable invitations, explicit end and relay cleanup");
                }
            }
        }

        private static void CheckCertificateRejections(string invitation)
        {
            const string name = "TWINPLAY_RELAY_CERT_SHA256";
            var pin = Environment.GetEnvironmentVariable(name);
            try
            {
                Environment.SetEnvironmentVariable(name, new string('0', 64));
                ExpectFailure(invitation, RelayFailure.Identity);
                Environment.SetEnvironmentVariable(name, null);
                ExpectFailure(invitation, RelayFailure.Identity);
            }
            finally
            {
                Environment.SetEnvironmentVariable(name, pin);
            }
            Console.WriteLine("PASS rejected an incorrect leaf pin and an untrusted certificate without a pin");
        }

        private static void CheckSlowGuest(string invitation, BlockingCollection<Stream> peers,
            Stream host1, Stream guest1, Stream host2, Stream guest2)
        {
            using (RelayTransport.Connect(invitation, CancellationToken.None))
            using (var slowHost = Take(peers))
            {
                slowHost.WriteTimeout = 10000;
                Coordinate("PREPARE_SLOW_PAIR");
                var stall = Task.Run(() =>
                {
                    var buffer = new byte[65536];
                    try
                    {
                        for (int i = 0; i < 1024; i++)
                            slowHost.Write(buffer, 0, buffer.Length);
                    }
                    catch (IOException)
                    {
                        return true;
                    }
                    return false;
                });
                // The runner constrains only the slow pair's socket buffers.
                Coordinate("WAIT_FOR_SLOW_WRITE");
                OneByte(host1, guest1, 31);
                OneByte(host2, guest2, 32);
                Check(!stall.IsCompleted, "healthy pairs respond while the slow pair is blocked");
                Check(stall.Wait(14000) && stall.Result, "slow pair lost its connection");
                OneByte(host1, guest1, 34);
            }
        }

        private static Stream JoinWithMarker(string invitation, byte marker)
        {
            var peer = RelayTransport.Connect(invitation, CancellationToken.None);
            peer.WriteByte(marker);
            return peer;
        }

        private static Stream Take(BlockingCollection<Stream> peers)
        {
            Stream peer;
            Check(peers.TryTake(out peer, 12000), "host data connection callback");
            return peer;
        }

        private static void Exchange(Stream host, Stream guest, int seed)
        {
            var fromHost = Task.Run(() => WritePayload(host, seed));
            var fromGuest = Task.Run(() => WritePayload(guest, seed + 1));
            ReadPayload(guest, seed);
            ReadPayload(host, seed + 1);
            Task.WaitAll(fromHost, fromGuest);
        }

        private static string Bvid(int seed, int slot)
        {
            return "BV" + (seed * EpisodePlaylist.MaxSlots + slot).ToString("D10", CultureInfo.InvariantCulture);
        }

        private static void WritePayload(Stream stream, int seed)
        {
            var playlist = EpisodePlaylist.FromSources(Enumerable.Range(1, EpisodePlaylist.MaxSlots)
                .Select(slot => new EpisodeSource(Bvid(seed, slot), slot, 0, null)));
            var payload = Wire.Playlist(playlist);
            Check(payload.Length == 65543, "max encoded playlist size");
            stream.Write(payload, 0, payload.Length);
            foreach (var packet in new ComparisonFrame(Guid.NewGuid(), seed, seed + 0.25, Jpeg(seed)).Encode())
                stream.Write(packet, 0, packet.Length);
        }

        private static void ReadPayload(Stream stream, int seed)
        {
            using (var packet = Wire.Read(stream))
            {
                Check(packet.ReadByte() == (byte)Message.EpisodePlaylist, "playlist message type");
                var playlist = EpisodePlaylist.Read(packet);
                Wire.RequireEnd(packet);
                Check(playlist.Length == EpisodePlaylist.MaxSlots, "max playlist count");
                for (int slot = 1; slot <= playlist.Length; slot++)
                    Check(playlist.At(slot).Part == slot && playlist.At(slot).Bvid == Bvid(seed, slot), "playlist route and order");
            }
            var comparison = new ComparisonReader();
            ComparisonFrame frame = null;
            int count = 1 + (ComparisonFrame.MaxBytes + ComparisonFrame.ChunkBytes - 1) / ComparisonFrame.ChunkBytes;
            for (int i = 0; i < count; i++)
            {
                using (var packet = Wire.Read(stream))
                    frame = comparison.Read((Message)packet.ReadByte(), packet);
            }
            Check(frame != null && frame.RoomPosition == seed && frame.LocalPosition == seed + 0.25 &&
                frame.Jpeg.SequenceEqual(Jpeg(seed)), "comparison route, chunks and contents");
            using (var image = Image.FromStream(new MemoryStream(frame.Jpeg)))
                Check(image.Width == 64 && image.Height == 64, "decoded comparison JPEG");
        }

        private static byte[] Jpeg(int seed)
        {
            using (var image = new Bitmap(64, 64))
            using (var data = new MemoryStream())
            {
                image.SetPixel(seed, seed, Color.White);
                image.Save(data, ImageFormat.Jpeg);
                var baseJpeg = data.ToArray();
                var jpeg = new byte[ComparisonFrame.MaxBytes];
                new Random(seed).NextBytes(jpeg);
                int extra = jpeg.Length - baseJpeg.Length;
                // Add a JPEG comment immediately after the SOI marker to reach the exact limit.
                Buffer.BlockCopy(baseJpeg, 0, jpeg, 0, 2);
                jpeg[2] = 0xff;
                jpeg[3] = 0xfe;
                jpeg[4] = (byte)((extra - 2) >> 8);
                jpeg[5] = (byte)(extra - 2);
                Buffer.BlockCopy(baseJpeg, 2, jpeg, extra + 2, baseJpeg.Length - 2);
                return jpeg;
            }
        }

        private static void Coordinate(string message)
        {
            Console.WriteLine(message);
            Check(Console.ReadLine() == "OK", "runner acknowledged step");
        }

        private static void OneByte(Stream from, Stream to, byte value)
        {
            from.WriteByte(value);
            Check(to.ReadByte() == value, "pair remains usable");
        }

        private static void CheckDisconnected(Stream peer)
        {
            // An ordinary read timeout must fail the probe rather than count as a disconnection.
            try
            {
                Check(peer.ReadByte() == -1, "connection reached EOF");
            }
            catch (IOException error)
            {
                var socket = error.InnerException as System.Net.Sockets.SocketException;
                if (socket == null || socket.SocketErrorCode == System.Net.Sockets.SocketError.TimedOut)
                    throw;
            }
        }

        private static void WaitForStatus(BlockingCollection<string> statuses, string substring)
        {
            string status;
            while (statuses.TryTake(out status, 15000))
                if (status.Contains(substring))
                    return;
            throw new InvalidOperationException("Expected host control status did not arrive.");
        }

        private static void ExpectFailure(string invitation, RelayFailure expected)
        {
            try
            {
                using (RelayTransport.Connect(invitation, CancellationToken.None)) { }
            }
            catch (RelayTransportException error)
            {
                Check(error.Failure == expected, "wrong relay failure: " + error.Failure + " instead of " + expected);
                return;
            }
            throw new InvalidOperationException("Unexpected success: " + expected);
        }

        private static void Check(bool condition, string operation)
        {
            if (!condition)
                throw new InvalidOperationException(operation);
        }
    }
}

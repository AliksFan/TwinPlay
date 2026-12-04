using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace TwinPlay
{
    internal static class DirectRouteProbe
    {
        public static int Main()
        {
            try
            {
                Check(GuestSession.NormalizeRoomCode(" 00 12\t3456\r\n") == "00123456", "room code preserves leading zeroes");
                RejectCode("1234567");
                RejectCode("123456789");
                RejectCode("１２３４５６７８");
                using (var room = new RunningRoom())
                using (var wrong = new RunningRoom())
                using (var silent = new SilentListener())
                {
                    var fixtures = RoomInterface.Active().ToArray();
                    Check(fixtures.Count(adapter => adapter.Path == RoomPath.Loopback) == 1,
                        "only the IPv4 loopback adapter is eligible for same-machine probes");
                    Check(fixtures.Where(adapter => adapter.Path != RoomPath.Loopback)
                        .All(adapter => !adapter.Reaches(adapter.Address) && !adapter.Reaches(IPAddress.Parse("203.0.113.1"))),
                        "interface route checks reject local aliases and public-address candidates");

                    var publicAddress = Descriptor(room.Description, room.Port);
                    publicAddress[67] = 203;
                    publicAddress[68] = 0;
                    publicAddress[69] = 113;
                    publicAddress[70] = 1;
                    publicAddress[66] = (byte)RoomPath.Lan;
                    Check(!DirectRoomGuest.TryUpgrade(publicAddress, CancellationToken.None, AcceptLoopback),
                        "public endpoint rejected before dialing");

                    var badCapability = Descriptor(room.Description, room.Port);
                    badCapability[33] ^= 1;
                    Check(!DirectRoomGuest.TryUpgrade(badCapability, CancellationToken.None, AcceptLoopback) && room.Authenticated == 0,
                        "correct certificate alone cannot open a room stream");

                    var elapsed = Stopwatch.StartNew();
                    var alternatives = Descriptor(room.Description, wrong.Port, silent.Port, room.Port, room.Port);
                    Check(DirectRoomGuest.TryUpgrade(alternatives, CancellationToken.None, AcceptLoopback),
                        "wrong and slow candidates fall through to the authenticated room");
                    Check(elapsed.ElapsedMilliseconds < 3000 && silent.Accepted == 1, "unresponsive TLS candidate has a finite deadline");
                    Check(SpinWait.SpinUntil(() => room.Authenticated == 1 && wrong.Rejected == 1, 2000) && wrong.Authenticated == 0,
                        "one successful probe and no admission to the competing room");

                    using (var stop = new CancellationTokenSource())
                    using (var cancelled = new ManualResetEventSlim())
                    {
                        var cancellable = Descriptor(room.Description, silent.Port, room.Port);
                        Exception backgroundError = null;
                        Network.StartWorker(() =>
                        {
                            try { DirectRoomGuest.TryUpgrade(cancellable, stop.Token, AcceptLoopback); }
                            catch (OperationCanceledException) { cancelled.Set(); }
                            catch (Exception error) { backgroundError = error; }
                        });
                        Check(SpinWait.SpinUntil(() => silent.Accepted == 2, 700), "second probe entered handshake");
                        stop.Cancel();
                        Check(cancelled.Wait(1200) && backgroundError == null && room.Authenticated == 1,
                            "cancellation stops a pending handshake and skips the next candidate");
                    }
                }
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }

        private static bool AcceptLoopback(Stream stream, RoomPath path, int remainingMilliseconds)
        {
            if (path != RoomPath.Loopback || remainingMilliseconds <= 0)
                return false;
            stream.Dispose();
            return true;
        }

        private static void RejectCode(string text)
        {
            try { GuestSession.NormalizeRoomCode(text); }
            catch (ArgumentException) { return; }
            throw new InvalidOperationException("Invalid room code was accepted.");
        }

        private static byte[] Descriptor(byte[] original, params int[] ports)
        {
            const int versionAndCredentials = 1 + 2 * DirectRoomDescriptor.SecretLength;
            using (var buffer = new MemoryStream())
            using (var writer = new BinaryWriter(buffer))
            {
                writer.Write(original, 0, versionAndCredentials);
                writer.Write((byte)ports.Length);
                foreach (var port in ports)
                {
                    writer.Write((byte)RoomPath.Loopback);
                    writer.Write(IPAddress.Loopback.GetAddressBytes());
                    writer.Write((ushort)port);
                }
                return buffer.ToArray();
            }
        }

        private static void Check(bool passed, string message)
        {
            if (!passed)
                throw new InvalidOperationException(message);
            Console.WriteLine("PASS  " + message);
        }

        private sealed class RunningRoom : IDisposable
        {
            private readonly DirectRoomHost host;
            private int authenticated;
            private int rejected;
            public readonly byte[] Description;
            public readonly int Port;
            public int Authenticated { get { return Volatile.Read(ref authenticated); } }
            public int Rejected { get { return Volatile.Read(ref rejected); } }

            public RunningRoom()
            {
                host = DirectRoomHost.TryOpen();
                if (host == null)
                    throw new InvalidOperationException("Could not open direct test room.");
                Description = host.Describe();
                Port = DirectRoomDescriptor.Decode(Description).Candidates.Single(candidate => candidate.Path == RoomPath.Loopback).Endpoint.Port;
                host.Start((client, path) =>
                {
                    Network.StartWorker(() =>
                    {
                        using (client)
                        {
                            try { using (host.Authenticate(client)) Interlocked.Increment(ref authenticated); }
                            catch (Exception error)
                            {
                                if (!DirectRoomHost.IsDirectError(error))
                                    throw;
                                Interlocked.Increment(ref rejected);
                            }
                        }
                    });
                });
            }

            public void Dispose() { host.Dispose(); }
        }

        private sealed class SilentListener : IDisposable
        {
            private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            private int accepted;
            public readonly int Port;
            public int Accepted { get { return Volatile.Read(ref accepted); } }

            public SilentListener()
            {
                listener.Start();
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                Network.StartWorker(() =>
                {
                    try
                    {
                        while (true)
                        {
                            using (var client = listener.AcceptTcpClient())
                            {
                                Interlocked.Increment(ref accepted);
                                Network.Configure(client);
                                var stream = client.GetStream();
                                try { while (stream.ReadByte() != -1) { } }
                                catch (IOException) { }
                            }
                        }
                    }
                    catch (Exception error)
                    {
                        if (!Network.IsConnectionError(error))
                            throw;
                    }
                });
            }

            public void Dispose() { listener.Stop(); }
        }
    }
}

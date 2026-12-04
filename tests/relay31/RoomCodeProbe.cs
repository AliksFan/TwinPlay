using System;
using System.IO;
using System.Threading;

namespace TwinPlay
{
    internal static class RoomCodeProbe
    {
        private const int DescriptorSize = 4096;
        private static int accepted;

        private static int Main(string[] args)
        {
            try
            {
                if (args[0] == "host")
                    Host();
                else
                    Guest(args);
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }

        private static void Host()
        {
            int registrations = 0;
            using (var host = RelayHostTransport.OpenWithRoomCode(Accept, null, () =>
            {
                var descriptor = new byte[DescriptorSize];
                descriptor[0] = (byte)Interlocked.Increment(ref registrations);
                descriptor[descriptor.Length - 1] = 129;
                return descriptor;
            }))
            {
                Console.WriteLine(host.RoomCode + " " + host.Invitation);
                string command;
                while ((command = Console.ReadLine()) != null && command != "exit")
                {
                    if (command == "close")
                        host.Dispose();
                    Console.WriteLine(command == "attempts" ? Volatile.Read(ref registrations) : Volatile.Read(ref accepted));
                }
            }
        }

        private static void Accept(Stream stream)
        {
            Interlocked.Increment(ref accepted);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                using (stream)
                {
                    int value = stream.ReadByte();
                    if (value >= 0)
                        stream.WriteByte((byte)(value + 1));
                }
            });
        }

        private static void Guest(string[] args)
        {
            string operation = args[1];
            if (operation == "malformed")
            {
                foreach (string code in new[] { null, "", "1234567", "123456789", "１２３４５６７８", "123-45678" })
                    ExpectFailure(code, RelayFailure.InvalidRoomCode);
                return;
            }
            if (operation == "unavailable")
            {
                ExpectFailure(args[2], RelayFailure.Unavailable);
                return;
            }
            if (operation == "offline")
            {
                ExpectFailure(args[2], RelayFailure.Network);
                return;
            }
            if (operation == "unsupported")
            {
                ExpectFailure(args[2], RelayFailure.Protocol);
                return;
            }

            string spaced = " \t" + args[2].Substring(0, 4) + "\u00A0" + args[2].Substring(4) + "\r\n";
            var info = RelayTransport.ResolveRoomCode(spaced);
            bool resumed = operation.StartsWith("resume", StringComparison.Ordinal);
            if (info.Invitation != args[3] || info.DirectDescriptor.Length != DescriptorSize ||
                info.DirectDescriptor[DescriptorSize - 1] != 129 ||
                (resumed ? info.DirectDescriptor[0] <= 1 : info.DirectDescriptor[0] != 1))
                throw new InvalidDataException("Room lookup returned the wrong invitation or descriptor.");
            if (operation == "join" || operation == "resume-join")
            {
                using (var stream = RelayTransport.Connect(info.Invitation, CancellationToken.None))
                {
                    stream.WriteByte(97);
                    if (stream.ReadByte() != 98)
                        throw new InvalidDataException("Room relay did not return the expected byte.");
                }
            }
        }

        private static void ExpectFailure(string code, RelayFailure expected)
        {
            try
            {
                RelayTransport.ResolveRoomCode(code);
            }
            catch (RelayTransportException error)
            {
                if (error.Failure == expected)
                    return;
                throw;
            }
            throw new InvalidDataException("Room lookup should have failed.");
        }
    }
}

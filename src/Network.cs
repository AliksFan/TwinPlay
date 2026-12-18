using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace TwinPlay
{
    internal static class Network
    {
        public static readonly int Port = RoomPort();
        public const int HeartbeatInterval = 5000;
        public const double LatencyWaitSeconds = 12;
        public const int HandshakeTimeout = 8000;
        public const int ReadTimeout = 20000;
        public const int WriteTimeout = 2500;
        public const int RelayRetrySeconds = 60;
        public const int RelayMemberGraceSeconds = 90;

        private static int RoomPort()
        {
            int port;
            return int.TryParse(Environment.GetEnvironmentVariable("TWINPLAY_ROOM_PORT"), out port) &&
                port >= 1024 && port <= 65535 ? port : 49383;
        }

        public static IPAddress LocalRadminAddress()
        {
            try
            {
                return NetworkInterface.GetAllNetworkInterfaces()
                    .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                        (adapter.Name.Equals("Radmin VPN", StringComparison.OrdinalIgnoreCase) ||
                         adapter.Description.IndexOf("Radmin VPN", StringComparison.OrdinalIgnoreCase) >= 0))
                    .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                    .Select(unicast => unicast.Address)
                    .FirstOrDefault(IsRadminAddress);
            }
            catch (NetworkInformationException)
            {
                return null;
            }
        }

        public static bool IsRadminAddress(IPAddress address)
        {
            return address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes()[0] == 26;
        }

        public static IPAddress ParseHostAddress(string input)
        {
            var address = input.Trim();
            var portSuffix = ":" + Port;
            if (address.EndsWith(portSuffix, StringComparison.Ordinal))
                address = address.Substring(0, address.Length - portSuffix.Length);

            IPAddress host;
            if (!IPAddress.TryParse(address, out host) || !IsRadminAddress(host) || host.ToString() != address)
                throw new ArgumentException("请输入房主的 Radmin IPv4，例如 26.12.34.56。");
            return host;
        }

        public static void Configure(TcpClient client)
        {
            client.NoDelay = true;
            client.SendTimeout = WriteTimeout;
            client.ReceiveTimeout = HandshakeTimeout;
        }

        public static void SetStreamTimeouts(Stream stream, int readTimeout)
        {
            if (stream.CanTimeout)
            {
                stream.ReadTimeout = readTimeout;
                stream.WriteTimeout = WriteTimeout;
            }
        }

        public static void StartWorker(ThreadStart action)
        {
            new Thread(action) { IsBackground = true }.Start();
        }

        public static bool IsConnectionError(Exception error)
        {
            return error is IOException || error is InvalidDataException || error is SocketException || error is InvalidOperationException ||
                   error is ArgumentException || error is FormatException;
        }
    }

    internal sealed class MemberLatency
    {
        public const int Measuring = -1;
        public const int Waiting = -2;
        public readonly Guid Id;
        public readonly int Milliseconds;

        public MemberLatency(Guid id, int milliseconds)
        {
            Id = id;
            Milliseconds = milliseconds;
        }
    }

    internal static class RoomLog
    {
        private static readonly object Gate = new object();
        private static readonly string Pathname = Path.Combine(LogDirectory(),
            DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + Process.GetCurrentProcess().Id + ".log");

        private static string LogDirectory()
        {
            var folder = Environment.GetEnvironmentVariable("TWINPLAY_LOG_DIR");
            return string.IsNullOrWhiteSpace(folder)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinPlay", "logs")
                : folder;
        }

        public static void Write(string message)
        {
            WriteAt(DateTimeOffset.Now, message);
        }

        public static void WriteAt(DateTimeOffset observed, string message)
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Pathname));
                    File.AppendAllText(Pathname, observed.ToString("o") + " " + message + Environment.NewLine,
                        Encoding.UTF8);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}

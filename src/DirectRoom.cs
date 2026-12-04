using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

namespace TwinPlay
{
    internal sealed class RoomInterface
    {
        // The isolated acceptance runner simulates Radmin on a real loopback TCP stream.
        // It requires an explicit localhost directory and a test certificate pin.
        private static readonly bool SimulateRadmin =
            Environment.GetEnvironmentVariable("TWINPLAY_TEST_RADMIN_LOOPBACK") == "1" &&
            Environment.GetEnvironmentVariable("TWINPLAY_RELAY_HOST") == "127.0.0.1" &&
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TWINPLAY_RELAY_CERT_SHA256"));
        public readonly RoomPath Path;
        public readonly IPAddress Address;
        private readonly byte[] mask;
        private readonly uint index;

        private RoomInterface(RoomPath path, IPAddress address, IPAddress subnetMask, uint index)
        {
            Path = path;
            Address = address;
            mask = subnetMask == null ? null : subnetMask.GetAddressBytes();
            this.index = index;
        }

        public static IEnumerable<RoomInterface> Active()
        {
            if (SimulateRadmin)
                return new[] { new RoomInterface(RoomPath.Radmin, IPAddress.Loopback, null, 0) };
            var available = new List<RoomInterface> { new RoomInterface(RoomPath.Loopback, IPAddress.Loopback, null, 0) };
            try
            {
                foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (adapter.OperationalStatus != OperationalStatus.Up || !adapter.Supports(NetworkInterfaceComponent.IPv4))
                        continue;
                    var properties = adapter.GetIPProperties();
                    var ipv4 = properties.GetIPv4Properties();
                    if (ipv4 == null)
                        continue;
                    var index = (uint)ipv4.Index;
                    bool radmin = adapter.Name.Equals("Radmin VPN", StringComparison.OrdinalIgnoreCase) ||
                        adapter.Description.IndexOf("Radmin VPN", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!radmin && !IsPhysicalLan(adapter.NetworkInterfaceType, index))
                        continue;
                    var path = radmin ? RoomPath.Radmin : RoomPath.Lan;
                    foreach (var entry in properties.UnicastAddresses)
                    {
                        if (!IsCandidate(path, entry.Address))
                            continue;
                        var mask = radmin ? null : entry.IPv4Mask;
                        if (!radmin && (mask == null || mask.Equals(IPAddress.Any) || mask.Equals(IPAddress.Broadcast)))
                            continue;
                        available.Add(new RoomInterface(path, entry.Address, mask, index));
                    }
                }
            }
            catch (NetworkInformationException) { }
            return available.OrderBy(adapter => adapter.Path);
        }

        public static bool IsCandidate(RoomPath path, IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork)
                return false;
            if (path == RoomPath.Loopback)
                return address.Equals(IPAddress.Loopback);
            if (path == RoomPath.Radmin)
                return Network.IsRadminAddress(address) || SimulateRadmin && address.Equals(IPAddress.Loopback);
            if (path != RoomPath.Lan)
                return false;
            var octets = address.GetAddressBytes();
            return octets[0] == 10 || octets[0] == 172 && octets[1] >= 16 && octets[1] <= 31 ||
                octets[0] == 192 && octets[1] == 168 || octets[0] == 169 && octets[1] == 254 ||
                octets[0] == 100 && octets[1] >= 64 && octets[1] <= 127;
        }

        public bool Reaches(IPAddress remote)
        {
            if (!IsCandidate(Path, remote))
                return false;
            if (Address.Equals(IPAddress.Loopback))
                return remote.Equals(IPAddress.Loopback);
            if (Address.Equals(remote))
                return false;
            var remoteBytes = remote.GetAddressBytes();
            if (Path == RoomPath.Lan)
            {
                var localBytes = Address.GetAddressBytes();
                for (int i = 0; i < localBytes.Length; i++)
                    if ((localBytes[i] & mask[i]) != (remoteBytes[i] & mask[i]))
                        return false;
            }
            IPv4Route route;
            const uint directlyConnected = 3;
            return GetBestRoute(BitConverter.ToUInt32(remoteBytes, 0), BitConverter.ToUInt32(Address.GetAddressBytes(), 0), out route) == 0 &&
                route.InterfaceIndex == index && (Path == RoomPath.Radmin || route.Type == directlyConnected);
        }

        public void Bind(TcpClient client)
        {
            if (!Address.Equals(IPAddress.Loopback))
            {
                const SocketOptionName ipUnicastInterface = (SocketOptionName)31;
                client.Client.SetSocketOption(SocketOptionLevel.IP, ipUnicastInterface, IPAddress.HostToNetworkOrder((int)index));
            }
            client.Client.Bind(new IPEndPoint(Address, 0));
        }

        private static bool IsPhysicalLan(NetworkInterfaceType type, uint index)
        {
            if (type != NetworkInterfaceType.Ethernet && type != NetworkInterfaceType.Wireless80211 &&
                type != NetworkInterfaceType.GigabitEthernet && type != NetworkInterfaceType.FastEthernetFx &&
                type != NetworkInterfaceType.FastEthernetT)
                return false;
            var row = new InterfaceRow { Index = index };
            return GetIfEntry2(ref row) == 0 && (row.Flags & 1) != 0;
        }

        // Windows SDK MIB_IF_ROW2, including the space GetIfEntry2 writes for the unused fields.
        [StructLayout(LayoutKind.Explicit, Size = 1352)]
        private struct InterfaceRow
        {
            [FieldOffset(8)] public uint Index;
            [FieldOffset(1152)] public byte Flags;
        }

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern uint GetIfEntry2(ref InterfaceRow row);

        // IPv4 MIB_IPFORWARDROW returned by GetBestRoute.
        [StructLayout(LayoutKind.Explicit, Size = 56)]
        private struct IPv4Route
        {
            [FieldOffset(16)] public uint InterfaceIndex;
            [FieldOffset(20)] public uint Type;
        }

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern uint GetBestRoute(uint destination, uint source, out IPv4Route route);
    }

    internal sealed class DirectRoomDescriptor
    {
        public const int MaxCandidates = 12;
        public const int SecretLength = 32;
        // Version 1 clients dial directly before admission. Version 2 is for upgrades only.
        private const byte Version = 2;
        private readonly byte[] pin;
        private readonly byte[] capability;
        public readonly Candidate[] Candidates;

        public DirectRoomDescriptor(byte[] pin, byte[] capability, Candidate[] candidates)
        {
            this.pin = pin;
            this.capability = capability;
            Candidates = candidates;
        }

        public byte[] Encode()
        {
            using (var bytes = new MemoryStream())
            using (var output = new BinaryWriter(bytes))
            {
                output.Write(Version);
                output.Write(pin);
                output.Write(capability);
                output.Write((byte)Candidates.Length);
                foreach (var candidate in Candidates)
                {
                    output.Write((byte)candidate.Path);
                    output.Write(candidate.Endpoint.Address.GetAddressBytes());
                    output.Write((ushort)candidate.Endpoint.Port);
                }
                return bytes.ToArray();
            }
        }

        public static DirectRoomDescriptor Decode(byte[] bytes)
        {
            const int headerSize = 2 + 2 * SecretLength;
            const int candidateSize = 7;
            if (bytes == null || bytes.Length <= headerSize || bytes.Length > headerSize + MaxCandidates * candidateSize)
                return null;
            using (var input = new BinaryReader(new MemoryStream(bytes, false)))
            {
                if (input.ReadByte() != Version)
                    return null;
                var pin = input.ReadBytes(SecretLength);
                var capability = input.ReadBytes(SecretLength);
                int count = input.ReadByte();
                if (count < 1 || bytes.Length != headerSize + count * candidateSize)
                    return null;
                var candidates = new Candidate[count];
                for (int i = 0; i < count; i++)
                {
                    var path = (RoomPath)input.ReadByte();
                    var address = new IPAddress(input.ReadBytes(4));
                    int port = input.ReadUInt16();
                    if (!RoomInterface.IsCandidate(path, address) || port < 1024)
                        return null;
                    candidates[i] = new Candidate(path, new IPEndPoint(address, port));
                }
                return new DirectRoomDescriptor(pin, capability, candidates);
            }
        }

        public bool MatchesCertificate(X509Certificate certificate)
        {
            return certificate != null && Equal(pin, Fingerprint(certificate));
        }

        public string TlsName { get { return BitConverter.ToString(pin).Replace("-", "") + ".twinplay.invalid"; } }

        public static byte[] Fingerprint(X509Certificate certificate)
        {
            using (var sha = SHA256.Create())
                return sha.ComputeHash(certificate.GetRawCertData());
        }

        public void VerifyGuest(Stream stream)
        {
            byte[] presented;
            using (var input = new BinaryReader(stream, System.Text.Encoding.UTF8, true))
                presented = input.ReadBytes(SecretLength);
            if (!Equal(capability, presented))
                throw new AuthenticationException("Room capability rejected.");
            stream.WriteByte(Version);
        }

        public void VerifyHost(Stream stream)
        {
            stream.Write(capability, 0, capability.Length);
            if (stream.ReadByte() != Version)
                throw new AuthenticationException("Room probe was rejected.");
        }

        private static bool Equal(byte[] expected, byte[] received)
        {
            if (expected.Length != received.Length)
                return false;
            int difference = 0;
            for (int i = 0; i < expected.Length; i++)
                difference |= expected[i] ^ received[i];
            return difference == 0;
        }

        public sealed class Candidate
        {
            public readonly RoomPath Path;
            public readonly IPEndPoint Endpoint;

            public Candidate(RoomPath path, IPEndPoint endpoint)
            {
                Path = path;
                Endpoint = endpoint;
            }
        }
    }

    internal sealed class DirectRoomHost : IDisposable
    {
        private readonly X509Certificate2 certificate;
        private readonly Listener[] listeners;
        private readonly DirectRoomDescriptor descriptor;

        private DirectRoomHost(X509Certificate2 certificate, Listener[] listeners, byte[] capability)
        {
            this.certificate = certificate;
            this.listeners = listeners;
            descriptor = new DirectRoomDescriptor(DirectRoomDescriptor.Fingerprint(certificate), capability,
                listeners.Select(listener => new DirectRoomDescriptor.Candidate(listener.Adapter.Path,
                    (IPEndPoint)listener.Socket.LocalEndpoint)).ToArray());
        }

        public static DirectRoomHost TryOpen()
        {
            X509Certificate2 certificate = null;
            var listeners = new List<Listener>();
            try
            {
                var capability = new byte[DirectRoomDescriptor.SecretLength];
                using (var random = RandomNumberGenerator.Create())
                    random.GetBytes(capability);
                using (var rsa = new RSACng(2048))
                {
                    var request = new CertificateRequest("CN=TwinPlay Room", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                    using (var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(1)))
                    {
                        var pfx = generated.Export(X509ContentType.Pfx);
                        try { certificate = new X509Certificate2(pfx, "", X509KeyStorageFlags.UserKeySet); }
                        finally { Array.Clear(pfx, 0, pfx.Length); }
                    }
                }

                var adapters = RoomInterface.Active().ToArray();
                foreach (var adapter in adapters.Where(a => a.Path != RoomPath.Lan).Take(4)
                    .Concat(adapters.Where(a => a.Path == RoomPath.Lan).Take(8)))
                {
                    var port = adapter.Address.Equals(IPAddress.Loopback) ? 0 : Network.Port;
                    var socket = new TcpListener(adapter.Address, port);
                    try
                    {
                        socket.ExclusiveAddressUse = true;
                        socket.Start(2 * Room.Capacity);
                        listeners.Add(new Listener(adapter, socket));
                    }
                    catch (SocketException error)
                    {
                        socket.Stop();
                        RoomLog.Write("HOST_DIRECT_LISTEN_FAILED path=" + adapter.Path + " " + error.SocketErrorCode);
                    }
                }
                if (listeners.Count != 0)
                    return new DirectRoomHost(certificate, listeners.ToArray(), capability);
            }
            catch (Exception error)
            {
                if (!IsDirectError(error) && !(error is PlatformNotSupportedException))
                    throw;
                RoomLog.Write("HOST_DIRECT_UNAVAILABLE " + error.GetType().Name);
            }
            foreach (var listener in listeners)
                listener.Socket.Stop();
            if (certificate != null)
                certificate.Dispose();
            return null;
        }

        public byte[] Describe() { return descriptor.Encode(); }

        public void Start(Action<TcpClient, RoomPath> accept)
        {
            foreach (var listener in listeners)
            {
                RoomLog.Write("HOST_DIRECT_LISTEN path=" + listener.Adapter.Path);
                Network.StartWorker(() => listener.Accept(accept));
            }
        }

        public Stream Authenticate(TcpClient client)
        {
            using (var timeout = new CancellationTokenSource(4000))
            using (timeout.Token.Register(client.Close))
            {
                var tls = new SslStream(client.GetStream());
                try
                {
                    tls.AuthenticateAsServer(certificate, false, SslProtocols.Tls12, false);
                    descriptor.VerifyGuest(tls);
                    return tls;
                }
                catch
                {
                    tls.Dispose();
                    throw;
                }
            }
        }

        public void Dispose()
        {
            foreach (var listener in listeners)
                listener.Socket.Stop();
            certificate.Dispose();
        }

        public static bool IsDirectError(Exception error)
        {
            return Network.IsConnectionError(error) || error is AuthenticationException || error is CryptographicException;
        }

        private sealed class Listener
        {
            public readonly RoomInterface Adapter;
            public readonly TcpListener Socket;

            public Listener(RoomInterface adapter, TcpListener socket)
            {
                Adapter = adapter;
                Socket = socket;
            }

            public void Accept(Action<TcpClient, RoomPath> accept)
            {
                while (true)
                {
                    TcpClient client;
                    try { client = Socket.AcceptTcpClient(); }
                    catch (SocketException) { return; }
                    catch (InvalidOperationException) { return; }

                    var remote = client.Client.RemoteEndPoint as IPEndPoint;
                    if (remote != null && Adapter.Reaches(remote.Address))
                        accept(client, Adapter.Path);
                    else
                        client.Close();
                }
            }
        }
    }

    internal static class DirectRoomGuest
    {
        private const int BudgetMilliseconds = 5500;

        public static bool TryUpgrade(byte[] bytes, CancellationToken stop, Func<Stream, RoomPath, int, bool> upgrade)
        {
            var descriptor = DirectRoomDescriptor.Decode(bytes);
            if (descriptor == null)
                return false;
            var adapters = RoomInterface.Active().ToArray();
            var elapsed = Stopwatch.StartNew();
            foreach (var hop in new[] { RoomPath.Loopback, RoomPath.Lan, RoomPath.Radmin })
            {
                long laneDeadline = Math.Min(BudgetMilliseconds, elapsed.ElapsedMilliseconds + (hop == RoomPath.Lan ? 2200 : 2300));
                var routes = from candidate in descriptor.Candidates
                             where candidate.Path == hop
                             from adapter in adapters
                             where adapter.Path == hop && adapter.Reaches(candidate.Endpoint.Address)
                             select new { candidate.Endpoint, Adapter = adapter };
                foreach (var route in routes)
                {
                    stop.ThrowIfCancellationRequested();
                    long remaining = laneDeadline - elapsed.ElapsedMilliseconds;
                    if (remaining <= 0)
                        break;
                    var timeout = (int)Math.Min(remaining, hop == RoomPath.Radmin ? 1450 : 850);
                    var stream = TryOpen(descriptor, route.Adapter, route.Endpoint, stop, timeout);
                    if (stream == null)
                        continue;
                    bool taken = false;
                    try
                    {
                        remaining = laneDeadline - elapsed.ElapsedMilliseconds;
                        taken = remaining > 0 && upgrade(stream, hop, (int)Math.Min(remaining, 2500));
                        if (taken)
                            return true;
                    }
                    finally
                    {
                        if (!taken)
                            stream.Dispose();
                    }
                }
            }
            return false;
        }

        private static Stream TryOpen(DirectRoomDescriptor descriptor, RoomInterface adapter, IPEndPoint endpoint,
            CancellationToken stop, int timeout)
        {
            var client = new TcpClient(AddressFamily.InterNetwork);
            SslStream tls = null;
            bool connected = false;
            try
            {
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop))
                using (limit.Token.Register(client.Close))
                {
                    limit.CancelAfter(timeout);
                    adapter.Bind(client);
                    Network.Configure(client);
                    client.Connect(endpoint.Address, endpoint.Port);
                    tls = new SslStream(client.GetStream(), false, (sender, certificate, chain, policy) =>
                        descriptor.MatchesCertificate(certificate));
                    tls.AuthenticateAsClient(descriptor.TlsName, null, SslProtocols.Tls12, false);
                    descriptor.VerifyHost(tls);
                    limit.Token.ThrowIfCancellationRequested();
                }
                connected = true;
                return tls;
            }
            catch (Exception error)
            {
                stop.ThrowIfCancellationRequested();
                if (!DirectRoomHost.IsDirectError(error) && !(error is OperationCanceledException))
                    throw;
                RoomLog.Write("GUEST_DIRECT_REJECTED path=" + adapter.Path + " " + error.GetType().Name);
                return null;
            }
            finally
            {
                if (!connected)
                {
                    if (tls != null)
                        tls.Dispose();
                    client.Close();
                }
            }
        }
    }
}

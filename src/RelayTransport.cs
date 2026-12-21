using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TwinPlay
{
    internal enum RelayFailure
    {
        InvalidInvitation, Configuration, Network, Identity, Unavailable, Busy, Protocol, Ended, InvalidRoomCode,
        RouteConflict
    }

    internal sealed class RelayTransportException : IOException
    {
        public readonly RelayFailure Failure;
        public readonly int Reply;

        public bool Retryable
        {
            get { return Failure == RelayFailure.Network || Failure == RelayFailure.Unavailable || Failure == RelayFailure.Busy; }
        }

        public RelayTransportException(RelayFailure failure, string message, int reply = -2) : base(message)
        {
            Failure = failure;
            Reply = reply;
        }
    }

    internal sealed class RelayRoomInfo
    {
        public string Invitation { get; private set; }
        public byte[] DirectDescriptor { get; private set; }
        public bool SupportsWan { get; private set; }

        internal RelayRoomInfo(string invitation, byte[] directDescriptor, bool supportsWan = false)
        {
            Invitation = invitation;
            DirectDescriptor = directDescriptor;
            SupportsWan = supportsWan;
        }
    }

    internal static class RelayTransport
    {
        private const string Prefix = "TPR1.";

        public static bool IsInvitation(string value)
        {
            return value != null && value.Trim().StartsWith(Prefix, StringComparison.Ordinal);
        }

        public static Stream Connect(string invitation, CancellationToken stop)
        {
            var credentials = Parse(invitation);
            var endpoint = RelayEndpoint.Load();
            var connection = new RelayConnection(endpoint);
            try
            {
                using (stop.Register(connection.Dispose))
                {
                    stop.ThrowIfCancellationRequested();
                    connection.Connect(RelayProtocol.Join, credentials);
                    stop.ThrowIfCancellationRequested();
                }
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        internal static void SendRouteReport(string invitation, Guid member, byte outcome, double hostTick,
            CancellationToken stop, bool legacy = false)
        {
            stop.ThrowIfCancellationRequested();
            using (var connection = new RelayConnection(RelayEndpoint.Load()))
            using (stop.Register(connection.Dispose))
            {
                connection.Connect(legacy ? RelayProtocol.ReportDirectRoute : RelayProtocol.ReportMemberRoute,
                    Parse(invitation), member.ToByteArray(), BitConverter.GetBytes(hostTick), new[] { outcome });
                stop.ThrowIfCancellationRequested();
            }
        }

        public static RelayRoomInfo ResolveRoomCode(string code, bool useWan = false, CancellationToken stop = default(CancellationToken))
        {
            var digits = new StringBuilder(RelayProtocol.CodeSize);
            foreach (char character in code ?? "")
            {
                if (char.IsWhiteSpace(character))
                    continue;
                if (character < '0' || character > '9' || digits.Length == RelayProtocol.CodeSize)
                    throw InvalidRoomCode();
                digits.Append(character);
            }
            if (digits.Length != RelayProtocol.CodeSize)
                throw InvalidRoomCode();

            var endpoint = RelayEndpoint.Load();
            var encoded = Encoding.ASCII.GetBytes(digits.ToString());
            if (useWan)
            {
                try { return Resolve(endpoint, encoded, true, stop); }
                catch (RelayTransportException error)
                {
                    if (error.Failure != RelayFailure.Protocol)
                        throw;
                }
            }
            return Resolve(endpoint, encoded, false, stop);
        }

        private static RelayRoomInfo Resolve(RelayEndpoint endpoint, byte[] digits, bool useWan, CancellationToken stop)
        {
            using (var connection = new RelayConnection(endpoint))
            using (stop.Register(connection.Dispose))
            {
                stop.ThrowIfCancellationRequested();
                try
                {
                    connection.Connect(useWan ? RelayProtocol.ResolveWan : RelayProtocol.ResolveCode, digits);
                }
                catch (RelayTransportException error)
                {
                    if (error.Failure != RelayFailure.Unavailable)
                        throw;
                    throw new RelayTransportException(RelayFailure.Unavailable, "房间暂时不可用，请核对房间号或稍后重试。");
                }
                var roomId = connection.ReadDirectoryBytes(RelayProtocol.TokenSize);
                var guestToken = connection.ReadDirectoryBytes(RelayProtocol.TokenSize);
                var length = connection.ReadDirectoryBytes(2);
                int size = (length[0] << 8) | length[1];
                if (size > RelayProtocol.MaxDescriptorSize)
                    throw new RelayTransportException(RelayFailure.Protocol, "云目录返回的线路信息过长。");
                var descriptor = connection.ReadDirectoryBytes(size);
                int capability = useWan ? connection.ReadDirectoryBytes(1)[0] : 0;
                if (capability > 1)
                    throw new RelayTransportException(RelayFailure.Protocol, "云目录返回的线路能力无效。");
                return new RelayRoomInfo(InvitationFor(roomId, guestToken), descriptor, capability == 1);
            }
        }

        internal static string ExchangeWanOffer(string invitation, string offer, CancellationToken stop)
        {
            var credentials = Parse(invitation);
            var payload = RelayProtocol.EncodeWanDescription(offer);
            using (var connection = new RelayConnection(RelayEndpoint.Load()))
            using (stop.Register(connection.Dispose))
            {
                stop.ThrowIfCancellationRequested();
                connection.Connect(RelayProtocol.WanOffer, credentials, RelayProtocol.SizePrefix(payload), payload);
                return RelayProtocol.ReadWanDescription(connection);
            }
        }

        private static RelayTransportException InvalidRoomCode()
        {
            return new RelayTransportException(RelayFailure.InvalidRoomCode, "请输入 8 位数字房间号。");
        }

        internal static string InvitationFor(byte[] roomId, byte[] guestToken)
        {
            var credentials = new byte[2 * RelayProtocol.TokenSize];
            Buffer.BlockCopy(roomId, 0, credentials, 0, roomId.Length);
            Buffer.BlockCopy(guestToken, 0, credentials, roomId.Length, guestToken.Length);
            return Prefix + Encode(credentials);
        }

        private static string Encode(byte[] credentials)
        {
            return Convert.ToBase64String(credentials).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private static byte[] Parse(string invitation)
        {
            if (IsInvitation(invitation))
            {
                var encoded = invitation.Trim().Substring(Prefix.Length);
                if (encoded.Length == 86)
                {
                    try
                    {
                        var credentials = Convert.FromBase64String(encoded.Replace('-', '+').Replace('_', '/') + "==");
                        if (credentials.Length == 2 * RelayProtocol.TokenSize && Encode(credentials) == encoded)
                            return credentials;
                    }
                    catch (FormatException) { }
                }
            }
            throw new RelayTransportException(RelayFailure.InvalidInvitation, "云中转邀请格式不正确，请重新复制完整邀请。");
        }
    }

    internal interface IWanOfferHandler : IDisposable
    {
        void Accept(string offer, Action<string, CancellationToken> answer, CancellationToken stop);
    }

    internal sealed class RelayHostTransport : IDisposable
    {
        private readonly object gate = new object();
        private readonly HashSet<RelayConnection> connections = new HashSet<RelayConnection>();
        private readonly RelayEndpoint endpoint;
        private readonly Action<Stream> accept;
        private readonly Action<string> status;
        private readonly Func<byte[]> describeDirect;
        private readonly CancellationTokenSource wanStop = new CancellationTokenSource();
        private readonly IWanOfferHandler wan;
        private readonly byte[] hostToken = RelayProtocol.RandomToken();
        private readonly byte[] guestToken = RelayProtocol.RandomToken();
        private RelayConnection control;
        private bool disposed;

        public string Invitation { get; private set; }
        public string RoomCode { get; private set; }

        private RelayHostTransport(RelayEndpoint endpoint, Action<Stream> accept, Action<string> status,
            Func<byte[]> describeDirect, IWanOfferHandler wan)
        {
            this.endpoint = endpoint;
            this.accept = accept;
            this.status = status;
            this.describeDirect = describeDirect;
            this.wan = wan;
            Invitation = RelayTransport.InvitationFor(RelayProtocol.Digest(hostToken), guestToken);
        }

        public static RelayHostTransport Open(Action<Stream> accept, Action<string> status)
        {
            return OpenCore(accept, status, null, null);
        }

        public static RelayHostTransport OpenWithRoomCode(Action<Stream> accept, Action<string> status,
            Func<byte[]> describeDirect, IWanOfferHandler wan = null)
        {
            if (describeDirect == null)
                throw new ArgumentNullException("describeDirect");
            return OpenCore(accept, status, describeDirect, wan);
        }

        private static RelayHostTransport OpenCore(Action<Stream> accept, Action<string> status, Func<byte[]> describeDirect,
            IWanOfferHandler wan)
        {
            if (accept == null)
                throw new ArgumentNullException("accept");
            var host = new RelayHostTransport(RelayEndpoint.Load(), accept, status, describeDirect, wan);
            try
            {
                var initial = host.Register();
                StartWorker(() => host.Run(initial));
                return host;
            }
            catch
            {
                host.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            RelayConnection[] owned;
            RelayConnection registered;
            string code;
            lock (gate)
            {
                if (disposed)
                    return;
                disposed = true;
                registered = control;
                code = RoomCode;
                control = null;
                owned = new RelayConnection[connections.Count];
                connections.CopyTo(owned);
                connections.Clear();
                Monitor.PulseAll(gate);
            }
            if (registered != null)
                registered.TryEndRoom();
            wanStop.Cancel();
            if (wan != null)
                wan.Dispose();
            foreach (var connection in owned)
                connection.Dispose();
            if (code != null)
                StartWorker(() => RevokeCode(code));
        }

        private void RevokeCode(string code)
        {
            var digits = Encoding.ASCII.GetBytes(code);
            // END on the control stream is the fast path. The separate request also
            // handles a control disconnect or re-registration racing with Dispose.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using (var connection = new RelayConnection(endpoint))
                        connection.Connect(RelayProtocol.RevokeCode, hostToken, guestToken, digits);
                    return;
                }
                catch (RelayTransportException error)
                {
                    if (!error.Retryable)
                        return;
                }
                if (attempt < 2)
                    Thread.Sleep(500 * (attempt + 1));
            }
        }

        private RelayConnection Register()
        {
            var connection = Track();
            try
            {
                string code = null;
                if (describeDirect == null)
                    connection.Connect(RelayProtocol.Register, hostToken, guestToken);
                else if (wan == null)
                    code = RegisterCode(connection, RelayProtocol.RegisterCode);
                else
                {
                    try { code = RegisterCode(connection, RelayProtocol.RegisterWan); }
                    catch (RelayTransportException error)
                    {
                        if (error.Failure != RelayFailure.Protocol)
                            throw;
                        connection.Dispose();
                        connection = Track();
                        code = RegisterCode(connection, RelayProtocol.RegisterCode);
                    }
                }
                connection.ReadTimeout = 12000;
                lock (gate)
                {
                    if (disposed)
                        throw new ObjectDisposedException("RelayHostTransport");
                    if (RoomCode == null)
                        RoomCode = code;
                    control = connection;
                    return connection;
                }
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        private string RegisterCode(RelayConnection connection, byte operation)
        {
            var descriptor = describeDirect() ?? new byte[0];
            if (descriptor.Length > RelayProtocol.MaxDescriptorSize)
                throw new RelayTransportException(RelayFailure.Protocol, "房间的线路信息超过云目录限制。");
            var length = new[] { (byte)(descriptor.Length >> 8), (byte)descriptor.Length };
            var expected = RoomCode == null ? new byte[RelayProtocol.CodeSize] : Encoding.ASCII.GetBytes(RoomCode);
            try
            {
                connection.Connect(operation, hostToken, guestToken, expected, length, descriptor);
            }
            catch (RelayTransportException error)
            {
                if (operation != RelayProtocol.RegisterCode || RoomCode == null || error.Failure != RelayFailure.Protocol)
                    throw;
                // A known room keeps its ID if the service temporarily rolls back to an older protocol.
                throw new RelayTransportException(RelayFailure.Unavailable, "云目录暂时无法恢复原房间号。");
            }
            var response = connection.ReadDirectoryBytes(RelayProtocol.CodeSize);
            foreach (byte digit in response)
                if (digit < '0' || digit > '9')
                    throw new RelayTransportException(RelayFailure.Protocol, "云目录返回的房间号格式不正确。");
            string code = Encoding.ASCII.GetString(response);
            if (RoomCode != null && code != RoomCode)
                throw new RelayTransportException(RelayFailure.Protocol, "云目录返回的房间号已变更。");
            return code;
        }

        private void Run(RelayConnection current)
        {
            while (true)
            {
                try
                {
                    ReceiveOffers(current);
                }
                catch (Exception error)
                {
                    if (!RelayProtocol.IsConnectionError(error))
                        throw;
                }
                finally
                {
                    current.Dispose();
                }

                if (IsDisposed())
                    return;
                Report("云中转连接中断，正在重新连接…");
                int delay = 500;
                while (WaitForRetry(delay))
                {
                    try
                    {
                        current = Register();
                        break;
                    }
                    catch (RelayTransportException error)
                    {
                        if (!error.Retryable)
                        {
                            Report(error.Message);
                            return;
                        }
                    }
                    catch (Exception error)
                    {
                        if (!RelayProtocol.IsConnectionError(error))
                            throw;
                    }
                    delay = Math.Min(5000, delay * 2);
                }
                if (IsDisposed())
                    return;
                Report("云中转已重新连接。");
            }
        }

        private void ReceiveOffers(RelayConnection current)
        {
            while (!IsDisposed())
            {
                int command = current.ReadByte();
                var token = new byte[RelayProtocol.OfferSize];
                RelayProtocol.ReadExactly(current, token);
                if (command == RelayProtocol.Pulse)
                    current.SendPong();
                else if (command == RelayProtocol.Offer)
                    StartWorker(() => Accept(token));
                else if (command == RelayProtocol.WanOffer && wan != null)
                {
                    var offer = RelayProtocol.ReadWanDescription(current);
                    wan.Accept(offer, (answer, stop) => SendWanAnswer(token, answer, stop), wanStop.Token);
                }
                else
                    throw new InvalidDataException("Unknown relay control command.");
            }
        }

        private void SendWanAnswer(byte[] token, string answer, CancellationToken stop)
        {
            var payload = RelayProtocol.EncodeWanDescription(answer);
            using (var connection = Track())
            using (stop.Register(connection.Dispose))
            {
                stop.ThrowIfCancellationRequested();
                connection.Connect(RelayProtocol.WanAnswer, hostToken, token, RelayProtocol.SizePrefix(payload), payload);
            }
        }

        private void Accept(byte[] token)
        {
            RelayConnection connection = null;
            bool handedOff = false;
            try
            {
                connection = Track();
                connection.Connect(RelayProtocol.Pair, hostToken, token);
                if (IsDisposed())
                    return;
                accept(connection);
                handedOff = true;
            }
            catch (Exception error)
            {
                if (!RelayProtocol.IsConnectionError(error))
                    throw;
            }
            finally
            {
                if (!handedOff && connection != null)
                    connection.Dispose();
            }
        }

        private RelayConnection Track()
        {
            lock (gate)
            {
                if (disposed)
                    throw new ObjectDisposedException("RelayHostTransport");
                var connection = new RelayConnection(endpoint, Untrack);
                connections.Add(connection);
                return connection;
            }
        }

        private void Untrack(RelayConnection connection)
        {
            lock (gate)
            {
                if (control == connection)
                    control = null;
                connections.Remove(connection);
            }
        }

        private bool IsDisposed()
        {
            lock (gate)
                return disposed;
        }

        private bool WaitForRetry(int delay)
        {
            lock (gate)
            {
                if (!disposed)
                    Monitor.Wait(gate, delay);
                return !disposed;
            }
        }

        private void Report(string message)
        {
            if (status != null && !IsDisposed())
                status(message);
        }

        private static void StartWorker(ThreadStart action)
        {
            new Thread(action) { IsBackground = true }.Start();
        }
    }

    internal static class RelayProtocol
    {
        public const byte Register = 1, Join = 2, Pair = 3, RegisterCode = 4, ResolveCode = 5, RevokeCode = 6;
        public const byte ReportDirectRoute = 8, ReportMemberRoute = 9;
        public const byte RegisterWan = 0x20, ResolveWan = 0x21, WanOffer = 0x22, WanAnswer = 0x23;
        public const byte Pulse = 1, Offer = 2, Pong = 3, End = 4;
        public const int TokenSize = 32, OfferSize = 16;
        public const int CodeSize = 8, MaxDescriptorSize = 4096;
        private const int MaxWanDescriptionSize = 8192;
        private static readonly Encoding WanUtf8 = new UTF8Encoding(false, true);

        public static byte[] EncodeWanDescription(string description)
        {
            var bytes = WanUtf8.GetBytes(description);
            if (bytes.Length > MaxWanDescriptionSize)
                throw new InvalidDataException("WAN description exceeds its size limit.");
            return bytes;
        }

        public static byte[] SizePrefix(byte[] payload)
        {
            return new[] { (byte)(payload.Length >> 8), (byte)payload.Length };
        }

        public static string ReadWanDescription(RelayConnection connection)
        {
            var length = connection.ReadDirectoryBytes(2);
            int size = (length[0] << 8) | length[1];
            if (size == 0 || size > MaxWanDescriptionSize)
                throw new InvalidDataException("Invalid WAN description length.");
            try { return WanUtf8.GetString(connection.ReadDirectoryBytes(size)); }
            catch (DecoderFallbackException error) { throw new InvalidDataException("Invalid WAN description encoding.", error); }
        }

        public static byte[] RandomToken()
        {
            var token = new byte[TokenSize];
            using (var random = RandomNumberGenerator.Create())
                random.GetBytes(token);
            return token;
        }

        public static byte[] Digest(byte[] data)
        {
            using (var sha = SHA256.Create())
                return sha.ComputeHash(data);
        }

        public static void ReadExactly(Stream stream, byte[] buffer)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int count = stream.Read(buffer, offset, buffer.Length - offset);
                if (count == 0)
                    throw new EndOfStreamException();
                offset += count;
            }
        }

        public static void CheckReply(int reply)
        {
            switch (reply)
            {
                case 0: return;
                case -1: throw new RelayTransportException(RelayFailure.Network, "云中转在连接完成前断开了。");
                case 1: throw new RelayTransportException(RelayFailure.Unavailable, "云房间暂时不可用，请检查邀请或稍后重试。");
                case 2: throw new RelayTransportException(RelayFailure.Busy, "云中转或房间连接已满，请稍后重试。");
                case 4: throw new RelayTransportException(RelayFailure.Ended, "房主已关闭这个云房间。");
                case 5: throw new RelayTransportException(RelayFailure.RouteConflict, "云中转已有相同刻度的其他线路记录。");
                default: throw new RelayTransportException(RelayFailure.Protocol, "云中转拒绝了请求，请核对客户端和服务版本。", reply);
            }
        }

        public static bool IsConnectionError(Exception error)
        {
            return error is IOException || error is SocketException || error is InvalidOperationException;
        }
    }

    internal sealed class RelayConnection : Stream
    {
        private const int ConnectTimeout = 5000;
        private readonly RelayEndpoint endpoint;
        private readonly TcpClient client;
        private readonly Action<RelayConnection> closed;
        private readonly object controlWrite = new object();
        private readonly object streamLifetime = new object();
        private SslStream stream;
        private int disposed;

        public RelayConnection(RelayEndpoint endpoint, Action<RelayConnection> closed = null)
        {
            this.endpoint = endpoint;
            this.closed = closed;
            IPAddress address;
            client = IPAddress.TryParse(endpoint.Host, out address) ? new TcpClient(address.AddressFamily) : new TcpClient();
        }

        public void Connect(byte command, params byte[][] fields)
        {
            try
            {
                WaitForHandshake(client.ConnectAsync(endpoint.Host, endpoint.Port));
                client.NoDelay = true;
                client.ReceiveTimeout = 8000;
                client.SendTimeout = 2500;
                var tls = new SslStream(client.GetStream(), false, endpoint.Verify);
                lock (streamLifetime)
                {
                    if (disposed != 0)
                    {
                        tls.Dispose();
                        throw new ObjectDisposedException("RelayConnection");
                    }
                    stream = tls;
                }
                WaitForHandshake(tls.AuthenticateAsClientAsync(endpoint.Host, null, SslProtocols.Tls12, endpoint.CheckRevocation));

                using (var request = new MemoryStream())
                {
                    request.Write(new byte[] { (byte)'T', (byte)'P', (byte)'R', (byte)'1', command }, 0, 5);
                    foreach (var field in fields)
                        request.Write(field, 0, field.Length);
                    var data = request.ToArray();
                    tls.Write(data, 0, data.Length);
                }
                RelayProtocol.CheckReply(tls.ReadByte());
            }
            catch (AuthenticationException)
            {
                throw new RelayTransportException(RelayFailure.Identity, "无法验证云中转服务的 TLS 身份，请核对本机中转配置。");
            }
            catch (RelayTransportException) { throw; }
            catch (Exception error)
            {
                if (!RelayProtocol.IsConnectionError(error))
                    throw;
                throw new RelayTransportException(RelayFailure.Network, "无法连接云中转服务，请检查网络后重试。");
            }
        }

        private static void WaitForHandshake(Task operation)
        {
            if (Task.WaitAny(new[] { operation }, ConnectTimeout) < 0)
                throw new RelayTransportException(RelayFailure.Network, "连接云中转服务超时。");
            operation.GetAwaiter().GetResult();
        }

        public void SendPong()
        {
            lock (controlWrite)
                WriteByte(RelayProtocol.Pong);
        }

        public byte[] ReadDirectoryBytes(int size)
        {
            var bytes = new byte[size];
            try
            {
                RelayProtocol.ReadExactly(this, bytes);
                return bytes;
            }
            catch (IOException)
            {
                throw new RelayTransportException(RelayFailure.Network, "读取云目录响应时连接中断，请稍后重试。");
            }
        }

        public void TryEndRoom()
        {
            if (!Monitor.TryEnter(controlWrite, 150))
                return;
            try
            {
                WriteTimeout = 500;
                WriteByte(RelayProtocol.End);
            }
            catch (Exception error)
            {
                if (!RelayProtocol.IsConnectionError(error))
                    throw;
            }
            finally
            {
                Monitor.Exit(controlWrite);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref disposed, 1) == 0)
            {
                try
                {
                    client.Close();
                    SslStream active;
                    lock (streamLifetime)
                        active = stream;
                    if (active != null)
                        active.Dispose();
                }
                finally
                {
                    if (closed != null)
                        closed(this);
                }
            }
            base.Dispose(disposing);
        }

        public override bool CanRead { get { return Volatile.Read(ref disposed) == 0; } }
        public override bool CanWrite { get { return Volatile.Read(ref disposed) == 0; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanTimeout { get { return true; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override int ReadTimeout { get { return stream.ReadTimeout; } set { stream.ReadTimeout = value; } }
        public override int WriteTimeout { get { return stream.WriteTimeout; } set { stream.WriteTimeout = value; } }
        public override void Flush() { stream.Flush(); }
        public override int Read(byte[] buffer, int offset, int count) { return stream.Read(buffer, offset, count); }
        public override void Write(byte[] buffer, int offset, int count) { stream.Write(buffer, offset, count); }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
    }

    internal sealed class RelayEndpoint
    {
        internal const string DefaultResource = "TwinPlay.DefaultRelay";
        private const string ConfigurationFile = "TwinPlay.relay.conf";
        private static readonly object ConfigurationGate = new object();
        private static RelayEndpoint selected;
        private static bool useConfigurationFile;

        public readonly string Host;
        public readonly int Port;
        private readonly byte[] pin;

        private RelayEndpoint(string host, int port, byte[] pin)
        {
            Host = host;
            Port = port;
            this.pin = pin;
        }

        public bool CheckRevocation { get { return pin == null; } }

        public static RelayEndpoint Load()
        {
            lock (ConfigurationGate)
            {
                if (selected == null)
                    selected = SelectEndpoint();
                return selected;
            }
        }

        // A running client keeps its validated endpoint for lookups, joins and reconnects.
        private static RelayEndpoint SelectEndpoint()
        {
            string host = Environment.GetEnvironmentVariable("TWINPLAY_RELAY_HOST");
            string portValue = Environment.GetEnvironmentVariable("TWINPLAY_RELAY_PORT");
            string pinValue = Environment.GetEnvironmentVariable("TWINPLAY_RELAY_CERT_SHA256");
            if (host != null || portValue != null || pinValue != null)
                return Create(host, portValue, pinValue, "中转环境变量 TWINPLAY_RELAY_HOST");

            try
            {
                using (var reader = File.OpenText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ConfigurationFile)))
                {
                    useConfigurationFile = true;
                    return ReadConfiguration(reader, ConfigurationFile);
                }
            }
            catch (FileNotFoundException)
            {
                if (useConfigurationFile)
                    throw new RelayTransportException(RelayFailure.Configuration, "请恢复程序旁的 TwinPlay.relay.conf 后重试。");
            }
            catch (RelayTransportException) { throw; }
            catch (Exception error)
            {
                if (!(error is IOException) && !(error is UnauthorizedAccessException))
                    throw;
                useConfigurationFile = true;
                throw new RelayTransportException(RelayFailure.Configuration, "无法读取 TwinPlay.relay.conf。");
            }

            using (var resource = typeof(RelayEndpoint).Assembly.GetManifestResourceStream(DefaultResource))
            {
                if (resource == null)
                    throw new RelayTransportException(RelayFailure.Configuration, "此构建没有内置云中转。请设置中转环境变量或配置 TwinPlay.relay.conf。");
                using (var reader = new StreamReader(resource))
                    return ReadConfiguration(reader, "内置云中转");
            }
        }

        private static RelayEndpoint Create(string host, string portValue, string pinValue, string source)
        {
            host = (host ?? "").Trim();
            if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
                throw new RelayTransportException(RelayFailure.Configuration, "请在「" + source + "」中提供有效的云中转主机名。");
            int port = 443;
            if (portValue != null && (!int.TryParse(portValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port) ||
                port < 1 || port > 65535))
                throw new RelayTransportException(RelayFailure.Configuration, "云中转端口配置无效。");
            return new RelayEndpoint(host, port, pinValue == null ? null : ParsePin(pinValue.Trim()));
        }

        private static RelayEndpoint ReadConfiguration(TextReader reader, string source)
        {
            var config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (string line; (line = reader.ReadLine()) != null;)
            {
                var entry = line.Trim();
                if (entry.Length == 0 || entry.StartsWith("#", StringComparison.Ordinal))
                    continue;
                var fields = entry.Split(new[] { '=' }, 2);
                var key = fields[0].Trim().ToLowerInvariant();
                if (fields.Length != 2 || config.ContainsKey(key) ||
                    (key != "host" && key != "port" && key != "cert-sha256"))
                    throw new RelayTransportException(RelayFailure.Configuration, source + "的配置项无效或重复。");
                config.Add(key, fields[1].Trim());
            }
            string host, port, pin;
            config.TryGetValue("host", out host);
            config.TryGetValue("port", out port);
            config.TryGetValue("cert-sha256", out pin);
            return Create(host, port, pin, source);
        }

        private static byte[] ParsePin(string value)
        {
            var bytes = new byte[RelayProtocol.TokenSize];
            if (value.Length == 2 * bytes.Length)
            {
                for (int i = 0; i < bytes.Length; i++)
                {
                    if (!Uri.IsHexDigit(value[2 * i]) || !Uri.IsHexDigit(value[2 * i + 1]))
                        break;
                    bytes[i] = byte.Parse(value.Substring(2 * i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    if (i == bytes.Length - 1)
                        return bytes;
                }
            }
            throw new RelayTransportException(RelayFailure.Configuration, "云中转证书指纹必须为 64 位十六进制 SHA-256。");
        }

        public bool Verify(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors)
        {
            if (pin == null)
                return errors == SslPolicyErrors.None;
            if (certificate == null)
                return false;
            using (var leaf = new X509Certificate2(certificate))
            {
                var now = DateTime.UtcNow;
                if (now < leaf.NotBefore.ToUniversalTime() || now > leaf.NotAfter.ToUniversalTime())
                    return false;
                var digest = RelayProtocol.Digest(leaf.RawData);
                int difference = 0;
                for (int i = 0; i < pin.Length; i++)
                    difference |= pin[i] ^ digest[i];
                return difference == 0;
            }
        }
    }
}

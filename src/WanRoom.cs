using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TwinPlay
{
    internal sealed class WanRoomHost : IWanOfferHandler
    {
        private readonly Action<WanRoomStream> admit;
        private readonly object gate = new object();
        private WanRoomBrowser browser;
        private int pending;
        private bool disposed;

        public WanRoomHost(Action<WanRoomStream> admit)
        {
            this.admit = admit;
        }

        public void Accept(string offer, Action<string, CancellationToken> answer, CancellationToken stop)
        {
            WanRoomBrowser active = null;
            lock (gate)
            {
                if (disposed || pending >= Room.Capacity - 1)
                    return;
                pending++;
                if (WebViewRuntime.Current.State.CanUseWebView)
                {
                    if (browser == null || browser.Failed)
                    {
                        if (browser != null)
                            browser.Dispose();
                        browser = new WanRoomBrowser();
                    }
                    active = browser;
                }
            }
            Network.StartWorker(() =>
            {
                WanRoomStream stream = null;
                bool answered = false;
                string stage = "remote-candidates";
                try
                {
                    if (active == null)
                    {
                        RoomLog.Write("HOST_WAN_SKIPPED_WEBVIEW");
                        RejectOffer(answer, stop);
                        return;
                    }
                    using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop))
                    {
                        limit.CancelAfter(WanRoomBrowser.AttemptMilliseconds);
                        if (!offer.StartsWith(WanSdp.UpgradeOffer, StringComparison.Ordinal))
                            throw new InvalidDataException("An upgrade offer is required.");
                        var remote = WanSdp.ForInternet(offer.Substring(WanSdp.UpgradeOffer.Length), "HOST", "remote");
                        stream = new WanRoomStream(active, false);
                        stage = "browser";
                        active.Start(stream, remote, limit.Token);
                        stage = "local-candidates";
                        var local = WanSdp.ForInternet(WanRoomBrowser.Wait(stream.Description, limit.Token), "HOST", "local");
                        stage = "answer";
                        answer(local, limit.Token);
                        answered = true;
                        stage = "ice";
                        WanRoomBrowser.Wait(stream.Opened, limit.Token);
                        limit.Token.ThrowIfCancellationRequested();
                        admit(stream);
                        stream = null;
                    }
                }
                catch (Exception error)
                {
                    if (!WanRoomBrowser.IsAttemptError(error))
                        throw;
                    RoomLog.Write("HOST_WAN_ATTEMPT_FAILED stage=" + stage + " " + error.GetType().Name);
                    if (!answered)
                        RejectOffer(answer, stop);
                }
                finally
                {
                    if (stream != null)
                        stream.Dispose();
                    lock (gate)
                        pending--;
                }
            });
        }

        private static void RejectOffer(Action<string, CancellationToken> answer, CancellationToken stop)
        {
            if (stop.IsCancellationRequested)
                return;
            try
            {
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop))
                {
                    limit.CancelAfter(1000);
                    answer("", limit.Token);
                }
            }
            catch (Exception error)
            {
                if (!WanRoomBrowser.IsAttemptError(error))
                    throw;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                if (browser != null)
                    browser.Dispose();
            }
        }
    }

    internal static class WanRoomGuest
    {
        public static WanRoomStream Open(string invitation, CancellationToken stop)
        {
            if (!WebViewRuntime.Current.State.CanUseWebView)
                return null;
            var elapsed = Stopwatch.StartNew();
            var stream = new WanRoomStream(new WanRoomBrowser(), true);
            bool connected = false;
            string stage = "browser";
            try
            {
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop))
                {
                    limit.CancelAfter(WanRoomBrowser.AttemptMilliseconds);
                    stream.Browser.Start(stream, null, limit.Token);
                    stage = "local-candidates";
                    var offer = WanSdp.ForInternet(WanRoomBrowser.Wait(stream.Description, limit.Token), "GUEST", "local");
                    stage = "offer";
                    var answer = RelayTransport.ExchangeWanOffer(invitation, WanSdp.UpgradeOffer + offer, limit.Token);
                    stage = "remote-candidates";
                    stream.Browser.Post(stream, "answer", WanSdp.ForInternet(answer, "GUEST", "remote"));
                    stage = "ice";
                    WanRoomBrowser.Wait(stream.Opened, limit.Token);
                    limit.Token.ThrowIfCancellationRequested();
                    connected = true;
                    RoomLog.Write("GUEST_WAN_READY ms=" + elapsed.ElapsedMilliseconds);
                    return stream;
                }
            }
            catch (Exception error)
            {
                stop.ThrowIfCancellationRequested();
                if (!WanRoomBrowser.IsAttemptError(error))
                    throw;
                RoomLog.Write("GUEST_WAN_FALLBACK ms=" + elapsed.ElapsedMilliseconds + " stage=" + stage + " " + error.GetType().Name);
                return null;
            }
            finally
            {
                if (!connected)
                    stream.Dispose();
            }
        }
    }

    internal static class WanSdp
    {
        public const string UpgradeOffer = "TwinPlay upgrade 1\n";
        private static readonly Regex Candidate = new Regex(
            @"^a=candidate:([a-zA-Z0-9+/]{1,32}) 1 udp ([0-9]{1,10}) ([^ ]{1,45}) ([0-9]{1,5}) typ (host|srflx)(?: .*)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex Fingerprint = new Regex(@"^(?:[0-9a-fA-F]{2}:){31}[0-9a-fA-F]{2}$");
        private static readonly Regex IceText = new Regex(@"^[a-zA-Z0-9+/]{4,256}$");

        public static string ForInternet(string sdp, string role, string side)
        {
            if (sdp == null || sdp.Length > 16000)
                throw new InvalidDataException("Invalid ICE description size.");
            var lines = sdp.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            var username = ReadField(lines, "a=ice-ufrag:");
            var password = ReadField(lines, "a=ice-pwd:");
            var finger = ReadField(lines, "a=fingerprint:sha-256 ");
            var setup = ReadField(lines, "a=setup:");
            if (!IceText.IsMatch(username) || !IceText.IsMatch(password) || password.Length < 22 ||
                !Fingerprint.IsMatch(finger) || (setup != "actpass" && setup != "active" && setup != "passive"))
                throw new InvalidDataException("Invalid ICE or DTLS identity.");

            // Rebuild a single data-only media section. The peer never receives private, VPN,
            // multicast, relay or TCP candidates, or browser-provided related addresses.
            var sanitized = new StringBuilder("v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\na=group:BUNDLE 0\r\n");
            sanitized.Append("m=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\nc=IN IP4 0.0.0.0\r\n");
            sanitized.Append("a=ice-ufrag:").Append(username).Append("\r\na=ice-pwd:").Append(password)
                .Append("\r\na=fingerprint:sha-256 ").Append(finger).Append("\r\na=setup:").Append(setup)
                .Append("\r\na=mid:0\r\na=sctp-port:5000\r\na=max-message-size:16384\r\n");

            int candidates = 0;
            var endpoints = new StringBuilder();
            foreach (string line in lines)
            {
                var match = Candidate.Match(line);
                IPAddress address;
                uint priority;
                int port;
                if (!match.Success || !IPAddress.TryParse(match.Groups[3].Value, out address) || !IsPublic(address) ||
                    !uint.TryParse(match.Groups[2].Value, out priority) || priority == 0 ||
                    !int.TryParse(match.Groups[4].Value, out port) || port < 1024 || port > 65535)
                    continue;
                string kind = match.Groups[5].Value.ToLowerInvariant();
                endpoints.Append(' ').Append(kind).Append('@').Append(new IPEndPoint(address, port));
                sanitized.Append("a=candidate:").Append(match.Groups[1].Value).Append(" 1 udp ")
                    .Append(priority).Append(' ').Append(address).Append(' ').Append(port).Append(" typ ").Append(kind);
                if (kind == "srflx")
                    sanitized.Append(address.AddressFamily == AddressFamily.InterNetwork ? " raddr 0.0.0.0 rport 0" : " raddr :: rport 0");
                sanitized.Append("\r\n");
                if (++candidates == 24)
                    break;
            }
            RoomLog.Write(role + "_WAN_CANDIDATES side=" + side + " count=" + candidates + endpoints);
            if (candidates == 0)
                throw new InvalidDataException("No public UDP ICE candidates.");
            return sanitized.Append("a=end-of-candidates\r\n").ToString();
        }

        private static string ReadField(string[] lines, string prefix)
        {
            string found = null;
            foreach (var line in lines)
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    if (found != null)
                        throw new InvalidDataException("Duplicate ICE description field.");
                    found = line.Substring(prefix.Length);
                }
            return found ?? "";
        }

        public static bool IsPublic(IPAddress address)
        {
            var b = address.GetAddressBytes();
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
                return address.ScopeId == 0 && (b[0] & 0xe0) == 0x20 &&
                    !(b[0] == 0x20 && b[1] == 0x01 && (b[2] < 2 || b[2] == 0x0d && b[3] == 0xb8));
            return address.AddressFamily == AddressFamily.InterNetwork &&
                b[0] != 0 && b[0] != 10 && b[0] != 26 && b[0] != 127 && b[0] < 224 &&
                !(b[0] == 100 && b[1] >= 64 && b[1] <= 127) &&
                !(b[0] == 169 && b[1] == 254) &&
                !(b[0] == 172 && b[1] >= 16 && b[1] <= 31) &&
                !(b[0] == 192 && (b[1] == 168 || b[1] == 0 && (b[2] == 0 || b[2] == 2))) &&
                !(b[0] == 198 && (b[1] == 18 || b[1] == 19 || b[1] == 51 && b[2] == 100)) &&
                !(b[0] == 203 && b[1] == 0 && b[2] == 113);
        }
    }
}

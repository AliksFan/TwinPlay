using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace TwinPlay
{
    internal sealed class WanRoomBrowser : IDisposable
    {
        private const string DocumentUri = "https://twinplay-wan.invalid/";
        public const int AttemptMilliseconds = 15000;
        private readonly TaskCompletionSource<bool> ready = NewCompletion<bool>();
        private readonly Dictionary<string, WanRoomStream> streams = new Dictionary<string, WanRoomStream>();
        private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 50000, RecursionLimit = 8 };
        private Dispatcher dispatcher;
        private HwndSource surface;
        private CoreWebView2Controller controller;
        private CoreWebView2 web;
        private int failed;
        private int closing;

        public bool Failed { get { return Volatile.Read(ref failed) != 0; } }

        public WanRoomBrowser()
        {
            var worker = new Thread(Run) { IsBackground = true, Name = "TwinPlay WAN WebRTC" };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }

        private void Run()
        {
            dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke((Action)Initialize);
            if (Volatile.Read(ref closing) != 0)
                dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
            try { Dispatcher.Run(); }
            finally
            {
                Fail("browser-closed");
                if (controller != null)
                    controller.Close();
                if (surface != null)
                    surface.Dispose();
            }
        }

        private async void Initialize()
        {
            var stage = "environment";
            try
            {
                var isolated = Environment.GetEnvironmentVariable("TWINPLAY_WEBVIEW_DATA");
                var profile = string.IsNullOrWhiteSpace(isolated)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinPlay", "WanWebView")
                    : Path.GetFullPath(isolated) + ".wan";
                var options = new CoreWebView2EnvironmentOptions("--disable-features=WebRtcHideLocalIpsWithMdns");
                var environment = await CoreWebView2Environment.CreateAsync(PlatformWebProfiles.BrowserExecutableFolder, profile, options);
                if (Volatile.Read(ref closing) != 0)
                    return;
                stage = "controller";
                surface = new HwndSource(new HwndSourceParameters("TwinPlay WebRTC")
                {
                    Width = 1, Height = 1,
                    WindowStyle = unchecked((int)0x80000000), // WS_POPUP, without WS_VISIBLE.
                    ExtendedWindowStyle = 0x08000080 // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW.
                });
                controller = await environment.CreateCoreWebView2ControllerAsync(surface.Handle);
                if (Volatile.Read(ref closing) != 0)
                {
                    controller.Close();
                    controller = null;
                    return;
                }
                controller.IsVisible = false;
                web = controller.CoreWebView2;
                stage = "document";
                web.Settings.AreDevToolsEnabled = false;
                web.Settings.AreDefaultContextMenusEnabled = false;
                web.Settings.IsWebMessageEnabled = true;
                web.NavigationStarting += delegate(object sender, CoreWebView2NavigationStartingEventArgs e)
                {
                    e.Cancel = !string.Equals(e.Uri, DocumentUri, StringComparison.Ordinal);
                    if (e.Cancel)
                        RoomLog.Write("WAN_WEBVIEW_NAVIGATION_BLOCKED");
                };
                web.NavigationCompleted += delegate(object sender, CoreWebView2NavigationCompletedEventArgs e)
                {
                    if (!e.IsSuccess) Fail("webview-navigation-" + e.WebErrorStatus);
                };
                web.NewWindowRequested += delegate(object sender, CoreWebView2NewWindowRequestedEventArgs e) { e.Handled = true; };
                web.PermissionRequested += delegate(object sender, CoreWebView2PermissionRequestedEventArgs e)
                {
                    e.State = CoreWebView2PermissionState.Deny;
                };
                web.ProcessFailed += delegate(object sender, CoreWebView2ProcessFailedEventArgs e)
                {
                    if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited ||
                        e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited)
                        Fail("webview-" + e.ProcessFailedKind);
                };
                web.WebMessageReceived += Receive;
                byte[] document;
                using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("TwinPlay.WanRoom.js"))
                using (var script = new StreamReader(resource))
                    document = Encoding.UTF8.GetBytes("<!doctype html><meta charset=utf-8><script>" + script.ReadToEnd() + "</script>");
                web.AddWebResourceRequestedFilter(DocumentUri, CoreWebView2WebResourceContext.Document,
                    CoreWebView2WebResourceRequestSourceKinds.Document);
                web.WebResourceRequested += delegate(object sender, CoreWebView2WebResourceRequestedEventArgs e)
                {
                    e.Response = environment.CreateWebResourceResponse(new MemoryStream(document, false), 200, "OK",
                        "Content-Type: text/html; charset=utf-8\r\nContent-Security-Policy: default-src 'none'; script-src 'unsafe-inline'");
                };
                web.Navigate(DocumentUri);
            }
            catch (Exception error)
            {
                if (!IsAttemptError(error))
                    throw;
                Fail("webview-" + stage + "-" + error.GetType().Name);
            }
        }

        public void Start(WanRoomStream stream, string offer, CancellationToken stop)
        {
            RoomLog.Write("WAN_WEBVIEW_START");
            Wait(ready.Task, stop);
            Schedule(stream, () =>
            {
                if (stream.Closed)
                    return;
                streams.Add(stream.Key, stream);
                Send(stream, offer == null ? "create" : "offer", offer, 0);
            });
        }

        public void Post(WanRoomStream stream, string type, string payload, int sequence = 0)
        {
            Schedule(stream, () =>
            {
                if (streams.ContainsKey(stream.Key))
                    Send(stream, type, payload, sequence);
            });
        }

        public void Remove(WanRoomStream stream)
        {
            Schedule(stream, () =>
            {
                if (streams.Remove(stream.Key))
                    Send(stream, "close", null, 0);
            });
        }

        private void Schedule(WanRoomStream stream, Action action)
        {
            var target = dispatcher;
            if (Failed || Volatile.Read(ref closing) != 0 || target == null || target.HasShutdownStarted)
            {
                stream.Fail("browser-unavailable");
                return;
            }
            target.BeginInvoke((Action)(() =>
            {
                if (Failed)
                    stream.Fail("browser-unavailable");
                else
                {
                    try { action(); }
                    catch (Exception error)
                    {
                        if (!IsAttemptError(error))
                            throw;
                        Fail("browser-" + error.GetType().Name);
                    }
                }
            }));
        }

        private void Send(WanRoomStream stream, string type, string payload, int sequence)
        {
            web.PostWebMessageAsJson(json.Serialize(new { id = stream.Key, kind = type, value = payload, sequence }));
        }

        private void Receive(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (e.Source != DocumentUri)
            {
                RoomLog.Write("WAN_WEBVIEW_MESSAGE_ORIGIN_REJECTED");
                return;
            }
            var message = json.Deserialize<BridgeMessage>(e.WebMessageAsJson);
            if (message.Kind == "ready")
            {
                RoomLog.Write("WAN_WEBVIEW_READY browser_pid=" + web.BrowserProcessId);
                ready.TrySetResult(true);
            }
            WanRoomStream stream;
            if (message.Id == null || !streams.TryGetValue(message.Id, out stream))
                return;
            switch (message.Kind)
            {
                case "description": stream.SetDescription(message.Value); break;
                case "open": stream.SetOpen(message.Local, message.Remote); break;
                case "data": stream.Receive(Convert.FromBase64String(message.Value)); break;
                case "sent": stream.SetSent(message.Sequence); break;
                case "drained": stream.SetDrained(message.Sequence); break;
                case "closed":
                    streams.Remove(message.Id);
                    stream.Fail("channel-" + message.Value);
                    break;
            }
        }

        private void Fail(string reason)
        {
            if (Interlocked.Exchange(ref failed, 1) != 0)
                return;
            if (!ready.Task.IsCompleted || reason != "browser-closed")
                RoomLog.Write("WAN_WEBVIEW_CLOSED reason=" + reason);
            ready.TrySetException(new IOException(reason));
            foreach (var stream in streams.Values)
                stream.Fail(reason);
            streams.Clear();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref closing, 1) != 0)
                return;
            var target = dispatcher;
            if (target != null && !target.HasShutdownStarted)
                target.BeginInvokeShutdown(DispatcherPriority.Background);
        }

        internal static TaskCompletionSource<T> NewCompletion<T>()
        {
            return new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        internal static T Wait<T>(Task<T> task, CancellationToken stop)
        {
            Task.WaitAny(new Task[] { task }, Timeout.Infinite, stop);
            return task.GetAwaiter().GetResult();
        }

        internal static bool IsAttemptError(Exception error)
        {
            return Network.IsConnectionError(error) || error is OperationCanceledException ||
                error is COMException || error is WebView2RuntimeNotFoundException || error is UnauthorizedAccessException;
        }

        private sealed class BridgeMessage
        {
            public string Id { get; set; }
            public string Kind { get; set; }
            public string Value { get; set; }
            public int Sequence { get; set; }
            public Candidate Local { get; set; }
            public Candidate Remote { get; set; }
        }

        internal sealed class Candidate
        {
            public string Address { get; set; }
            public int Port { get; set; }
            public string Type { get; set; }
            public string Protocol { get; set; }

            public IPEndPoint Endpoint()
            {
                IPAddress address;
                return Protocol == "udp" && (Type == "host" || Type == "srflx" || Type == "prflx") &&
                    Port >= 1024 && Port <= 65535 && Address != null && IPAddress.TryParse(Address, out address)
                    ? new IPEndPoint(address, Port) : null;
            }
        }
    }

    internal sealed class WanRoomStream : Stream
    {
        private const int ChunkSize = 12288;
        private const int ReceiveLimit = 512 * 1024;
        private readonly object gate = new object();
        private readonly object writer = new object();
        private readonly bool ownsBrowser;
        private readonly Queue<ArraySegment<byte>> incoming = new Queue<ArraySegment<byte>>();
        private readonly TaskCompletionSource<string> description = WanRoomBrowser.NewCompletion<string>();
        private readonly TaskCompletionSource<bool> opened = WanRoomBrowser.NewCompletion<bool>();
        private ArraySegment<byte> next;
        private int buffered;
        private int sequence;
        private int written;
        private int drained;
        private string failure;
        private int disposed;

        public readonly string Key = Guid.NewGuid().ToString("N");
        public readonly WanRoomBrowser Browser;
        public Task<string> Description { get { return description.Task; } }
        public Task<bool> Opened { get { return opened.Task; } }
        public string Endpoint { get; private set; }
        public bool Closed { get { lock (gate) return failure != null; } }

        public WanRoomStream(WanRoomBrowser browser, bool ownsBrowser)
        {
            Browser = browser;
            this.ownsBrowser = ownsBrowser;
            ReadTimeout = Network.HandshakeTimeout;
            WriteTimeout = Network.WriteTimeout;
        }

        public void SetDescription(string sdp)
        {
            description.TrySetResult(sdp);
        }

        public void SetOpen(WanRoomBrowser.Candidate local, WanRoomBrowser.Candidate remote)
        {
            var near = local == null ? null : local.Endpoint();
            var far = remote == null ? null : remote.Endpoint();
            if (near == null || far == null || Network.IsRadminAddress(near.Address) ||
                IPAddress.IsLoopback(near.Address) || !WanSdp.IsPublic(far.Address))
            {
                Fail("non-public-candidate-pair");
                return;
            }
            Endpoint = far.ToString();
            RoomLog.Write((ownsBrowser ? "GUEST" : "HOST") + "_WAN_PAIR local=" + near + " type=" + local.Type +
                " remote=" + far + " type=" + remote.Type + " protocol=udp");
            opened.TrySetResult(true);
        }

        public void Receive(byte[] packet)
        {
            lock (gate)
            {
                if (failure != null)
                    return;
                if (packet.Length == 0 || packet.Length > ChunkSize || packet.Length > ReceiveLimit - buffered ||
                    incoming.Count >= 256)
                {
                    Fail("receive-buffer-limit");
                    return;
                }
                incoming.Enqueue(new ArraySegment<byte>(packet));
                buffered += packet.Length;
                Monitor.PulseAll(gate);
            }
        }

        public void SetSent(int completed)
        {
            lock (gate)
            {
                written = completed;
                Monitor.PulseAll(gate);
            }
        }

        public void SetDrained(int completed)
        {
            lock (gate)
            {
                drained = completed;
                Monitor.PulseAll(gate);
            }
        }

        public void Fail(string reason)
        {
            lock (gate)
            {
                if (failure != null)
                    return;
                failure = reason;
                description.TrySetException(new IOException(reason));
                opened.TrySetException(new IOException(reason));
                Monitor.PulseAll(gate);
            }
            RoomLog.Write((ownsBrowser ? "GUEST" : "HOST") + "_WAN_STREAM_CLOSED reason=" + reason);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref disposed, 1) == 0)
            {
                Fail("disposed");
                Browser.Remove(this);
                if (ownsBrowser)
                    Browser.Dispose();
            }
            base.Dispose(disposing);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0)
                return 0;
            lock (gate)
            {
                var elapsed = Stopwatch.StartNew();
                while (next.Count == 0 && incoming.Count == 0)
                {
                    if (failure != null)
                        return 0;
                    WaitForSignal(elapsed, ReadTimeout);
                }
                if (next.Count == 0)
                    next = incoming.Dequeue();
                int size = Math.Min(count, next.Count);
                Buffer.BlockCopy(next.Array, next.Offset, buffer, offset, size);
                next = new ArraySegment<byte>(next.Array, next.Offset + size, next.Count - size);
                buffered -= size;
                return size;
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (writer)
            {
                var elapsed = Stopwatch.StartNew();
                while (count != 0)
                {
                    int size = Math.Min(ChunkSize, count);
                    string data = Convert.ToBase64String(buffer, offset, size);
                    lock (gate)
                    {
                        if (failure != null)
                            throw new IOException(failure);
                        int expected = ++sequence;
                        Browser.Post(this, "send", data, expected);
                        while (failure == null && written != expected)
                            WaitForSignal(elapsed, WriteTimeout);
                        if (failure != null)
                            throw new IOException(failure);
                    }
                    offset += size;
                    count -= size;
                }
            }
        }

        private void WaitForSignal(Stopwatch elapsed, int timeout)
        {
            int remaining = timeout - (int)elapsed.ElapsedMilliseconds;
            if (remaining <= 0 || !Monitor.Wait(gate, remaining))
                throw new IOException("WAN room stream timed out.");
        }

        public override bool CanRead { get { return !Closed; } }
        public override bool CanWrite { get { return !Closed; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanTimeout { get { return true; } }
        public override int ReadTimeout { get; set; }
        public override int WriteTimeout { get; set; }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override void Flush()
        {
            lock (writer)
            lock (gate)
            {
                if (failure != null)
                    throw new IOException(failure);
                int expected = ++sequence;
                Browser.Post(this, "drain", null, expected);
                var elapsed = Stopwatch.StartNew();
                while (failure == null && drained != expected)
                    WaitForSignal(elapsed, WriteTimeout);
                if (failure != null && drained != expected)
                    throw new IOException(failure);
            }
        }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
    }
}

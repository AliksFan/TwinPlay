using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace TwinPlay
{
    internal sealed class WebViewRuntimeService : IWebViewRuntimeService
    {
        private readonly object gate = new object();
        private readonly Func<WebViewRuntimeState> detect;
        private readonly Func<Task<string>> installAndVerify;
        private readonly List<Subscription> subscriptions = new List<Subscription>();
        private WebViewRuntimeState state;
        private TaskCompletionSource<WebViewRuntimeState> active;

        internal WebViewRuntimeService(Func<WebViewRuntimeState> detect, Func<Task<string>> installAndVerify)
        {
            this.detect = detect;
            this.installAndVerify = installAndVerify;
            state = detect();
            Log(state);
        }

        public WebViewRuntimeState State { get { return Volatile.Read(ref state); } }

        public IDisposable Subscribe(Dispatcher dispatcher, Action<WebViewRuntimeState> observer)
        {
            if (dispatcher == null)
                throw new ArgumentNullException("dispatcher");
            if (observer == null)
                throw new ArgumentNullException("observer");
            var subscription = new Subscription(this, dispatcher, observer);
            lock (gate)
                subscriptions.Add(subscription);
            return subscription;
        }

        public Task<WebViewRuntimeState> InstallAsync()
        {
            lock (gate)
            {
                if (active != null)
                    return active.Task;
                if (state.InstallState == WebViewRuntimeInstallState.Completed)
                    return Task.FromResult(state);

                var attempt = new TaskCompletionSource<WebViewRuntimeState>(TaskCreationOptions.RunContinuationsAsynchronously);
                active = attempt;
                Publish(new WebViewRuntimeState(state.SystemVersion, state.LegacyVersion, WebViewRuntimeInstallState.Installing));
                Task.Run(() => CompleteAttemptAsync(attempt));
                return attempt.Task;
            }
        }

        private async Task CompleteAttemptAsync(TaskCompletionSource<WebViewRuntimeState> attempt)
        {
            WebViewRuntimeState result;
            var before = State;
            try
            {
                var verifiedVersion = await installAndVerify().ConfigureAwait(false);
                if (string.IsNullOrEmpty(verifiedVersion))
                    throw new InvalidOperationException("The WebView2 initialization test returned no version.");
                result = new WebViewRuntimeState(verifiedVersion, detect().LegacyVersion, WebViewRuntimeInstallState.Completed);
            }
            catch (OperationCanceledException)
            {
                result = new WebViewRuntimeState(before.SystemVersion, before.LegacyVersion,
                    WebViewRuntimeInstallState.Cancelled, "已取消安装 WebView2，可重试。");
            }
            catch (Exception error)
            {
                RoomLog.Write("WEBVIEW2_INSTALL_ERROR " + error.GetType().Name + " hresult=" + error.HResult.ToString("X8"));
                var installerError = error as WebViewRuntimeInstallException;
                var message = installerError == null ? "WebView2 安装或初始化失败，请重试。" : installerError.Message;
                result = new WebViewRuntimeState(before.SystemVersion, before.LegacyVersion, WebViewRuntimeInstallState.Failed, message);
            }

            lock (gate)
            {
                Publish(result);
                active = null;
                attempt.SetResult(result);
            }
        }

        private void Publish(WebViewRuntimeState snapshot)
        {
            Volatile.Write(ref state, snapshot);
            Log(snapshot);
            foreach (var subscription in subscriptions)
                subscription.Post(snapshot);
        }

        private static void Log(WebViewRuntimeState snapshot)
        {
            RoomLog.Write("WEBVIEW2_RUNTIME source=" + snapshot.Source + " system=" + (snapshot.SystemVersion ?? "none") +
                " legacy=" + (snapshot.LegacyVersion ?? "none") + " install=" + snapshot.InstallState);
        }

        private sealed class Subscription : IDisposable
        {
            private readonly WebViewRuntimeService owner;
            private readonly Dispatcher dispatcher;
            private Action<WebViewRuntimeState> observer;

            internal Subscription(WebViewRuntimeService owner, Dispatcher dispatcher, Action<WebViewRuntimeState> observer)
            {
                this.owner = owner;
                this.dispatcher = dispatcher;
                this.observer = observer;
            }

            internal void Post(WebViewRuntimeState snapshot)
            {
                if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                    return;
                dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
                {
                    var callback = Volatile.Read(ref observer);
                    if (callback != null)
                        callback(snapshot);
                }));
            }

            public void Dispose()
            {
                lock (owner.gate)
                {
                    Volatile.Write(ref observer, null);
                    owner.subscriptions.Remove(this);
                }
            }
        }
    }

    internal sealed class WebViewRuntimeInstallException : Exception
    {
        internal WebViewRuntimeInstallException(string message) : base(message) { }
    }
}

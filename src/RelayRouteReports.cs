using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace TwinPlay
{
    internal sealed class RelayRouteReports
    {
        public const byte AttemptsExhausted = 0x80;
        private const int MaximumDelay = 30000;
        private readonly Guid member;
        private readonly CancellationToken stop;
        private readonly object gate = new object();
        private readonly List<PendingReport> pending = new List<PendingReport>();
        private bool sending;

        public RelayRouteReports(Guid member, CancellationToken stop)
        {
            this.member = member;
            this.stop = stop;
        }

        public void Stage(string invitation, byte outcome, double hostTick)
        {
            lock (gate)
            {
                if (stop.IsCancellationRequested)
                    return;
                pending.Add(new PendingReport(invitation, outcome, hostTick));
                if (!sending)
                {
                    sending = true;
                    Network.StartWorker(Drain);
                }
                Monitor.Pulse(gate);
            }
        }

        private void Drain()
        {
            using (stop.Register(Wake))
            {
                while (true)
                {
                    PendingReport report;
                    lock (gate)
                    {
                        if (pending.Count == 0 || stop.IsCancellationRequested)
                        {
                            pending.Clear();
                            sending = false;
                            return;
                        }
                        report = pending.OrderBy(item => item.NextAttempt).First();
                        var wait = (int)Math.Ceiling((report.NextAttempt - PlaybackState.Now) * 1000);
                        if (wait > 0)
                        {
                            Monitor.Wait(gate, wait);
                            continue;
                        }
                        pending.Remove(report);
                    }
                    if (!TrySend(report))
                        lock (gate)
                            pending.Add(report);
                }
            }
        }

        private void Wake()
        {
            lock (gate)
                Monitor.Pulse(gate);
        }

        private bool TrySend(PendingReport report)
        {
            report.Attempts++;
            try
            {
                RelayTransport.SendRouteReport(report.Invitation, member, report.Outcome, report.HostTick, stop);
                RoomLog.Write("GUEST_ROUTE_REPORT_CONFIRMED " + report.Label + " attempt=" + report.Attempts);
                return true;
            }
            catch (OperationCanceledException)
            {
                if (!stop.IsCancellationRequested)
                    throw;
                return true;
            }
            catch (RelayTransportException error)
            {
                if (stop.IsCancellationRequested)
                    return true;
                if (error.Failure == RelayFailure.Ended || error.Failure == RelayFailure.RouteConflict)
                {
                    // A closed room or a different durable record at this key cannot accept this event.
                    RoomLog.Write("GUEST_ROUTE_REPORT_TERMINAL " + report.Label + " attempt=" + report.Attempts +
                        " reason=" + error.Failure);
                    return true;
                }
                RoomLog.Write("GUEST_ROUTE_REPORT_RETRY " + report.Label + " attempt=" + report.Attempts +
                    " reason=" + (error.Reply == 3 ? "DurableProtocolUnavailable" : error.Failure.ToString()));
                if (error.Reply == 3)
                {
                    // Older services accept the original direct report, with a best-effort ACK.
                    // Keep the durable event pending in case the directory is upgraded mid-session.
                    if (report.Outcome != AttemptsExhausted && !report.LegacyAccepted)
                        report.LegacyAccepted = TryLegacy(report);
                    report.Delay = MaximumDelay;
                }
                report.NextAttempt = PlaybackState.Now + report.Delay / 1000.0;
                report.Delay = Math.Min(MaximumDelay, report.Delay * 2);
                return false;
            }
        }

        private bool TryLegacy(PendingReport report)
        {
            try
            {
                RelayTransport.SendRouteReport(report.Invitation, member, report.Outcome, report.HostTick, stop,
                    legacy: true);
                RoomLog.Write("GUEST_ROUTE_REPORT_LEGACY_ACK " + report.Label);
                return true;
            }
            catch (Exception error)
            {
                if (!(error is RelayTransportException) && !(error is OperationCanceledException && stop.IsCancellationRequested))
                    throw;
                return false;
            }
        }

        private sealed class PendingReport
        {
            public readonly string Invitation;
            public readonly byte Outcome;
            public readonly double HostTick;
            public int Attempts;
            public int Delay = 500;
            public double NextAttempt;
            public bool LegacyAccepted;
            public string Label
            {
                get { return Outcome == AttemptsExhausted ? "outcome=RelayAttemptsExhausted" : "path=" + (RoomPath)Outcome; }
            }

            public PendingReport(string invitation, byte outcome, double hostTick)
            {
                Invitation = invitation;
                Outcome = outcome;
                HostTick = hostTick;
            }
        }
    }
}

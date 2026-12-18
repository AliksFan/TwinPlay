using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TwinPlay
{
    internal enum ShortFeedMiss { Unavailable, Empty, LoginRequired, RateLimited }

    internal sealed class ShortAttempt
    {
        public readonly ShortWork Work;
        public readonly ShortFeedMiss Miss;

        public ShortAttempt(ShortWork work, ShortFeedMiss miss = ShortFeedMiss.Unavailable)
        {
            Work = work;
            Miss = miss;
        }
    }

    // Dispatcher-owned. A canceled read occupies its channel until its adapter has returned.
    internal sealed class ShortChannelRotation
    {
        internal sealed class Candidate
        {
            public readonly ShortSource Source;
            public readonly long Selection;
            public readonly Guid Token = Guid.NewGuid();
            public readonly CancellationTokenSource Lifetime = new CancellationTokenSource();
            public Task Pending;
            public ShortAttempt Result;
            public bool Finished;
            public bool Invalidated;

            public Candidate(ShortSource source, long selection)
            {
                Source = source;
                Selection = selection;
            }

            public ShortWork Work { get { return Result == null ? null : Result.Work; } }
        }

        private readonly Func<ShortSource, ShortWork, ShortWork[], bool, CancellationToken, Task<ShortAttempt>> read;
        private readonly Dictionary<ShortSource, List<Candidate>> channels = new Dictionary<ShortSource, List<Candidate>>();
        private readonly List<ShortSource> missed = new List<ShortSource>();
        public event Action Updated;

        public ShortChannelRotation(Func<ShortSource, ShortWork, ShortWork[], bool, CancellationToken, Task<ShortAttempt>> read)
        {
            this.read = read;
        }

        public ShortSource[] Order(ShortSource[] eligible)
        {
            return missed.Where(eligible.Contains).Concat(eligible).Distinct().ToArray();
        }

        public void Prepare(ShortSource[] eligible, long selection, ShortWork current, bool retryFailures, ShortWork[] recent = null)
        {
            foreach (var source in eligible)
            {
                List<Candidate> channel;
                if (!channels.TryGetValue(source, out channel))
                    channels[source] = channel = new List<Candidate>();
                bool refresh = channel.Any(candidate => candidate.Finished && !candidate.Invalidated && candidate.Work == null);
                channel.RemoveAll(candidate => candidate.Finished && (candidate.Invalidated ||
                    candidate.Work != null && Excluded(candidate.Work, current, recent) ||
                    candidate.Work == null && (candidate.Selection != selection || retryFailures)));
                if (channel.Count == 0)
                    StartRead(channel, source, selection, current, recent, refresh);
            }
        }

        public void PrepareLookahead(ShortSource[] ordered, long selection, ShortWork current, ShortWork[] recent, int total)
        {
            if (total <= 1)
                return;
            // One adapter call per channel. Keep the earlier candidate until a confirmed play or exclusion.
            int perChannel = Math.Max(1, (total + ordered.Length - 1) / Math.Max(1, ordered.Length));
            foreach (var source in ordered)
            {
                List<Candidate> channel;
                if (!channels.TryGetValue(source, out channel) || channel.Count == 0 || channel.Count >= perChannel ||
                    channel.Any(candidate => !IsUsable(candidate, current, recent)))
                    continue;
                var excluded = recent.Concat(channel.Select(candidate => candidate.Work)).ToArray();
                StartRead(channel, source, selection, current, excluded);
            }
        }

        public IEnumerable<Candidate> Alternatives(ShortSource[] ordered, Candidate first, ShortWork current, ShortWork[] recent)
        {
            var rotation = ordered.SkipWhile(source => source != first.Source).Skip(1)
                .Concat(ordered.TakeWhile(source => source != first.Source)).Concat(new[] { first.Source });
            var queues = rotation.Where(channels.ContainsKey).Distinct().Select(source =>
                new Queue<Candidate>(channels[source].Where(candidate => candidate != first && IsUsable(candidate, current, recent)))).ToArray();
            while (queues.Any(queue => queue.Count != 0))
                foreach (var queue in queues)
                    if (queue.Count != 0)
                        yield return queue.Dequeue();
        }

        private void StartRead(List<Candidate> channel, ShortSource source, long selection, ShortWork current, ShortWork[] recent,
            bool refresh = false)
        {
            var candidate = new Candidate(source, selection);
            channel.Add(candidate);
            candidate.Pending = ReadAsync(candidate, current, recent, refresh);
        }

        private async Task ReadAsync(Candidate candidate, ShortWork current, ShortWork[] recent, bool refresh)
        {
            // Publish the task before entering an adapter, even if the adapter completes immediately.
            await Task.Yield();
            try
            {
                candidate.Lifetime.Token.ThrowIfCancellationRequested();
                var result = await read(candidate.Source, current, recent ?? new ShortWork[0], refresh, candidate.Lifetime.Token);
                if (!candidate.Invalidated && result != null)
                    candidate.Result = result.Work != null && Excluded(result.Work, current, recent)
                        ? new ShortAttempt(null, ShortFeedMiss.Empty) : result;
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                RoomLog.Write("SHORT_FEED source=" + candidate.Source + " result=" + error.GetType().Name);
                candidate.Result = new ShortAttempt(null);
            }
            await Task.Yield();
            candidate.Finished = true;
            candidate.Lifetime.Dispose();
            var updated = Updated;
            if (updated != null)
                updated();
        }

        public Candidate Choose(ShortSource[] ordered, ShortWork current, out ShortSource[] skipped, ShortWork[] recent = null)
        {
            var waiting = new List<ShortSource>();
            foreach (var source in ordered)
            {
                List<Candidate> channel;
                if (!channels.TryGetValue(source, out channel))
                    continue;
                var candidate = channel.FirstOrDefault(entry => !entry.Invalidated &&
                    (!entry.Finished || IsUsable(entry, current, recent)));
                if (candidate == null)
                    continue;
                if (IsUsable(candidate, current, recent))
                {
                    skipped = waiting.ToArray();
                    return candidate;
                }
                if (!candidate.Finished)
                    waiting.Add(source);
            }
            skipped = new ShortSource[0];
            return null;
        }

        public IEnumerable<ShortWork> LocalWorks(Predicate<ShortSource> enabled = null)
        {
            return channels.Values.SelectMany(channel => channel).Where(candidate => !candidate.Invalidated && candidate.Work != null &&
                (enabled == null || enabled(candidate.Source)))
                .Select(candidate => candidate.Work).GroupBy(work => work.Url).Select(group => group.First());
        }

        public IEnumerable<Task> Pending(ShortSource[] eligible)
        {
            return eligible.Where(channels.ContainsKey).SelectMany(source => channels[source])
                .Where(candidate => !candidate.Finished).Select(candidate => candidate.Pending);
        }

        public IEnumerable<ShortFeedMiss> Failures(ShortSource[] eligible)
        {
            return eligible.Where(channels.ContainsKey).SelectMany(source => channels[source])
                .Where(candidate => !candidate.Invalidated && candidate.Finished && candidate.Result != null && candidate.Work == null)
                .Select(candidate => candidate.Result.Miss).Distinct();
        }

        public bool IsUsable(Candidate candidate, ShortWork current, ShortWork[] recent = null)
        {
            List<Candidate> channel;
            return candidate.Finished && !candidate.Invalidated && candidate.Work != null &&
                channels.TryGetValue(candidate.Source, out channel) && channel.Contains(candidate) &&
                !Excluded(candidate.Work, current, recent);
        }

        private static bool Excluded(ShortWork work, ShortWork current, ShortWork[] recent)
        {
            var url = work.Url;
            return current != null && current.Url == url || recent != null && recent.Any(previous => previous.Url == url);
        }

        public bool Accept(Candidate candidate, IEnumerable<ShortSource> skipped)
        {
            if (!IsUsable(candidate, null))
                return false;
            channels[candidate.Source].Remove(candidate);
            missed.Remove(candidate.Source);
            foreach (var source in skipped)
                if (!missed.Contains(source))
                    missed.Add(source);
            return true;
        }

        public void Invalidate(Predicate<ShortSource> matches, bool forgetMisses)
        {
            foreach (var candidate in channels.Values.SelectMany(channel => channel).Where(candidate => matches(candidate.Source) && !candidate.Invalidated))
            {
                candidate.Invalidated = true;
                if (!candidate.Finished)
                    candidate.Lifetime.Cancel();
            }
            if (forgetMisses)
                missed.RemoveAll(matches);
        }
    }
}

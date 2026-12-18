using System;
using System.Collections.Generic;
using System.Globalization;
using System.Web.Script.Serialization;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private const string DraftMessage = "workSocialDraft:";
        private readonly SocialSession biliSocialSession = new SocialSession();
        private readonly SocialSession douyinSocialSession = new SocialSession();
        private readonly Dictionary<string, Dictionary<string, HeldDraft>> socialDrafts =
            new Dictionary<string, Dictionary<string, HeldDraft>>(StringComparer.Ordinal);
        private readonly Dictionary<string, DraftBinding> socialDraftBindings = new Dictionary<string, DraftBinding>();
        private readonly Queue<string> socialDraftBindingOrder = new Queue<string>();
        private DraftBinding activeSocialDraft;
        private long socialCommandOrder;

        private sealed class SocialSession
        {
            public string Account;
            public bool Suspended;
            public bool SignedOut;
            public long Generation;
        }

        private sealed class HeldDraft
        {
            public long Session;
            public int Revision;
            public string Text;
        }

        private sealed class DraftBinding
        {
            public string Scope, Key;
            public long Session, Generation;
            public SocialSession AccountSession;
        }

        private sealed class DraftChange
        {
            public DraftChange() { }
            public string Binding { get; set; }
            public string Target { get; set; }
            public string Text { get; set; }
            public int Revision { get; set; }
            public bool Sent { get; set; }
        }

        private SocialSession CurrentSocialSession { get { return web != null ? biliSocialSession : douyinSocialSession; } }

        internal void UpdateSocialSession(bool bilibili, PlatformAccountStatus status, bool suspended, bool invalidate = false)
        {
            var session = bilibili ? biliSocialSession : douyinSocialSession;
            bool signedOut = status != null && status.Outcome == "signed-out";
            string account = null;
            if (status != null && status.HasConfirmedIdentity)
            {
                if (!bilibili && !string.IsNullOrEmpty(status.Handle))
                    account = "handle:" + status.Handle;
                else if (!string.IsNullOrEmpty(status.Uid))
                    account = "uid:" + status.Uid;
                else if (!bilibili && !string.IsNullOrEmpty(status.Number))
                    account = "number:" + status.Number;
            }
            bool identityChanged = session.Account != account || session.SignedOut != signedOut;
            bool changed = identityChanged || session.Suspended != suspended;
            if (identityChanged || invalidate)
                session.Generation++;
            session.Account = account;
            session.Suspended = suspended;
            session.SignedOut = signedOut;
            if ((changed || invalidate) && (bilibili ? web != null : douyin != null))
                ResetWorkSocial();
        }

        private DraftBinding BindSocialDraft()
        {
            var session = CurrentSocialSession;
            if (session.Suspended || string.IsNullOrEmpty(session.Account))
                return null;
            string work = null;
            if (douyinWork != null)
                work = douyinWork.Url;
            else if (source != null && source.IsWeb)
            {
                if (!source.IsBangumi || source.EpisodeId > 0)
                    work = source.Url;
                else
                {
                    long episode;
                    if (socialRailWork != null && long.TryParse(socialRailWork.PlayingEpisodeId,
                        NumberStyles.None, CultureInfo.InvariantCulture, out episode) && episode > 0)
                        work = new EpisodeSource(episode, 0).Url;
                }
            }
            if (work == null)
                return null;

            string scope = work + "\n" + session.Account;
            if (activeSocialDraft != null && activeSocialDraft.Scope == scope)
                return activeSocialDraft;
            var binding = new DraftBinding
            {
                Scope = scope, Key = Guid.NewGuid().ToString("N"), Session = socialCommandOrder,
                AccountSession = session, Generation = session.Generation
            };
            socialDraftBindings.Add(binding.Key, binding);
            socialDraftBindingOrder.Enqueue(binding.Key);
            if (socialDraftBindingOrder.Count > 64)
                socialDraftBindings.Remove(socialDraftBindingOrder.Dequeue());
            activeSocialDraft = binding;
            return binding;
        }

        private WorkSocialContext CreateSocialContext(string action)
        {
            var context = new WorkSocialContext { Order = ++socialCommandOrder };
            if (action != "comments")
                return context;
            var binding = BindSocialDraft();
            if (binding == null)
                return context;
            context.Binding = binding.Key;
            context.Drafts = new Dictionary<string, string>(StringComparer.Ordinal);
            Dictionary<string, HeldDraft> drafts;
            if (socialDrafts.TryGetValue(binding.Scope, out drafts))
                foreach (var pair in drafts)
                    if (pair.Value.Text.Length != 0)
                        context.Drafts.Add(pair.Key, pair.Value.Text);
            return context;
        }

        private void ReadSocialDraftMessage(string json)
        {
            DraftChange update;
            try { update = new JavaScriptSerializer().Deserialize<DraftChange>(json); }
            catch (ArgumentException) { return; }
            catch (InvalidOperationException) { return; }
            DraftBinding binding;
            if (update == null || update.Binding == null || !socialDraftBindings.TryGetValue(update.Binding, out binding) ||
                binding.Generation != binding.AccountSession.Generation ||
                string.IsNullOrEmpty(update.Target) || update.Target.Length > 80 || update.Revision < 1 ||
                update.Text == null || update.Text.Length > 12000)
                return;
            Dictionary<string, HeldDraft> drafts;
            if (!socialDrafts.TryGetValue(binding.Scope, out drafts))
                socialDrafts.Add(binding.Scope, drafts = new Dictionary<string, HeldDraft>(StringComparer.Ordinal));
            HeldDraft previous;
            drafts.TryGetValue(update.Target, out previous);
            if (update.Sent)
            {
                if (previous != null && previous.Session == binding.Session && previous.Revision == update.Revision &&
                    previous.Text == update.Text)
                    previous.Text = "";
                return;
            }
            if (previous == null || previous.Session < binding.Session ||
                previous.Session == binding.Session && previous.Revision < update.Revision)
                drafts[update.Target] = new HeldDraft { Session = binding.Session, Revision = update.Revision, Text = update.Text };
        }
    }
}

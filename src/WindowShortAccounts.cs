using System;
using System.Linq;

namespace TwinPlay
{
    internal sealed partial class WindowController
    {
        private PlatformAccountStatus shortBiliConfirmed, shortDouyinConfirmed;
        private bool shortBiliSignedIn, shortDouyinSignedIn;

        private bool IsShortSourceEnabled(ShortSource source)
        {
            if (!shortSources.Contains(source))
                return false;
            switch (ShortSourcePreferences.RequiredAccount(source))
            {
                case ShortPlatform.Bilibili: return shortBiliSignedIn;
                case ShortPlatform.Douyin: return shortDouyinSignedIn;
                default: return DouyinFeed.SupportsRotation(ToDouyinChannel(source));
            }
        }

        private ShortSource[] AvailableShortSources()
        {
            return shortRotation.Order(shortSources.Rotation().Where(IsShortSourceEnabled).ToArray());
        }

        private string ShortSourcePrompt()
        {
            var stored = shortSources.Rotation();
            if (stored.Any(source => ShortSourcePreferences.RequiredAccount(source) == ShortPlatform.Bilibili) &&
                bilibiliAccount.Status != null && bilibiliAccount.Status.Outcome == "unavailable" ||
                stored.Any(source => ShortSourcePreferences.RequiredAccount(source) == ShortPlatform.Douyin) &&
                douyinAccount.Status != null && douyinAccount.Status.Outcome == "unavailable")
                return "暂时无法确认已选频道的账号。可在「账号管理」查看。";
            return stored.Any(source => ShortSourcePreferences.RequiredAccount(source).HasValue)
                ? "正在确认已选频道的账号。可在「我的来源」选择其他频道。"
                : "先在「我的来源」选择至少一个可用频道。";
        }

        private void UpdateShortAccounts(PlatformAccountStatus bili, PlatformAccountStatus douyin)
        {
            bool oldBili = shortBiliSignedIn, oldDouyin = shortDouyinSignedIn;
            UpdateShortAccount(ShortPlatform.Bilibili, bili,
                ref shortBiliConfirmed, ref shortBiliSignedIn);
            UpdateShortAccount(ShortPlatform.Douyin, douyin,
                ref shortDouyinConfirmed, ref shortDouyinSignedIn);
            if (oldBili != shortBiliSignedIn || oldDouyin != shortDouyinSignedIn)
                SignalShortSourcesChanged();
            UpdateShortControls();
            ConsiderStartupShortPreload();
            ConsiderShortReservation();
        }

        private void UpdateShortAccount(ShortPlatform platform, PlatformAccountStatus status,
            ref PlatformAccountStatus confirmed, ref bool wasSignedIn)
        {
            bool signedIn = status != null && status.SignedIn;
            bool signedOut = status != null && status.Outcome == "signed-out";
            bool changedAccount = (signedIn || signedOut) && confirmed != null &&
                (confirmed.SignedIn != signedIn || signedIn && DifferentShortAccount(confirmed, status));
            bool confirmedSignOut = signedOut && (confirmed == null || confirmed.SignedIn);
            bool lostAccess = wasSignedIn && !signedIn;
            wasSignedIn = signedIn;
            if (signedIn || signedOut)
                confirmed = status;
            if (confirmedSignOut)
                DisableSignedOutSources(platform, signedOut);
            if (!lostAccess && !changedAccount && !confirmedSignOut)
                return;

            InvalidateShortAccount(platform, forceAll: changedAccount, forgetMisses: changedAccount || signedOut);
        }

        private void ApplyShortAccountSession(bool bilibili, PlatformAccountStatus confirmed)
        {
            var platform = bilibili ? ShortPlatform.Bilibili : ShortPlatform.Douyin;
            if (bilibili)
                ApplyShortAccountSelection(platform, confirmed, ref shortBiliConfirmed, ref shortBiliSignedIn);
            else
                ApplyShortAccountSelection(platform, confirmed, ref shortDouyinConfirmed, ref shortDouyinSignedIn);
            InvalidateShortAccount(platform, forceAll: true, forgetMisses: true);
        }

        private void ApplyShortAccountSelection(ShortPlatform platform, PlatformAccountStatus confirmed,
            ref PlatformAccountStatus previous, ref bool signedIn)
        {
            previous = confirmed;
            signedIn = confirmed.SignedIn;
            DisableSignedOutSources(platform, confirmed.Outcome == "signed-out");
        }

        private void DisableSignedOutSources(ShortPlatform platform, bool signedOut)
        {
            if (signedOut && !shortSources.ClearRestricted(platform))
                ShowFeedback("已退出的账号频道已停用，来源选择无法保存。", true);
        }

        private void InvalidateShortAccount(ShortPlatform platform, bool forceAll, bool forgetMisses)
        {
            shortRotation.Invalidate(source => ShortSourcePreferences.RequiredAccount(source) == platform ||
                forceAll && platform == ShortPlatform.Douyin && source == ShortSource.DouyinFeatured,
                forgetMisses: forgetMisses);
            RefreshShortAnnouncementAfterSourceChange();
            if (platform == ShortPlatform.Bilibili)
                biliFeed.Reset();
            else if (forceAll)
                ClearDouyinFeeds();
            else
                foreach (var entry in douyinFeeds.Where(entry => entry.Key == DouyinChannel.Recommend ||
                    entry.Key == DouyinChannel.Following))
                    entry.Value.InvalidateSession();
            // The first anonymous result can arrive after public Featured has already started preloading.
            if (forceAll)
                player.InvalidateShortPreloadPlatform(platform);

            ConsiderStartupShortPreload();
            SignalShortSourcesChanged();
        }

        private void SignalShortSourcesChanged()
        {
            var flight = shortFlight;
            if (flight != null && flight.SendToken == Guid.Empty)
            {
                var signal = flight.SourcesChanged;
                flight.SourcesChanged = NewShortSignal();
                signal.TrySetResult(true);
            }
        }

        private static bool DifferentShortAccount(PlatformAccountStatus previous, PlatformAccountStatus current)
        {
            if (!string.IsNullOrEmpty(previous.Uid) && !string.IsNullOrEmpty(current.Uid))
                return previous.Uid != current.Uid;
            if (!string.IsNullOrEmpty(previous.IdentityUrl) && !string.IsNullOrEmpty(current.IdentityUrl))
                return previous.IdentityUrl != current.IdentityUrl;
            if (!string.IsNullOrEmpty(previous.Handle) && !string.IsNullOrEmpty(current.Handle))
                return previous.Handle != current.Handle;
            return !string.IsNullOrEmpty(previous.Number) && !string.IsNullOrEmpty(current.Number) &&
                previous.Number != current.Number;
        }

        private void UpdateShortLeader()
        {
            var active = ActiveShort;
            if (active == null || active.Work == null)
            {
                player.SetShortLeader(null);
                return;
            }
            var leader = Array.Find(memberRows, row => row.Id == active.LastManualLeaderId);
            string platform = active.Work.Platform == ShortPlatform.Douyin ? "抖音" : "B 站";
            player.SetShortLeader(leader == null ? platform : "最近带刷：" + leader.Name + " · " + platform);
        }
    }
}

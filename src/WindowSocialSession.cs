namespace TwinPlay
{
    internal sealed partial class WindowController
    {
        private bool biliSocialSessionPending, douyinSocialSessionPending;

        private void SetSocialSessionPending(bool bilibili, bool pending)
        {
            if (bilibili)
                biliSocialSessionPending = pending;
            else
                douyinSocialSessionPending = pending;
            RefreshSocialSessions(bilibiliAccount.Status, douyinAccount.Status);
        }

        private void OnSocialSessionChanged(bool bilibili)
        {
            player.UpdateSocialSession(bilibili, bilibili ? bilibiliAccount.Status : douyinAccount.Status,
                bilibili ? biliSocialSessionPending : douyinSocialSessionPending, invalidate: true);
        }

        private void RefreshSocialSessions(PlatformAccountStatus bili, PlatformAccountStatus douyin)
        {
            player.UpdateSocialSession(true, bili, biliSocialSessionPending);
            player.UpdateSocialSession(false, douyin, douyinSocialSessionPending);
        }
    }
}

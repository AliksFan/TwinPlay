namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        public void RefreshPlatformSession(bool bilibili)
        {
            ClearShortArtwork(bilibili ? ShortPlatform.Bilibili : ShortPlatform.Douyin);
            if (bilibili)
            {
                if (web != null && source != null && source.IsWeb)
                {
                    shortForegroundPresented = false;
                    OpenWeb(source);
                }
            }
            else if (douyin != null && douyinWork != null)
            {
                shortForegroundPresented = false;
                ReopenCurrentShort();
            }
        }
    }
}

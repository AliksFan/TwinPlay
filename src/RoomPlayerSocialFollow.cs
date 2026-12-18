using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private Border socialFollowConfirmation;
        private TextBlock socialFollowQuestion;
        private string pendingUnfollowAuthor;
        private long followRevision;
        private bool? pendingFollowState;
        private string pendingFollowAuthor;
        private double followDeadline;

        private bool SocialFollowConfirmationOpen
        {
            get { return socialFollowConfirmation != null && socialFollowConfirmation.Visibility == Visibility.Visible; }
        }

        private void AttachFollowConfirmation()
        {
            var content = new StackPanel();
            socialFollowQuestion = new TextBlock { Foreground = Brushes.White, FontSize = 14, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4, 2, 4, 12) };
            var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            content.Children.Add(socialFollowQuestion);
            content.Children.Add(buttons);
            var cancel = FollowDialogButton(buttons, "KeepWorkFollow", "保持关注", CancelSocialFollow);
            cancel.IsDefault = true;
            FollowDialogButton(buttons, "ConfirmWorkUnfollow", "确认取消关注", ConfirmSocialUnfollow);
            FollowDialogButton(buttons, "CloseWorkUnfollow", "关闭", CancelSocialFollow);

            socialFollowConfirmation = new Border { Child = content, Background = SocialGlass, BorderBrush = SocialBrush(70, 70, 72),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(12),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, SocialTop, SocialRailRight + SocialRailWidth + 5, SocialBottom),
                MaxWidth = 315, Visibility = Visibility.Collapsed };
            AutomationProperties.SetAutomationId(socialFollowConfirmation, "WorkUnfollow");
            AutomationProperties.SetName(socialFollowConfirmation, "取消关注");
            Panel.SetZIndex(socialFollowConfirmation, 6);
            chrome.Children.Add(socialFollowConfirmation);
        }

        private Button FollowDialogButton(Panel row, string id, string label, Action action)
        {
            var button = new Button { Content = label, Style = (Style)mainWindow.FindResource("CinemaButton"),
                Focusable = false, IsTabStop = false };
            AutomationProperties.SetAutomationId(button, id);
            button.Click += delegate { action(); };
            row.Children.Add(button);
            return button;
        }

        private void CancelSocialFollow()
        {
            pendingUnfollowAuthor = null;
            if (socialFollowConfirmation != null)
                socialFollowConfirmation.Visibility = Visibility.Collapsed;
        }

        private void ResetSocialFollow()
        {
            CancelSocialFollow();
            followRevision++;
            pendingFollowState = null;
            pendingFollowAuthor = null;
        }

        private void UseSocialFollow()
        {
            CloseSocialExtras();
            if (pendingFollowState.HasValue)
                return;
            if (!CanUseSocialAccount())
                return;
            var work = socialRailWork;
            if (work == null || !work.Following.HasValue || string.IsNullOrWhiteSpace(work.AuthorId))
            {
                ShowSocialFeedback("关注暂不可用。");
                return;
            }
            if (!work.Following.Value)
            {
                ChangeSocialFollow(work.AuthorId, true);
                return;
            }
            DismissPanels();
            pendingUnfollowAuthor = work.AuthorId;
            socialFollowQuestion.Text = "要在 " + (web != null ? "B 站" : "抖音") + " 取消关注 " +
                (string.IsNullOrWhiteSpace(work.AuthorName) ? "这位作者" : "@" + work.AuthorName.TrimStart('@')) + " 吗？";
            socialFollowConfirmation.Visibility = Visibility.Visible;
        }

        private void ConfirmSocialUnfollow()
        {
            var author = pendingUnfollowAuthor;
            CancelSocialFollow();
            if (author != null && CanUseSocialAccount() && socialRailWork != null && socialRailWork.AuthorId == author &&
                socialRailWork.Following == true)
                ChangeSocialFollow(author, false);
        }

        private async void ChangeSocialFollow(string author, bool follow)
        {
            long revision = ++followRevision;
            pendingFollowState = follow;
            pendingFollowAuthor = author;
            followDeadline = double.PositiveInfinity;
            var result = await WorkSocialAsync(follow ? "follow" : "unfollow", author);
            if (revision != followRevision)
                return;
            if (result != null && result.Outcome == "requested")
            {
                followDeadline = PlaybackState.Now + 6;
                nextSocialRead = 0;
                return;
            }
            pendingFollowState = null;
            pendingFollowAuthor = null;
            if (result != null && result.Outcome == "signed-out")
                ShowSocialLoginRequired();
            else
                ShowSocialFeedback((follow ? "关注" : "取消关注") + "暂不可用。");
            nextSocialRead = 0;
        }

        private void CheckSocialFollow(WorkSocialState result)
        {
            if (SocialFollowConfirmationOpen && (result == null || result.AuthorId != pendingUnfollowAuthor ||
                result.Following != true))
                CancelSocialFollow();
            if (!pendingFollowState.HasValue || double.IsInfinity(followDeadline))
                return;
            if (result != null && result.AuthorId == pendingFollowAuthor && result.Following == pendingFollowState)
            {
                pendingFollowState = null;
                pendingFollowAuthor = null;
            }
            else if (PlaybackState.Now >= followDeadline)
            {
                pendingFollowState = null;
                pendingFollowAuthor = null;
                ShowSocialFeedback("平台暂未确认关注状态。");
            }
        }

        private bool CanUseSocialAccount()
        {
            if (CurrentSocialSession.Suspended)
            {
                ShowSocialFeedback("平台会话正在确认，互动暂不可用。");
                return false;
            }
            if (CurrentSocialSession.SignedOut)
            {
                ShowSocialLoginRequired();
                return false;
            }
            if (string.IsNullOrEmpty(CurrentSocialSession.Account))
            {
                ShowSocialFeedback("平台账号尚未确认，互动暂不可用。");
                return false;
            }
            return true;
        }

        private void ShowSocialLoginRequired()
        {
            HintAccountLogin(web != null ? "B 站" : "抖音");
            ShowSocialFeedback("未登录，请在右上角「账号管理」登录。");
        }
    }
}

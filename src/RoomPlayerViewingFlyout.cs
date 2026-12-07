using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace TwinPlay
{
    internal sealed partial class RoomPlayer
    {
        private Button viewingFlyoutAnchor;
        private Border ViewingFlyout { get { return Find<Border>("ViewingFlyout"); } }

        public StackPanel CreateViewingFlyout(string name, string closeId, bool showTitle = false)
        {
            var panel = new StackPanel { Margin = new Thickness(12, 6, 10, 10) };
            AutomationProperties.SetName(panel, name);
            var close = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Right, Style = (Style)mainWindow.FindResource("CinemaButton"),
                Content = new Path
                {
                    Data = Geometry.Parse("M2,2 L12,12 M12,2 L2,12"), Width = 14, Height = 14,
                    Stroke = mainWindow.Foreground, StrokeThickness = 1.5
                },
                ToolTip = "关闭" + name
            };
            AutomationProperties.SetName(close, "关闭" + name);
            AutomationProperties.SetAutomationId(close, closeId);
            close.Click += delegate { CloseViewingFlyout(restoreFocus: true); };
            var header = new DockPanel { LastChildFill = showTitle };
            DockPanel.SetDock(close, Dock.Right);
            header.Children.Add(close);
            if (showTitle)
            {
                var title = new TextBlock
                {
                    Text = name, FontSize = 17, FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                };
                AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
                header.Children.Add(title);
            }
            panel.Children.Add(header);
            return panel;
        }

        public bool ToggleViewingFlyout(StackPanel panel, Button anchor)
        {
            if (viewingFlyoutAnchor == anchor)
            {
                CloseViewingFlyout(restoreFocus: true);
                return false;
            }
            DismissPanels();
            ShowPlaybackControls();
            viewingFlyoutAnchor = anchor;
            Find<ContentControl>("ViewingFlyoutContent").Content = panel;
            AutomationProperties.SetName(ViewingFlyout, AutomationProperties.GetName(panel));
            ViewingFlyout.Visibility = Visibility.Visible;
            panel.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
            return true;
        }

        public void CloseViewingFlyout(Button anchor = null, bool restoreFocus = false)
        {
            if (viewingFlyoutAnchor == null || anchor != null && viewingFlyoutAnchor != anchor)
                return;
            var previous = viewingFlyoutAnchor;
            viewingFlyoutAnchor = null;
            ViewingFlyout.Visibility = Visibility.Collapsed;
            Find<ContentControl>("ViewingFlyoutContent").Content = null;
            if (restoreFocus && previous.IsVisible)
                previous.Focus();
        }
    }
}

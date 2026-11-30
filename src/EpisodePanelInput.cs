using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace TwinPlay
{
    internal sealed partial class EpisodePanel
    {
        private Canvas gestureOverlay;
        private Border selectionBox;
        private Border insertionMarker;
        private ContextMenu episodeMenu;
        private MenuItem moveUp;
        private MenuItem moveDown;
        private MenuItem clearEpisodes;
        private MenuItem insertGap;
        private MenuItem replaceEpisode;
        private MenuItem switchEpisode;
        private PointerGesture gesture;
        private ScrollViewer listScroll;
        private ScrollContentPresenter viewport;
        private VirtualizingStackPanel rowsPanel;
        private DispatcherTimer scrollDrag;

        private sealed class PointerGesture
        {
            public MouseButton Button;
            public Point Origin;
            public int Index;
            public int[] InitialSelection;
            public ModifierKeys Modifiers;
            public bool Moved;
            public int Insertion = -1;
        }

        private void AttachEpisodeInput()
        {
            gestureOverlay = Find<Canvas>("EpisodeGestureOverlay");
            selectionBox = Find<Border>("EpisodeSelectionBox");
            insertionMarker = Find<Border>("EpisodeInsertionMarker");

            episodeMenu = new ContextMenu
            {
                PlacementTarget = list, FontSize = 13, Foreground = list.Foreground,
                Background = (Brush)window.FindResource("Panel"),
                BorderBrush = (Brush)window.FindResource("Line")
            };
            AutomationProperties.SetName(episodeMenu, "分集操作");
            moveUp = EpisodeCommand("MoveEpisodeUp", "上移", selected => MoveSelected(selected, selected[0] - 1));
            moveDown = EpisodeCommand("MoveEpisodeDown", "下移", selected => MoveSelected(selected, selected.Last() + 2));
            clearEpisodes = EpisodeCommand("ClearEpisode", "设为空位", ClearSelected);
            clearEpisodes.InputGestureText = "Del";
            insertGap = EpisodeCommand("AddEpisodeGap", "添加空位", InsertGap);
            replaceEpisode = new MenuItem { Header = "补选 / 换片" };
            AutomationProperties.SetAutomationId(replaceEpisode, "ReplaceEpisode");
            replaceEpisode.Items.Add(EpisodeCommand("ReplaceEpisodeLocal", "本地视频", selected => ChooseVideos(selected[0] + 1)));
            replaceEpisode.Items.Add(EpisodeCommand("ReplaceEpisodeBilibili", "B 站视频",
                selected => ChooseBilibili(selected[0] + 1, replaceOnly: true)));
            switchEpisode = EpisodeCommand("SwitchEpisode", "", SwitchSelected);
            foreach (var item in new[] { moveUp, moveDown, clearEpisodes, insertGap, replaceEpisode, switchEpisode })
                episodeMenu.Items.Add(item);
            episodeMenu.Opened += delegate { UpdateEpisodeMenu(); };
            list.SelectionChanged += delegate { UpdateEpisodeMenu(); };
            list.PreviewMouseDown += EpisodeMouseDown;
            list.PreviewMouseUp += EpisodeMouseUp;
            list.PreviewMouseMove += EpisodeMouseMove;
            list.LostMouseCapture += delegate
            {
                if (!list.IsMouseCaptured)
                    EndEpisodeGesture();
            };
            list.IsVisibleChanged += delegate
            {
                if (!list.IsVisible)
                {
                    EndEpisodeGesture();
                    episodeMenu.IsOpen = false;
                }
            };
            list.PreviewKeyDown += EpisodeKeyDown;

            scrollDrag = new DispatcherTimer(DispatcherPriority.Input, list.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(45)
            };
            scrollDrag.Tick += ScrollEpisodeDrag;
        }

        private MenuItem EpisodeCommand(string id, string header, Action<int[]> command)
        {
            var item = new MenuItem { Header = header };
            AutomationProperties.SetAutomationId(item, id);
            item.Click += delegate(object sender, RoutedEventArgs args)
            {
                if (args.Source != item)
                    return;
                var selected = SelectedIndices();
                if (CanExecuteEpisodeCommand(item, selected))
                    command(selected);
            };
            return item;
        }

        private bool CanExecuteEpisodeCommand(MenuItem item, int[] selected)
        {
            if (item == clearEpisodes)
                return CanClear(selected);
            if (item == insertGap)
                return CanInsert(selected);
            if (item == switchEpisode)
                return CanSwitch(selected);
            if (item == moveUp)
                return selected.Length > 0 && selected[0] > 0;
            if (item == moveDown)
                return selected.Length > 0 && selected.Last() + 1 < list.Items.Count;
            return selected.Length == 1;
        }

        private void UpdateEpisodeMenu()
        {
            if (!episodeMenu.IsOpen)
                return;
            var selected = SelectedIndices();
            switchEpisode.Header = inRoom ? "全房切集" : "切换分集";
            foreach (MenuItem item in episodeMenu.Items)
                item.IsEnabled = CanExecuteEpisodeCommand(item, selected);
        }

        private void EpisodeKeyDown(object sender, KeyEventArgs args)
        {
            if (args.Key == Key.Delete && list.IsKeyboardFocusWithin)
            {
                EndEpisodeGesture();
                ClearSelected(SelectedIndices());
                args.Handled = true;
            }
            else if (args.Key == Key.Apps || (args.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift))
            {
                var row = RowIndex(Keyboard.FocusedElement as DependencyObject);
                if (list.SelectedItems.Count == 0 && row >= 0)
                    SelectIndices(new[] { row });
                var anchor = row >= 0 ? list.ItemContainerGenerator.ContainerFromIndex(row) as UIElement : null;
                OpenEpisodeMenu(PlacementMode.Bottom, anchor ?? list);
                args.Handled = true;
            }
        }

        private void OpenEpisodeMenu(PlacementMode placement, UIElement target)
        {
            if (list.SelectedItems.Count == 0)
                return;
            episodeMenu.Placement = placement;
            episodeMenu.PlacementTarget = target;
            episodeMenu.IsOpen = true;
        }

        private int RowIndex(DependencyObject element)
        {
            var container = element == null ? null : ItemsControl.ContainerFromElement(list, element) as ListBoxItem;
            return container == null ? -1 : list.ItemContainerGenerator.IndexFromContainer(container);
        }

        private static T VisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                var match = child as T ?? VisualChild<T>(child);
                if (match != null)
                    return match;
            }
            return null;
        }

        private bool ReadViewport()
        {
            if (rowsPanel != null)
                return true;
            listScroll = VisualChild<ScrollViewer>(list);
            if (listScroll == null)
                return false;
            viewport = VisualChild<ScrollContentPresenter>(listScroll);
            rowsPanel = viewport == null ? null : VisualChild<VirtualizingStackPanel>(viewport);
            return rowsPanel != null;
        }

        private void EpisodeMouseDown(object sender, MouseButtonEventArgs args)
        {
            MouseButton button = args.ChangedButton;
            if (gesture != null || (button != MouseButton.Left && button != MouseButton.Right) || !ReadViewport())
                return;

            int index = RowIndex(args.OriginalSource as DependencyObject);
            Point point = args.GetPosition(viewport);
            if ((button == MouseButton.Left && index < 0) || !new Rect(viewport.RenderSize).Contains(point))
                return;

            episodeMenu.IsOpen = false;
            var container = index >= 0 ? list.ItemContainerGenerator.ContainerFromIndex(index) as ListBoxItem : null;
            if (container != null)
                container.Focus();
            else
                list.Focus();
            var selected = SelectedIndices();
            var modifiers = Keyboard.Modifiers;
            if (!list.CaptureMouse())
                return;

            gesture = new PointerGesture
            {
                Button = button, Origin = point, Index = index, InitialSelection = selected, Modifiers = modifiers
            };
            if (button == MouseButton.Left)
            {
                if (modifiers.HasFlag(ModifierKeys.Shift))
                    SelectIndices(selected.Concat(new[] { index }));
                else if (modifiers.HasFlag(ModifierKeys.Control))
                    SelectIndices(selected.Contains(index) ? selected.Where(item => item != index) : selected.Concat(new[] { index }));
                else if (!selected.Contains(index))
                    SelectIndices(new[] { index });
            }
            args.Handled = true;
        }

        private void EpisodeMouseMove(object sender, MouseEventArgs args)
        {
            if (gesture == null)
                return;
            UpdateEpisodeGesture(args.GetPosition(viewport));
            args.Handled = true;
        }

        private void UpdateEpisodeGesture(Point point)
        {
            if (!gesture.Moved)
            {
                if (Math.Abs(point.X - gesture.Origin.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(point.Y - gesture.Origin.Y) < SystemParameters.MinimumVerticalDragDistance)
                    return;
                gesture.Moved = true;
                if (gesture.Button == MouseButton.Left)
                {
                    // A drag that starts on a previously unselected row always moves that row alone.
                    SelectIndices(gesture.InitialSelection.Contains(gesture.Index) ?
                        gesture.InitialSelection : new[] { gesture.Index });
                    scrollDrag.Start();
                }
            }

            if (gesture.Button == MouseButton.Right)
                UpdateSelectionBox(point);
            else
                UpdateInsertionMarker(point);
        }

        private Rect RowBounds(UIElement row)
        {
            return row.TransformToAncestor(viewport).TransformBounds(new Rect(row.RenderSize));
        }

        private void UpdateSelectionBox(Point point)
        {
            point.X = Math.Max(0, Math.Min(point.X, viewport.ActualWidth));
            point.Y = Math.Max(0, Math.Min(point.Y, viewport.ActualHeight));
            var box = new Rect(gesture.Origin, point);
            var bounds = new Rect(box.X, box.Y, Math.Max(1, box.Width), Math.Max(1, box.Height));
            bounds.Intersect(new Rect(viewport.RenderSize));
            SetGestureOverlay(selectionBox, bounds);
            var selected = rowsPanel.Children.Cast<UIElement>().Where(row => RowBounds(row).IntersectsWith(bounds))
                .Select(row => list.ItemContainerGenerator.IndexFromContainer(row));
            if (gesture.Modifiers.HasFlag(ModifierKeys.Shift))
                selected = gesture.InitialSelection.Concat(selected);
            SelectIndices(selected);
        }

        private void UpdateInsertionMarker(Point point)
        {
            var visible = new Rect(viewport.RenderSize);
            var index = -1;
            double line = 0;
            foreach (UIElement row in rowsPanel.Children)
            {
                var bounds = RowBounds(row);
                if (!bounds.IntersectsWith(visible))
                    continue;
                var rowIndex = list.ItemContainerGenerator.IndexFromContainer(row);
                if (rowIndex < 0)
                    continue;
                if (point.Y < bounds.Top + bounds.Height / 2)
                {
                    index = rowIndex;
                    line = bounds.Top;
                    break;
                }
                index = rowIndex + 1;
                line = bounds.Bottom;
            }
            if (index < 0)
                return;
            gesture.Insertion = index;
            line = Math.Max(0, Math.Min(line - 1, visible.Height - 2));
            SetGestureOverlay(insertionMarker, new Rect(0, line, visible.Width, 2));
        }

        private void SetGestureOverlay(Border marker, Rect bounds)
        {
            Point at = viewport.TranslatePoint(bounds.Location, gestureOverlay);
            Canvas.SetLeft(marker, at.X);
            Canvas.SetTop(marker, at.Y);
            marker.Width = bounds.Width;
            marker.Height = bounds.Height;
            marker.Visibility = Visibility.Visible;
        }

        private void ScrollEpisodeDrag(object sender, EventArgs args)
        {
            const int edge = 16;
            var point = Mouse.GetPosition(viewport);
            if (point.X < 0 || point.X > viewport.ActualWidth || point.Y < -edge || point.Y > viewport.ActualHeight + edge)
                return;
            int direction = point.Y < edge ? -1 : point.Y > viewport.ActualHeight - edge ? 1 : 0;
            if (direction == 0 || (direction < 0 ? listScroll.VerticalOffset <= 0 :
                listScroll.VerticalOffset >= listScroll.ScrollableHeight))
                return;
            listScroll.ScrollToVerticalOffset(listScroll.VerticalOffset + direction * 18);
            list.UpdateLayout();
            if (gesture != null)
                UpdateInsertionMarker(point);
        }

        private void EpisodeMouseUp(object sender, MouseButtonEventArgs args)
        {
            if (gesture == null || args.ChangedButton != gesture.Button)
                return;
            args.Handled = true;
            UpdateEpisodeGesture(args.GetPosition(viewport));
            var completed = gesture;
            EndEpisodeGesture();
            if (completed.Button == MouseButton.Right && !completed.Moved)
            {
                if (completed.Index >= 0 && !SelectedIndices().Contains(completed.Index))
                {
                    SelectIndices(completed.Modifiers.HasFlag(ModifierKeys.Shift)
                        ? completed.InitialSelection.Concat(new[] { completed.Index })
                        : new[] { completed.Index });
                }
                OpenEpisodeMenu(PlacementMode.MousePoint, list);
            }
            else if (completed.Button == MouseButton.Left)
            {
                if (completed.Moved && completed.Insertion >= 0)
                    MoveSelected(SelectedIndices(), completed.Insertion);
                else if (!completed.Moved && (completed.Modifiers & (ModifierKeys.Shift | ModifierKeys.Control)) == 0)
                    SelectIndices(new[] { completed.Index });
            }
        }

        private void EndEpisodeGesture()
        {
            bool refreshExtent = gesture != null && list.Items.Count != RowCount;
            gesture = null;
            if (scrollDrag != null)
                scrollDrag.Stop();
            selectionBox.Visibility = Visibility.Collapsed;
            insertionMarker.Visibility = Visibility.Collapsed;
            if (list.IsMouseCaptured)
                list.ReleaseMouseCapture();
            if (refreshExtent)
                list.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    if (gesture == null && list.Items.Count != RowCount)
                        RefreshRows(SelectedIndices());
                }));
        }
    }
}

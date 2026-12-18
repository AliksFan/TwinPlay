using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Microsoft.Web.WebView2.Wpf;

namespace TwinPlay
{
    internal static class ViewerFocus
    {
        private static readonly DependencyProperty SurfaceProperty = DependencyProperty.RegisterAttached(
            "Surface", typeof(FrameworkElement), typeof(ViewerFocus));

        // Editors whose surrounding controls are part of the same editing operation.
        private static readonly DependencyProperty EditorAreaProperty = DependencyProperty.RegisterAttached(
            "EditorArea", typeof(FrameworkElement), typeof(ViewerFocus));
        private static readonly DependencyProperty ModalNavigationProperty = DependencyProperty.RegisterAttached(
            "ModalNavigation", typeof(bool), typeof(ViewerFocus), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));
        private static readonly DependencyProperty PlayerKeysProperty = DependencyProperty.RegisterAttached(
            "PlayerKeys", typeof(KeyEventHandler), typeof(ViewerFocus));

        public static void Install()
        {
            EventManager.RegisterClassHandler(typeof(UIElement), Keyboard.PreviewGotKeyboardFocusEvent,
                new KeyboardFocusChangedEventHandler(RejectControlFocus), true);
            EventManager.RegisterClassHandler(typeof(FrameworkContentElement), Keyboard.PreviewGotKeyboardFocusEvent,
                new KeyboardFocusChangedEventHandler(RejectContentFocus), true);
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
                new RoutedEventHandler(InitializeWindow));
            EventManager.RegisterClassHandler(typeof(Window), Mouse.PreviewMouseDownEvent,
                new MouseButtonEventHandler(OnPointerDown), true);
            EventManager.RegisterClassHandler(typeof(Window), Keyboard.KeyDownEvent,
                new KeyEventHandler(FinishEditing));
            EventManager.RegisterClassHandler(typeof(ContextMenu), Keyboard.KeyDownEvent,
                new KeyEventHandler(BlockMenuTab));
        }

        private static void RejectControlFocus(object sender, KeyboardFocusChangedEventArgs args)
        {
            var element = sender as FrameworkElement;
            if (sender != args.NewFocus)
                return;
            if (IsEditor(element) || element != null && (bool)element.GetValue(ModalNavigationProperty) || element is Window || element is ContextMenu || element is IWebView2 ||
                element != null && ReferenceEquals(element.GetValue(SurfaceProperty), element))
                return;
            args.Handled = true;
        }

        private static void RejectContentFocus(object sender, KeyboardFocusChangedEventArgs args)
        {
            if (sender == args.NewFocus)
                args.Handled = true;
        }

        public static void SetSurface(Window window, FrameworkElement surface)
        {
            surface.SetValue(SurfaceProperty, surface);
            window.SetValue(SurfaceProperty, surface);
        }

        public static void SetEditorArea(FrameworkElement editor, FrameworkElement area)
        {
            editor.SetValue(EditorAreaProperty, area);
        }

        public static void EnableModalNavigation(Window dialog)
        {
            dialog.SetValue(ModalNavigationProperty, true);
        }

        public static void SetPlayerKeyHandler(Window window, KeyEventHandler handler)
        {
            window.SetValue(PlayerKeysProperty, handler);
        }

        public static bool IsEditor(DependencyObject element)
        {
            return element is TextBoxBase || element is PasswordBox;
        }

        private static FrameworkElement Surface(Window window)
        {
            return (FrameworkElement)window.GetValue(SurfaceProperty) ?? window;
        }

        private static void InitializeWindow(object sender, RoutedEventArgs args)
        {
            var window = (Window)sender;
            if ((bool)window.GetValue(ModalNavigationProperty))
            {
                KeyboardNavigation.SetTabNavigation(window, KeyboardNavigationMode.Cycle);
                return;
            }
            KeyboardNavigation.SetTabNavigation(window, KeyboardNavigationMode.None);
            KeyboardNavigation.SetControlTabNavigation(window, KeyboardNavigationMode.None);
            if (window.Content is DependencyObject)
                KeyboardNavigation.SetDirectionalNavigation((DependencyObject)window.Content, KeyboardNavigationMode.None);
            if (FocusManager.GetFocusedElement(window) == null)
                FocusManager.SetFocusedElement(window, Surface(window));
        }

        public static void ReturnToSurface(DependencyObject from)
        {
            var window = from as Window ?? Window.GetWindow(from);
            if (window != null && (window.IsActive || window.IsKeyboardFocusWithin))
            {
                var surface = Surface(window);
                FocusManager.SetFocusedElement(window, surface);
                Keyboard.Focus(surface);
            }
        }

        private static void OnPointerDown(object sender, MouseButtonEventArgs args)
        {
            var window = (Window)sender;
            if ((bool)window.GetValue(ModalNavigationProperty))
                return;
            var current = Keyboard.FocusedElement as DependencyObject;
            var target = args.OriginalSource as DependencyObject;
            if (IsEditor(current))
            {
                var area = current.GetValue(EditorAreaProperty) as DependencyObject ?? current;
                if (!Within(target, area))
                    ReturnToSurface(window);
            }
            else if (window.IsActive && (current == null || !Within(current, window)))
                ReturnToSurface(window);
        }

        private static void FinishEditing(object sender, KeyEventArgs args)
        {
            var window = (Window)sender;
            if ((bool)window.GetValue(ModalNavigationProperty))
                return;
            bool editing = IsEditor(args.OriginalSource as DependencyObject);
            if (args.Key == Key.Tab || args.Key == Key.Escape && editing)
            {
                if (editing)
                    ReturnToSurface(window);
                args.Handled = true;
                return;
            }
            if (editing || args.Key == Key.Escape || args.Key == Key.Enter || Surface(window) != window)
                return;
            // Owned dialogs get their own editing and dialog keys first.
            for (var owner = window.Owner; owner != null; owner = owner.Owner)
            {
                var playerKeys = (KeyEventHandler)owner.GetValue(PlayerKeysProperty);
                if (playerKeys == null)
                    continue;
                playerKeys(window, args);
                break;
            }
        }

        private static void BlockMenuTab(object sender, KeyEventArgs args)
        {
            if (args.Key == Key.Tab)
                args.Handled = true;
        }

        public static bool Within(DependencyObject target, DependencyObject ancestor)
        {
            while (target != null)
            {
                if (target == ancestor)
                    return true;
                var content = target as FrameworkContentElement;
                target = content != null ? content.Parent :
                    target is Visual || target is Visual3D ? VisualTreeHelper.GetParent(target) : null;
            }
            return false;
        }
    }
}

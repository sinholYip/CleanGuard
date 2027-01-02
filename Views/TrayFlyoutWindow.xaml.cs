using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using CleanGuard.Core;

namespace CleanGuard.Views
{
    public partial class TrayFlyoutWindow : Window
    {
        public Action OpenMainAction { get; set; }
        public Action StartPickerAction { get; set; }
        public Action<int> NavigateTabAction { get; set; }
        public Action<bool> AutoBlockChangedAction { get; set; }
        public Action<bool> AutoStartChangedAction { get; set; }
        public Action QuickClearProxyAction { get; set; }
        public Action ExitAppAction { get; set; }

        private int _anchorPxX;
        private int _anchorPxY;
        private bool _hasAnchor;
        private bool _closing;

        public TrayFlyoutWindow()
        {
            InitializeComponent();
            SourceInitialized += TrayFlyoutWindow_SourceInitialized;
            Loaded += TrayFlyoutWindow_Loaded;
            Deactivated += TrayFlyoutWindow_Deactivated;
        }

        public void SyncStates(bool autoBlock, bool autoStart)
        {
            if (ToggleAutoBlock != null) ToggleAutoBlock.IsChecked = autoBlock;
            if (ToggleAutoStart != null) ToggleAutoStart.IsChecked = autoStart;
        }

        public void SetAnchorPhysicalPoint(int pxX, int pxY)
        {
            _anchorPxX = pxX;
            _anchorPxY = pxY;
            _hasAnchor = true;
            Left = -32000;
            Top = -32000;
        }

        private void TrayFlyoutWindow_SourceInitialized(object sender, EventArgs e)
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            byte r = 0xDC, g = 0xDC, b = 0xDC;
            if (ThemeManager.IsHighContrastActive)
            {
                Color hc = SystemColors.WindowTextColor;
                r = hc.R; g = hc.G; b = hc.B;
            }
            else if (ThemeManager.IsEffectiveDark)
            {
                r = 0x42; g = 0x42; b = 0x42;
            }
            NativeMethods.ApplyPopupCornerAndBorder(hwnd, r, g, b);
        }

        private void TrayFlyoutWindow_Loaded(object sender, RoutedEventArgs e)
        {
            UpdateLayout();
            PositionNearAnchor();
        }

        private void PositionNearAnchor()
        {
            if (!_hasAnchor) return;
            try
            {
                PresentationSource ps = PresentationSource.FromVisual(this);
                double scaleX = 1.0, scaleY = 1.0;
                if (ps != null && ps.CompositionTarget != null)
                {
                    scaleX = ps.CompositionTarget.TransformToDevice.M11;
                    scaleY = ps.CompositionTarget.TransformToDevice.M22;
                }
                if (scaleX <= 0.1) scaleX = 1.0;
                if (scaleY <= 0.1) scaleY = 1.0;

                System.Windows.Forms.Screen scr = System.Windows.Forms.Screen.FromPoint(
                    new System.Drawing.Point(_anchorPxX, _anchorPxY));
                System.Drawing.Rectangle waPx = scr.WorkingArea;

                double waLeft = waPx.Left / scaleX;
                double waTop = waPx.Top / scaleY;
                double waRight = waPx.Right / scaleX;
                double waBottom = waPx.Bottom / scaleY;

                double ax = _anchorPxX / scaleX;
                double ay = _anchorPxY / scaleY;

                double w = ActualWidth > 10 ? ActualWidth : Width;
                double h = ActualHeight > 10 ? ActualHeight : 380;

                double targetX = ax - w / 2.0;
                double targetY = ay - h - 8.0;
                if (targetY < waTop + 8.0)
                    targetY = ay + 8.0;

                targetX = Math.Max(waLeft + 8.0, Math.Min(waRight - w - 8.0, targetX));
                targetY = Math.Max(waTop + 8.0, Math.Min(waBottom - h - 8.0, targetY));

                Left = targetX;
                Top = targetY;
            }
            catch { }
        }

        private void TrayFlyoutWindow_Deactivated(object sender, EventArgs e)
        {
            SafeClose();
        }

        private void SafeClose()
        {
            if (_closing) return;
            _closing = true;
            try { Close(); } catch { }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                SafeClose();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Down || e.Key == Key.Up)
            {
                List<UIElement> focusables = new List<UIElement>();
                foreach (UIElement child in MenuStack.Children)
                {
                    if (child.Focusable && child.Visibility == Visibility.Visible)
                        focusables.Add(child);
                }
                if (focusables.Count > 0)
                {
                    int idx = focusables.FindIndex(delegate(UIElement el) { return el.IsKeyboardFocusWithin; });
                    int next = (idx < 0)
                        ? 0
                        : (e.Key == Key.Down ? (idx + 1) % focusables.Count : (idx + focusables.Count - 1) % focusables.Count);
                    focusables[next].Focus();
                    e.Handled = true;
                }
            }
        }

        private void BtnOpenMain_Click(object sender, RoutedEventArgs e)
        {
            SafeClose();
            if (OpenMainAction != null) OpenMainAction();
        }

        private void BtnStartPicker_Click(object sender, RoutedEventArgs e)
        {
            SafeClose();
            if (StartPickerAction != null) StartPickerAction();
        }

        private void ToggleAutoBlock_Click(object sender, RoutedEventArgs e)
        {
            bool next = ToggleAutoBlock.IsChecked == true;
            SafeClose();
            if (AutoBlockChangedAction != null) AutoBlockChangedAction(next);
        }

        private void BtnNavTab_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            int tab = 0;
            if (btn != null && btn.Tag != null) int.TryParse(btn.Tag.ToString(), out tab);
            SafeClose();
            if (NavigateTabAction != null) NavigateTabAction(tab);
        }

        private void BtnQuickClearProxy_Click(object sender, RoutedEventArgs e)
        {
            SafeClose();
            if (QuickClearProxyAction != null) QuickClearProxyAction();
        }

        private void ToggleAutoStart_Click(object sender, RoutedEventArgs e)
        {
            bool next = ToggleAutoStart.IsChecked == true;
            SafeClose();
            if (AutoStartChangedAction != null) AutoStartChangedAction(next);
        }

        private void BtnExitApp_Click(object sender, RoutedEventArgs e)
        {
            SafeClose();
            if (ExitAppAction != null) ExitAppAction();
        }
    }
}

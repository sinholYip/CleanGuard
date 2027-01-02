using System;
using System.Windows.Forms;
using CleanGuard.Core;
using CleanGuard.Views;

namespace CleanGuard.Services
{
    public class TrayService : IDisposable
    {
        private NotifyIcon _notifyIcon;
        private TrayFlyoutWindow _activeFlyout;
        private Action _pendingBalloonClickAction;

        public static bool SuppressNotifications { get; set; }

        public event Action<int> OnNavigateTab;
        public event Action OnOpenMain;
        public event Action OnStartPicker;
        public event Action<bool> OnAutoBlockChanged;
        public event Action<bool> OnAutoStartChanged;
        public event Action OnQuickClearProxy;
        public event Action OnExitApp;

        public void Initialize()
        {
            _notifyIcon = new NotifyIcon();
            _notifyIcon.Icon = IconHelper.GetBrandIcon();
            _notifyIcon.Text = "DAFT CLEAN - 弹窗拦截与系统维护守护中";
            _notifyIcon.Visible = true;
            _notifyIcon.DoubleClick += delegate { if (OnOpenMain != null) OnOpenMain(); };
            _notifyIcon.MouseUp += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Right)
                {
                    NativeMethods.POINT pt;
                    if (!NativeMethods.GetCursorPos(out pt))
                    {
                        System.Drawing.Point fpt = Control.MousePosition;
                        pt = new NativeMethods.POINT { X = fpt.X, Y = fpt.Y };
                    }
                    ShowWpfTrayFlyout(pt.X, pt.Y);
                }
            };
            _notifyIcon.BalloonTipClicked += delegate
            {
                Action act = _pendingBalloonClickAction;
                _pendingBalloonClickAction = null;
                if (act != null)
                {
                    try { act(); } catch { }
                }
            };
        }

        private void ShowWpfTrayFlyout(int pxX, int pxY)
        {
            System.Windows.Application app = System.Windows.Application.Current;
            if (app == null) return;

            app.Dispatcher.BeginInvoke(new Action(delegate()
            {
                try
                {
                    CloseActiveFlyout();

                    TrayFlyoutWindow flyout = new TrayFlyoutWindow();
                    flyout.SyncStates(AppConfig.Current.AutoBlockPopups, AutoStartSelfManager.IsAutoStartEnabled());
                    flyout.OpenMainAction = OnOpenMain;
                    flyout.StartPickerAction = OnStartPicker;
                    flyout.NavigateTabAction = OnNavigateTab;
                    flyout.AutoBlockChangedAction = OnAutoBlockChanged;
                    flyout.AutoStartChangedAction = OnAutoStartChanged;
                    flyout.QuickClearProxyAction = OnQuickClearProxy;
                    flyout.ExitAppAction = OnExitApp;
                    flyout.Closed += delegate
                    {
                        if (_activeFlyout == flyout) _activeFlyout = null;
                    };
                    flyout.SetAnchorPhysicalPoint(pxX, pxY);

                    _activeFlyout = flyout;
                    flyout.Show();
                    flyout.Activate();
                }
                catch { }
            }));
        }

        private void CloseActiveFlyout()
        {
            if (_activeFlyout != null)
            {
                try { _activeFlyout.Close(); } catch { }
                _activeFlyout = null;
            }
        }

        public void SyncCheckStates()
        {
            if (_activeFlyout != null)
            {
                try
                {
                    _activeFlyout.SyncStates(AppConfig.Current.AutoBlockPopups, AutoStartSelfManager.IsAutoStartEnabled());
                }
                catch { }
            }
        }

        public void ShowNotification(string title, string text, ToolTipIcon icon)
        {
            ShowNotification(title, text, icon, null);
        }

        public void ShowNotification(string title, string text, ToolTipIcon icon, Action onClick)
        {
            if (_notifyIcon == null || SuppressNotifications) return;
            try
            {
                _pendingBalloonClickAction = onClick;
                _notifyIcon.ShowBalloonTip(3200, title, text, icon);
            }
            catch { }
        }

        public void Dispose()
        {
            CloseActiveFlyout();
            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
                _notifyIcon = null;
            }
        }
    }
}

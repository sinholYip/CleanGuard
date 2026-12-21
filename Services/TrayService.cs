using System;
using System.Drawing;
using System.Windows.Forms;
using CleanGuard.Core;

namespace CleanGuard.Services
{
    public class TrayService : IDisposable
    {
        private NotifyIcon _notifyIcon;
        private ToolStripMenuItem _miAutoBlock;
        private ToolStripMenuItem _miAutoStart;

        public event Action<int> OnNavigateTab;
        public event Action OnOpenMain;
        public event Action OnStartPicker;
        public event Action<bool> OnAutoBlockChanged;
        public event Action<bool> OnAutoStartChanged;
        public event Action OnQuickClearProxy;
        public event Action OnExitApp;

        private Action _pendingBalloonClickAction;

        public void Initialize()
        {
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Font = new Font("Microsoft YaHei UI", 9F);

            ToolStripMenuItem miOpen = new ToolStripMenuItem("打开 DAFT CLEAN (Ctrl+Alt+M)");
            miOpen.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold);
            miOpen.Click += delegate { if (OnOpenMain != null) OnOpenMain(); };

            ToolStripMenuItem miPicker = new ToolStripMenuItem("截图拦截弹窗 (Ctrl+Alt+B)");
            miPicker.Click += delegate { if (OnStartPicker != null) OnStartPicker(); };

            _miAutoBlock = new ToolStripMenuItem("后台自动拦截弹窗");
            _miAutoBlock.CheckOnClick = true;
            _miAutoBlock.Checked = AppConfig.Current.AutoBlockPopups;
            _miAutoBlock.Click += delegate
            {
                if (OnAutoBlockChanged != null) OnAutoBlockChanged(_miAutoBlock.Checked);
            };

            ToolStripMenuItem miClean = new ToolStripMenuItem("垃圾清理");
            miClean.Click += delegate { if (OnNavigateTab != null) OnNavigateTab(0); };

            ToolStripMenuItem miStartup = new ToolStripMenuItem("启动项管理");
            miStartup.Click += delegate { if (OnNavigateTab != null) OnNavigateTab(1); };

            ToolStripMenuItem miPopup = new ToolStripMenuItem("弹窗拦截管理");
            miPopup.Click += delegate { if (OnNavigateTab != null) OnNavigateTab(2); };

            ToolStripMenuItem miNet = new ToolStripMenuItem("断网修复");
            miNet.Click += delegate { if (OnNavigateTab != null) OnNavigateTab(3); };

            ToolStripMenuItem miUninstall = new ToolStripMenuItem("软件卸载");
            miUninstall.Click += delegate { if (OnNavigateTab != null) OnNavigateTab(4); };

            ToolStripMenuItem miClearProxy = new ToolStripMenuItem("一键清除残留代理 (恢复直连)");
            miClearProxy.Click += delegate { if (OnQuickClearProxy != null) OnQuickClearProxy(); };

            _miAutoStart = new ToolStripMenuItem("开机自动启动");
            _miAutoStart.CheckOnClick = true;
            _miAutoStart.Checked = AutoStartSelfManager.IsAutoStartEnabled();
            _miAutoStart.Click += delegate
            {
                if (OnAutoStartChanged != null) OnAutoStartChanged(_miAutoStart.Checked);
                _miAutoStart.Checked = AutoStartSelfManager.IsAutoStartEnabled();
            };

            ToolStripMenuItem miExit = new ToolStripMenuItem("退出程序");
            miExit.Click += delegate { if (OnExitApp != null) OnExitApp(); };

            menu.Items.Add(miOpen);
            menu.Items.Add(miPicker);
            menu.Items.Add(_miAutoBlock);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(miClean);
            menu.Items.Add(miStartup);
            menu.Items.Add(miPopup);
            menu.Items.Add(miNet);
            menu.Items.Add(miUninstall);
            menu.Items.Add(miClearProxy);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_miAutoStart);
            menu.Items.Add(miExit);

            menu.Opening += delegate
            {
                _miAutoBlock.Checked = AppConfig.Current.AutoBlockPopups;
                _miAutoStart.Checked = AutoStartSelfManager.IsAutoStartEnabled();
            };

            _notifyIcon = new NotifyIcon();
            _notifyIcon.Icon = IconHelper.GetBrandIcon();
            _notifyIcon.Text = "DAFT CLEAN - 弹窗拦截与系统维护守护中";
            _notifyIcon.ContextMenuStrip = menu;
            _notifyIcon.Visible = true;
            _notifyIcon.DoubleClick += delegate { if (OnOpenMain != null) OnOpenMain(); };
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

        public void SyncCheckStates()
        {
            if (_miAutoBlock != null) _miAutoBlock.Checked = AppConfig.Current.AutoBlockPopups;
            if (_miAutoStart != null) _miAutoStart.Checked = AutoStartSelfManager.IsAutoStartEnabled();
        }

        public void ShowNotification(string title, string text, ToolTipIcon icon)
        {
            ShowNotification(title, text, icon, null);
        }

        public void ShowNotification(string title, string text, ToolTipIcon icon, Action onClick)
        {
            if (_notifyIcon == null) return;
            try
            {
                _pendingBalloonClickAction = onClick;
                _notifyIcon.ShowBalloonTip(3200, title, text, icon);
            }
            catch { }
        }

        public void Dispose()
        {
            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
                _notifyIcon = null;
            }
        }
    }
}

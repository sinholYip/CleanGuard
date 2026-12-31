using System;
using System.Linq;
using System.Threading;
using System.Windows;
using CleanGuard.Core;
using CleanGuard.Modules.PopupBlocker;
using CleanGuard.Services;
using CleanGuard.Views;

[assembly: System.Reflection.AssemblyTitle("DAFT CLEAN")]
[assembly: System.Reflection.AssemblyProduct("DAFT CLEAN")]

namespace CleanGuard
{
    public partial class App : Application
    {
        private Mutex _singleInstanceMutex;
        private EventWaitHandle _showWindowSignal;
        private Thread _signalListenThread;
        private volatile bool _exiting;

        public TrayService Tray { get; private set; }
        public GlobalHotkeyService Hotkeys { get; private set; }
        public PopupBlockerEngine PopupEngine { get; private set; }
        public ProxySentinelService ProxySentinel { get; private set; }
        public StartupGuardService StartupGuard { get; private set; }
        private MainWindow _mainWindow;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            ThemeManager.Initialize();

            DispatcherUnhandledException += delegate(object s, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs args)
            {
                try
                {
                    string errLog = System.IO.Path.Combine(AppConfig.DataDir, "crash.log");
                    System.IO.File.AppendAllText(errLog, DateTime.Now.ToString("O") + "\r\n" + args.Exception + "\r\n\r\n");
                }
                catch { }
                args.Handled = true;
            };

            bool createdNew;
            _singleInstanceMutex = new Mutex(true, @"Local\DAFT_CLEAN_SingleInstance_Mutex", out createdNew);
            _showWindowSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\DAFT_CLEAN_ShowMain_Event");

            if (!createdNew)
            {
                // 已有托盘实例在运行，直接发信号唤醒主界面并退出重复进程
                try { _showWindowSignal.Set(); } catch { }
                Shutdown();
                return;
            }

            // 若用户已启用开机自启，自动同步最新 exe 路径；首次安装默认自动开启开机自启（符合用户“需要开机自启”需求）
            EnsureInitialAutoStartConfigured();

            bool startSilent = e.Args != null && e.Args.Any(a =>
                string.Equals(a, "--autostart", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

            int initialTab = 0;
            if (e.Args != null)
            {
                foreach (string arg in e.Args)
                {
                    if (arg.StartsWith("--tab=", StringComparison.OrdinalIgnoreCase))
                    {
                        int.TryParse(arg.Substring(6), out initialTab);
                    }
                }
            }

            PopupEngine = new PopupBlockerEngine();
            ProxySentinel = new ProxySentinelService();
            StartupGuard = new StartupGuardService();
            Tray = new TrayService();
            Hotkeys = new GlobalHotkeyService();

            Tray.Initialize();
            _mainWindow = new MainWindow(this, initialTab);

            // 确保创建窗口句柄以便全局快捷键即使在开机静默驻留托盘时也能立刻生效
            System.Windows.Interop.WindowInteropHelper helper = new System.Windows.Interop.WindowInteropHelper(_mainWindow);
            helper.EnsureHandle();
            Hotkeys.Attach(_mainWindow);

            // 绑定全局事件
            Tray.OnOpenMain += ShowAndActivateMainWindow;
            Tray.OnNavigateTab += delegate(int tabIdx)
            {
                ShowAndActivateMainWindow();
                _mainWindow.SwitchToTab(tabIdx);
            };
            Tray.OnStartPicker += delegate
            {
                Dispatcher.BeginInvoke(new Action(() => _mainWindow.LaunchScreenshotPopupPicker()));
            };
            Tray.OnAutoBlockChanged += delegate(bool enabled)
            {
                AppConfig.Current.AutoBlockPopups = enabled;
                AppConfig.SaveSettings();
                _mainWindow.RefreshGlobalToggleStates();
            };
            Tray.OnAutoStartChanged += delegate(bool enabled)
            {
                string msg;
                AutoStartSelfManager.SetAutoStart(enabled, out msg);
                _mainWindow.RefreshGlobalToggleStates();
                Tray.ShowNotification("开机自启设置", msg, System.Windows.Forms.ToolTipIcon.Info);
            };
            Tray.OnQuickClearProxy += delegate
            {
                string msg;
                CleanGuard.Modules.NetworkRepair.NetworkRepairEngine.ClearResidualSystemProxy(out msg);
                Tray.ShowNotification("代理清理完成", msg, System.Windows.Forms.ToolTipIcon.Info);
                Dispatcher.BeginInvoke(new Action(() => _mainWindow.SetTopStatusMessage(msg)));
            };
            Tray.OnExitApp += ExitApplicationCompletely;

            Hotkeys.OnTriggerPopupPicker += delegate
            {
                Dispatcher.BeginInvoke(new Action(() => _mainWindow.LaunchScreenshotPopupPicker()));
            };
            Hotkeys.OnToggleMainWindow += delegate
            {
                if (_mainWindow.IsVisible && _mainWindow.WindowState != WindowState.Minimized)
                    _mainWindow.Hide();
                else
                    ShowAndActivateMainWindow();
            };

            PopupEngine.OnPopupBlocked += delegate(PopupRule rule, PopupWindowRecord rec)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _mainWindow.OnRealtimePopupBlocked(rule, rec);
                    if (AppConfig.Current.ShowTrayBalloonOnBlock)
                    {
                        Tray.ShowNotification(
                            "已拦截烦人弹窗",
                            string.Format("已自动拦截：{0} ({1})", rule.Name, rec.ProcessName),
                            System.Windows.Forms.ToolTipIcon.Info);
                    }
                }));
            };

            PopupEngine.OnWindowRecorded += delegate(PopupWindowRecord rec)
            {
                Dispatcher.BeginInvoke(new Action(() => _mainWindow.OnRealtimeWindowRecorded(rec)));
            };

            PopupEngine.OnUipiElevationNeeded += delegate(PopupRule rule, InspectedWindowInfo info)
            {
                Dispatcher.BeginInvoke(new Action(delegate()
                {
                    string warn = string.Format("弹窗 [{0}] ({1}) 以管理员权限运行，普通权限无法拦截，点击提权后即可强杀", rule.Name, info.ProcessName);
                    _mainWindow.SetTopStatusMessage(warn);
                    Tray.ShowNotification("需要提权拦截高权限弹窗", warn, System.Windows.Forms.ToolTipIcon.Warning, delegate
                    {
                        Dispatcher.BeginInvoke(new Action(delegate()
                        {
                            ShowAndActivateMainWindow();
                            _mainWindow.SwitchToTab(2);
                        }));
                    });
                }));
            };

            ProxySentinel.OnAutoFixed += delegate(string summary, string fixDetail)
            {
                Dispatcher.BeginInvoke(new Action(delegate()
                {
                    string msg = string.Format("假断网自愈：检测到失效 {0}，已自动关闭并恢复直连！", summary);
                    _mainWindow.SetTopStatusMessage(msg);
                    Tray.ShowNotification("假断网已自动恢复直连", msg, System.Windows.Forms.ToolTipIcon.Info);
                }));
            };

            ProxySentinel.OnManualAlert += delegate(string summary, bool needsAdmin)
            {
                Dispatcher.BeginInvoke(new Action(delegate()
                {
                    string tip = needsAdmin
                        ? string.Format("检测到 {0}，点击此处打开断网修复并提权一键清理", summary)
                        : string.Format("检测到失效 {0} 可能导致断网，点击此处立即恢复直连", summary);
                    _mainWindow.SetTopStatusMessage(tip);
                    Tray.ShowNotification("检测到代理/TUN 残留异常", tip, System.Windows.Forms.ToolTipIcon.Warning, delegate
                    {
                        Dispatcher.BeginInvoke(new Action(delegate()
                        {
                            ShowAndActivateMainWindow();
                            _mainWindow.SwitchToTab(3);
                        }));
                    });
                }));
            };

            StartupGuard.OnReboundBlocked += delegate(string appName, string loc)
            {
                Dispatcher.BeginInvoke(new Action(delegate()
                {
                    string msg = string.Format("自启防回弹守护：已拦截 [{0}] 企图偷偷恢复开机自启 ({1})", appName, loc);
                    _mainWindow.SetTopStatusMessage(msg);
                    Tray.ShowNotification("已拦截软件偷偷恢复自启", msg, System.Windows.Forms.ToolTipIcon.Info);
                }));
            };

            PopupEngine.Start();
            ProxySentinel.Start();
            StartupGuard.Start();
            StartInterProcessWakeListener();

            if (!startSilent)
            {
                _mainWindow.Show();
            }
        }

        private void EnsureInitialAutoStartConfigured()
        {
            string flagFile = System.IO.Path.Combine(AppConfig.DataDir, ".autostart_initialized");
            if (!System.IO.File.Exists(flagFile))
            {
                string msg;
                AutoStartSelfManager.SetAutoStart(true, out msg);
                try { System.IO.File.WriteAllText(flagFile, DateTime.Now.ToString("O")); } catch { }
            }
            else
            {
                AutoStartSelfManager.EnsurePathUpToDate();
            }
        }

        private void StartInterProcessWakeListener()
        {
            _signalListenThread = new Thread(delegate()
            {
                while (!_exiting)
                {
                    try
                    {
                        if (_showWindowSignal != null && _showWindowSignal.WaitOne(1000))
                        {
                            if (_exiting) break;
                            Dispatcher.BeginInvoke(new Action(ShowAndActivateMainWindow));
                        }
                    }
                    catch
                    {
                        break;
                    }
                }
            });
            _signalListenThread.IsBackground = true;
            _signalListenThread.Start();
        }

        public void ShowAndActivateMainWindow()
        {
            if (_mainWindow == null) return;
            if (!_mainWindow.IsVisible) _mainWindow.Show();
            if (_mainWindow.WindowState == WindowState.Minimized)
                _mainWindow.WindowState = WindowState.Normal;
            _mainWindow.Activate();
            _mainWindow.Topmost = true;
            _mainWindow.Topmost = false;
            _mainWindow.Focus();
        }

        public void ExitApplicationCompletely()
        {
            _exiting = true;
            ThemeManager.Shutdown();
            try { if (Hotkeys != null) Hotkeys.Dispose(); } catch { }
            try { if (ProxySentinel != null) ProxySentinel.Dispose(); } catch { }
            try { if (StartupGuard != null) StartupGuard.Dispose(); } catch { }
            try { if (PopupEngine != null) PopupEngine.Dispose(); } catch { }
            try { if (Tray != null) Tray.Dispose(); } catch { }
            try { if (_singleInstanceMutex != null) _singleInstanceMutex.ReleaseMutex(); } catch { }
            Shutdown();
        }
    }
}

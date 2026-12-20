using System;
using System.Linq;
using System.Threading;
using System.Windows;
using CleanGuard.Core;
using CleanGuard.Modules.PopupBlocker;
using CleanGuard.Services;
using CleanGuard.Views;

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
        private MainWindow _mainWindow;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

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
            _singleInstanceMutex = new Mutex(true, @"Local\CleanGuard_SingleInstance_Mutex", out createdNew);
            _showWindowSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CleanGuard_ShowMain_Event");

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

            PopupEngine.Start();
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
            try { if (Hotkeys != null) Hotkeys.Dispose(); } catch { }
            try { if (PopupEngine != null) PopupEngine.Dispose(); } catch { }
            try { if (Tray != null) Tray.Dispose(); } catch { }
            try { if (_singleInstanceMutex != null) _singleInstanceMutex.ReleaseMutex(); } catch { }
            Shutdown();
        }
    }
}

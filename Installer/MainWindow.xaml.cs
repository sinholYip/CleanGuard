using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CleanGuard.Core;

namespace CleanGuardSetup
{
    public partial class MainWindow : Window
    {
        private readonly bool _isUninstallMode;
        private bool _isBusy;
        private bool _isCompleted;
        private string _completedInstallDir;
        private HwndSource _hwndSource;
        private DispatcherTimer _themeTimer;

        private enum InfoKind { Info, Success, Warning, Error }
        private InfoKind _currentInfoKind = InfoKind.Info;

        public MainWindow(bool isUninstallMode)
        {
            InitializeComponent();
            _isUninstallMode = isUninstallMode;

            SourceInitialized += MainWindow_SourceInitialized;
            Activated += MainWindow_ActivatedChanged;
            Deactivated += MainWindow_ActivatedChanged;
            Closed += MainWindow_Closed;

            if (_isUninstallMode)
            {
                Title = "DAFT CLEAN 卸载向导";
                TxtTitleBarCaption.Text = "DAFT CLEAN 卸载向导";
                TxtBrandTitle.Text = "卸载 DAFT CLEAN";
                TxtBrandSubtitle.Text = "将移除程序文件、快捷方式、自启任务及控制面板卸载项";
                PanelInstallConfig.Visibility = Visibility.Collapsed;
                PanelUninstallConfig.Visibility = Visibility.Visible;
                string dir = SetupEngine.DetectInstalledLocation();
                TxtUninstallDirHint.Text = string.Format("检测到安装路径：{0}\n卸载将自动安全关闭守护进程并清理全部组件。", dir);
                SetSetupInfo("确认卸载后不可自动撤回程序目录，请谨慎勾选删除用户数据。", InfoKind.Warning);
                BtnPrimary.Content = "确认卸载";
                BtnPrimary.Style = (Style)FindResource("SoftDangerButton");
                TxtFooterNote.Text = "支持静默卸载参数：--uninstall --silent";
            }
            else
            {
                TbInstallDir.Text = SetupEngine.GetDefaultInstallDir();
            }
        }

        private void MainWindow_SourceInitialized(object sender, EventArgs e)
        {
            ThemeManager.ApplyToWindow(this);
            ClampToWorkArea();

            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                _hwndSource = HwndSource.FromHwnd(hwnd);
                if (_hwndSource != null)
                    _hwndSource.AddHook(WndProc);
            }
            MainWindow_ActivatedChanged(this, EventArgs.Empty);
        }

        private void ClampToWorkArea()
        {
            try
            {
                Rect wa = NativeMethods.GetMonitorWorkingAreaDip(this);
                if (wa.Width >= 320 && wa.Height >= 240)
                {
                    MaxHeight = Math.Max(460, wa.Height - 24);
                    MaxWidth = Math.Min(600, Math.Max(420, wa.Width - 24));
                    if (Height > MaxHeight) Height = MaxHeight;
                }
            }
            catch { }
        }

        private void MainWindow_ActivatedChanged(object sender, EventArgs e)
        {
            if (TxtTitleBarCaption != null)
                TxtTitleBarCaption.SetResourceReference(TextBlock.ForegroundProperty, IsActive ? "TextPrimaryBrush" : "TextMutedBrush");
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == NativeMethods.WM_SETTINGCHANGE ||
                msg == NativeMethods.WM_DWMCOLORIZATIONCOLORCHANGED ||
                msg == NativeMethods.WM_THEMECHANGED ||
                msg == NativeMethods.WM_SYSCOLORCHANGE)
            {
                if (_themeTimer == null)
                {
                    _themeTimer = new DispatcherTimer();
                    _themeTimer.Interval = TimeSpan.FromMilliseconds(120);
                    _themeTimer.Tick += delegate
                    {
                        _themeTimer.Stop();
                        ThemeManager.ApplyCurrentSettings();
                        RefreshInfoVisual();
                    };
                }
                _themeTimer.Stop();
                _themeTimer.Start();
            }
            return IntPtr.Zero;
        }

        private void MainWindow_Closed(object sender, EventArgs e)
        {
            try
            {
                if (_hwndSource != null)
                {
                    _hwndSource.RemoveHook(WndProc);
                    _hwndSource = null;
                }
                if (_themeTimer != null)
                {
                    _themeTimer.Stop();
                    _themeTimer = null;
                }
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero) NativeMethods.ForgetBackdropHwnd(hwnd);
            }
            catch { }
        }

        private void SetSetupInfo(string text, InfoKind kind)
        {
            _currentInfoKind = kind;
            if (TxtSetupInfo != null) TxtSetupInfo.Text = text ?? "";
            RefreshInfoVisual();
        }

        private void RefreshInfoVisual()
        {
            if (SetupInfoBar == null) return;
            string bgKey = "InfoBarInfoBgBrush";
            string circleKey = "AccentBrush";
            string glyphText = "\uE946";

            if (_currentInfoKind == InfoKind.Success)
            {
                bgKey = "InfoBarSuccessBgBrush";
                circleKey = "SuccessBrush";
                glyphText = "\uE73E";
            }
            else if (_currentInfoKind == InfoKind.Warning)
            {
                bgKey = "InfoBarWarningBgBrush";
                circleKey = "WarningBrush";
                glyphText = "\uE814";
            }
            else if (_currentInfoKind == InfoKind.Error)
            {
                bgKey = "InfoBarErrorBgBrush";
                circleKey = "DangerBrush";
                glyphText = "\uE711";
            }

            SetupInfoBar.SetResourceReference(Border.BackgroundProperty, bgKey);
            if (SetupInfoCircle != null) SetupInfoCircle.SetResourceReference(Border.BackgroundProperty, circleKey);
            if (SetupInfoGlyph != null)
            {
                SetupInfoGlyph.Text = glyphText;
                if (ThemeManager.IsHighContrastActive)
                    SetupInfoGlyph.SetResourceReference(TextBlock.ForegroundProperty, "InverseFocusStrokeBrush");
                else if (_currentInfoKind == InfoKind.Info)
                    SetupInfoGlyph.SetResourceReference(TextBlock.ForegroundProperty, "TextOnAccentBrush");
                else if (ThemeManager.IsEffectiveDark)
                    SetupInfoGlyph.Foreground = new SolidColorBrush(Color.FromRgb(20, 20, 20));
                else
                    SetupInfoGlyph.Foreground = Brushes.White;
            }
        }

        public void ApplyPreviewProgressSample(bool dark)
        {
            PbSetup.Visibility = Visibility.Visible;
            PbSetup.Value = 68;
            RefreshInfoVisual();
        }

        private void BtnBrowse_Click(object sender, RoutedEventArgs e)
        {
            using (System.Windows.Forms.FolderBrowserDialog fbd = new System.Windows.Forms.FolderBrowserDialog())
            {
                fbd.Description = "请选择 DAFT CLEAN 的安装位置";
                fbd.SelectedPath = Directory.Exists(TbInstallDir.Text) ? TbInstallDir.Text : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                if (fbd.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(fbd.SelectedPath))
                {
                    string picked = fbd.SelectedPath.TrimEnd('\\');
                    if (!picked.EndsWith("DAFT CLEAN", StringComparison.OrdinalIgnoreCase))
                        picked = Path.Combine(picked, "DAFT CLEAN");
                    TbInstallDir.Text = picked;
                    SetSetupInfo("零内核驱动 · 与 Windows Defender 和平共存 · 支持覆盖安装或完整卸载", InfoKind.Info);
                }
            }
        }

        private void BtnPrimary_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;

            if (_isCompleted)
            {
                if (!_isUninstallMode && ChkLaunchNow.IsChecked == true && !string.IsNullOrEmpty(_completedInstallDir))
                {
                    SetupEngine.LaunchInstalledApp(_completedInstallDir);
                }
                Close();
                return;
            }

            if (_isUninstallMode)
                StartUninstall();
            else
                StartInstall();
        }

        private void StartInstall()
        {
            string dir = (TbInstallDir.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(dir))
            {
                SetSetupInfo("请选择或输入有效的安装目标路径。", InfoKind.Warning);
                TbInstallDir.Focus();
                return;
            }

            SetupOptions opts = new SetupOptions
            {
                InstallDir = dir,
                CreateDesktopShortcut = ChkDesktopShortcut.IsChecked == true,
                CreateStartMenuShortcut = ChkStartMenu.IsChecked == true,
                EnableAutoStart = ChkAutoStart.IsChecked == true,
                LaunchAfterInstall = ChkLaunchNow.IsChecked == true
            };

            _isBusy = true;
            PanelInstallConfig.Visibility = Visibility.Collapsed;
            PanelProgress.Visibility = Visibility.Visible;
            PbSetup.Visibility = Visibility.Visible;
            PbSetup.Value = 4;
            SetSetupInfo("正在向目标目录部署 DAFT CLEAN v2.2.0...", InfoKind.Info);
            TxtProgressTitle.Text = "正在安装 DAFT CLEAN...";
            BtnPrimary.IsEnabled = false;
            BtnSecondary.IsEnabled = false;

            Task.Run(delegate()
            {
                string msg;
                bool ok = SetupEngine.Install(opts, delegate(string status, int pct)
                {
                    Dispatcher.BeginInvoke(new Action(delegate()
                    {
                        TxtProgressStatus.Text = status;
                        PbSetup.Value = pct;
                    }));
                }, out msg);

                Dispatcher.BeginInvoke(new Action(delegate()
                {
                    _isBusy = false;
                    _isCompleted = ok;
                    _completedInstallDir = dir;
                    BtnPrimary.IsEnabled = true;

                    if (ok)
                    {
                        PbSetup.Value = 100;
                        SetSetupInfo("安装完成！DAFT CLEAN 已准备就绪。", InfoKind.Success);
                        TxtProgressTitle.Text = "安装完成";
                        TxtProgressStatus.Text = "DAFT CLEAN 已部署到您的系统，随时为您提供清理、断网修复与弹窗防护。";
                        TxtProgressDetail.SetResourceReference(TextBlock.ForegroundProperty, "SuccessBrush");
                        TxtProgressDetail.Text = msg;
                        BtnSecondary.Visibility = Visibility.Collapsed;
                        BtnPrimary.Content = opts.LaunchAfterInstall ? "立即体验" : "完成";
                    }
                    else
                    {
                        SetSetupInfo("安装遇到问题：" + msg, InfoKind.Error);
                        TxtProgressTitle.Text = "安装遇到问题";
                        TxtProgressStatus.Text = msg;
                        TxtProgressDetail.SetResourceReference(TextBlock.ForegroundProperty, "DangerTextBrush");
                        TxtProgressDetail.Text = "请检查目标目录是否被占用或安全软件拦截后点击重试。";
                        BtnSecondary.IsEnabled = true;
                        BtnPrimary.Content = "重试";
                    }
                }));
            });
        }

        private void StartUninstall()
        {
            string dir = SetupEngine.DetectInstalledLocation();
            bool purge = ChkPurgeUserData.IsChecked == true;

            _isBusy = true;
            PanelUninstallConfig.Visibility = Visibility.Collapsed;
            PanelProgress.Visibility = Visibility.Visible;
            PbSetup.Visibility = Visibility.Visible;
            PbSetup.Value = 8;
            SetSetupInfo("正在从系统中安全卸载 DAFT CLEAN...", InfoKind.Info);
            TxtProgressTitle.Text = "正在卸载 DAFT CLEAN...";
            BtnPrimary.IsEnabled = false;
            BtnSecondary.IsEnabled = false;

            Task.Run(delegate()
            {
                string msg;
                bool ok = SetupEngine.Uninstall(dir, purge, delegate(string status, int pct)
                {
                    Dispatcher.BeginInvoke(new Action(delegate()
                    {
                        TxtProgressStatus.Text = status;
                        PbSetup.Value = pct;
                    }));
                }, out msg);

                Dispatcher.BeginInvoke(new Action(delegate()
                {
                    _isBusy = false;
                    _isCompleted = true;
                    PbSetup.Value = 100;
                    BtnPrimary.IsEnabled = true;
                    BtnSecondary.Visibility = Visibility.Collapsed;
                    SetSetupInfo(ok ? "卸载完成，感谢使用 DAFT CLEAN。" : msg, ok ? InfoKind.Success : InfoKind.Warning);
                    TxtProgressTitle.Text = ok ? "卸载完成" : "卸载提示";
                    TxtProgressStatus.Text = msg;
                    BtnPrimary.Style = (Style)FindResource("PrimaryMonoButton");
                    BtnPrimary.Content = "关闭";
                }));
            });
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;
            Close();
        }
    }
}

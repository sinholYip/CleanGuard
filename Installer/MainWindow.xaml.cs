using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace CleanGuardSetup
{
    public partial class MainWindow : Window
    {
        private readonly bool _isUninstallMode;
        private bool _isBusy;
        private bool _isCompleted;
        private string _completedInstallDir;

        public MainWindow(bool isUninstallMode)
        {
            InitializeComponent();
            _isUninstallMode = isUninstallMode;

            if (_isUninstallMode)
            {
                Title = "卸载 DAFT CLEAN";
                TxtBrandSubtitle.Text = "正在准备从您的电脑中安全卸载 DAFT CLEAN";
                PanelInstallConfig.Visibility = Visibility.Collapsed;
                PanelUninstallConfig.Visibility = Visibility.Visible;
                string dir = SetupEngine.DetectInstalledLocation();
                TxtUninstallDirHint.Text = string.Format("检测到安装路径：{0}\n卸载将自动关闭守护进程、清理自启任务、快捷方式及控制面板卸载项。", dir);
                BtnPrimary.Content = "确认卸载";
                BtnPrimary.Style = (Style)FindResource("SetupDangerBtn");
                TxtFooterNote.Text = "支持静默卸载参数：--uninstall --silent";
            }
            else
            {
                TbInstallDir.Text = SetupEngine.GetDefaultInstallDir();
            }
        }

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
                DragMove();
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
                MessageBox.Show("请选择有效的安装目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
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
                        TxtProgressTitle.Text = "安装完成！";
                        TxtProgressStatus.Text = "DAFT CLEAN 已准备就绪，随时为您清理垃圾、拦截弹窗与守护网络。";
                        TxtProgressDetail.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(108, 203, 95));
                        TxtProgressDetail.Text = msg;
                        BtnSecondary.Visibility = Visibility.Collapsed;
                        BtnPrimary.Content = opts.LaunchAfterInstall ? "立即体验" : "完成";
                    }
                    else
                    {
                        TxtProgressTitle.Text = "安装遇到问题";
                        TxtProgressStatus.Text = msg;
                        TxtProgressDetail.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 153, 164));
                        TxtProgressDetail.Text = "请检查目标目录是否被占用或杀毒软件拦截后点击重试。";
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
                    BtnPrimary.IsEnabled = true;
                    BtnSecondary.Visibility = Visibility.Collapsed;
                    TxtProgressTitle.Text = ok ? "卸载完成" : "卸载提示";
                    TxtProgressStatus.Text = msg;
                    BtnPrimary.Style = (Style)FindResource("SetupPrimaryBtn");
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

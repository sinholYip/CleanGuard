using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using CleanGuard.Core;
using CleanGuard.Modules.JunkCleaner;
using CleanGuard.Modules.NetworkRepair;
using CleanGuard.Modules.PopupBlocker;
using CleanGuard.Modules.StartupManager;
using CleanGuard.Services;

namespace CleanGuard.Views
{
    public partial class MainWindow : Window
    {
        private readonly App _app;
        private readonly JunkCleanerEngine _junkEngine = new JunkCleanerEngine();
        private readonly StartupManagerEngine _startupEngine = new StartupManagerEngine();
        private readonly NetworkRepairEngine _netEngine = new NetworkRepairEngine();

        private readonly ObservableCollection<JunkRuleGroup> _junkGroups = new ObservableCollection<JunkRuleGroup>();
        private List<StartupEntry> _allStartupEntries = new List<StartupEntry>();
        private readonly ObservableCollection<StartupEntry> _filteredStartupEntries = new ObservableCollection<StartupEntry>();
        private readonly ObservableCollection<PopupRule> _filteredPopupRules = new ObservableCollection<PopupRule>();
        private readonly ObservableCollection<PopupWindowRecord> _filteredPopupRecords = new ObservableCollection<PopupWindowRecord>();
        private readonly ObservableCollection<NetworkDiagItem> _netDiagItems = new ObservableCollection<NetworkDiagItem>();

        private CancellationTokenSource _junkCts;
        private bool _isJunkBusy;
        private bool _startupLoadedOnce;

        private CancellationTokenSource _netCts;
        private bool _isNetBusy;

        private enum DrawerMode { JunkIgnore, StartupIgnore, StartupHistory }
        private DrawerMode _currentDrawerMode;

        public class DrawerRowItem
        {
            public string Key { get; set; }
            public string Title { get; set; }
            public string Subtitle { get; set; }
            public string ActionLabel { get; set; }
            public object Payload { get; set; }
        }

        private readonly ObservableCollection<DrawerRowItem> _drawerRows = new ObservableCollection<DrawerRowItem>();
        private bool _suppressUiEvents;
        private bool _isUiReady;

        public MainWindow(App app, int initialTab)
        {
            _app = app;
            InitializeComponent();
            _isUiReady = true;

            Icon = IconHelper.GetBrandImageSource();
            ImgBrandLogo.Source = IconHelper.GetBrandImageSource();

            LbJunkGroups.ItemsSource = _junkGroups;
            LbStartupItems.ItemsSource = _filteredStartupEntries;
            LbPopupRules.ItemsSource = _filteredPopupRules;
            LbPopupRecords.ItemsSource = _filteredPopupRecords;
            LbNetItems.ItemsSource = _netDiagItems;
            LbDrawerItems.ItemsSource = _drawerRows;

            foreach (NetworkDiagItem ni in _netEngine.CreateDiagnosticChecklist())
                _netDiagItems.Add(ni);

            InitializePrivilegeAndSettingsUi();
            RefreshJunkIgnoreCount();
            RefreshPopupAllViews();

            if (initialTab >= 0 && initialTab <= 4)
                SwitchToTab(initialTab);
        }

        private void InitializePrivilegeAndSettingsUi()
        {
            bool isAdmin = PrivilegeHelper.IsAdministrator();
            BadgeAdminActive.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
            BtnElevateAdmin.Visibility = isAdmin ? Visibility.Collapsed : Visibility.Visible;

            RefreshGlobalToggleStates();
        }

        public void RefreshGlobalToggleStates()
        {
            _suppressUiEvents = true;
            try
            {
                bool autoStart = AutoStartSelfManager.IsAutoStartEnabled();
                ChkSidebarAutoStart.IsChecked = autoStart;
                ChkSettingsAutoStart.IsChecked = autoStart;
                TxtAutoStartModeDetail.Text = "当前状态：" + AutoStartSelfManager.GetAutoStartModeDescription();

                ChkPopupAutoEnable.IsChecked = AppConfig.Current.AutoBlockPopups;
                ChkEnableWindowRecord.IsChecked = AppConfig.Current.RecordTransientWindows;
                ChkMinimizeOnClose.IsChecked = AppConfig.Current.MinimizeToTrayOnClose;
                ChkBalloonOnBlock.IsChecked = AppConfig.Current.ShowTrayBalloonOnBlock;

                string daysStr = AppConfig.Current.WindowRecordKeepDays.ToString();
                foreach (object obj in CbKeepRecordDays.Items)
                {
                    ComboBoxItem cbi = obj as ComboBoxItem;
                    if (cbi != null && Convert.ToString(cbi.Tag) == daysStr)
                    {
                        CbKeepRecordDays.SelectedItem = cbi;
                        break;
                    }
                }

                if (_app.Tray != null) _app.Tray.SyncCheckStates();
            }
            finally
            {
                _suppressUiEvents = false;
            }
        }

        public void SwitchToTab(int tabIndex)
        {
            if (!_isUiReady || PageJunk == null) return;
            RadioButton[] navs = new RadioButton[] { NavJunk, NavStartup, NavPopup, NavNetwork, NavSettings };
            if (tabIndex >= 0 && tabIndex < navs.Length)
                navs[tabIndex].IsChecked = true;

            PageJunk.Visibility = tabIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            PageStartup.Visibility = tabIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            PagePopup.Visibility = tabIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
            PageNetwork.Visibility = tabIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
            PageSettings.Visibility = tabIndex == 4 ? Visibility.Visible : Visibility.Collapsed;
            ModalDrawerOverlay.Visibility = Visibility.Collapsed;

            if (tabIndex == 1 && !_startupLoadedOnce)
            {
                _startupLoadedOnce = true;
                ReloadStartupEntriesAsync();
            }
            else if (tabIndex == 2)
            {
                RefreshPopupAllViews();
            }
        }

        private void NavRadio_Checked(object sender, RoutedEventArgs e)
        {
            if (!_isUiReady) return;
            RadioButton rb = sender as RadioButton;
            if (rb == null || rb.Tag == null) return;
            int idx;
            if (int.TryParse(rb.Tag.ToString(), out idx))
            {
                SwitchToTab(idx);
            }
        }

        private void BtnElevateAdmin_Click(object sender, RoutedEventArgs e)
        {
            int curTab = NavStartup.IsChecked == true ? 1 :
                         NavPopup.IsChecked == true ? 2 :
                         NavNetwork.IsChecked == true ? 3 :
                         NavSettings.IsChecked == true ? 4 : 0;

            if (PrivilegeHelper.RestartAsAdministrator("--tab=" + curTab))
            {
                _app.ExitApplicationCompletely();
            }
        }

        private void BtnHideToTray_Click(object sender, RoutedEventArgs e)
        {
            Hide();
            _app.Tray.ShowNotification("清绒工具箱正在后台守护", "弹窗实时拦截已常驻系统托盘，按 Ctrl+Alt+B 可随时截图拦截弹窗。", System.Windows.Forms.ToolTipIcon.Info);
        }

        private void MainWindow_Closing(object sender, CancelEventArgs e)
        {
            if (AppConfig.Current.MinimizeToTrayOnClose)
            {
                e.Cancel = true;
                Hide();
            }
            else
            {
                _app.ExitApplicationCompletely();
            }
        }

        // ======================= 模块 0：垃圾清理 =======================

        private void RefreshJunkIgnoreCount()
        {
            int cnt = AppConfig.Current.JunkIgnoredIds != null ? AppConfig.Current.JunkIgnoredIds.Count : 0;
            BtnJunkIgnoreArea.Content = string.Format("忽略区 ({0})", cnt);
        }

        private void UpdateJunkSelectionBanner()
        {
            if (_junkGroups.Count == 0)
            {
                BtnJunkClean.IsEnabled = false;
                return;
            }

            long totalBytes = _junkGroups.Sum(g => g.TotalBytes);
            long selBytes = _junkGroups.Where(g => g.IsChecked).Sum(g => g.TotalBytes);
            int regCount = _junkGroups.Where(g => g.IsChecked && g.Category == JunkCategoryType.RegistryGarbage).Sum(g => g.ItemCount);
            int selGroups = _junkGroups.Count(g => g.IsChecked);

            TxtJunkHeadline.Text = string.Format("共发现 {0} 垃圾，已选中 {1}",
                AppConfig.FormatSize(totalBytes), AppConfig.FormatSize(selBytes));
            TxtJunkSubtitle.Text = string.Format("共命中 {0} 类可清理项目（已选 {1} 类，含注册表项 {2} 条）",
                _junkGroups.Count, selGroups, regCount);
            BtnJunkClean.IsEnabled = selGroups > 0 && !_isJunkBusy;
        }

        private void BtnJunkScan_Click(object sender, RoutedEventArgs e)
        {
            if (_isJunkBusy)
            {
                if (_junkCts != null) _junkCts.Cancel();
                return;
            }

            HashSet<JunkCategoryType> cats = new HashSet<JunkCategoryType>();
            if (ChkCatSys.IsChecked == true) cats.Add(JunkCategoryType.SystemGarbage);
            if (ChkCatSoft.IsChecked == true) cats.Add(JunkCategoryType.SoftwareGarbage);
            if (ChkCatReg.IsChecked == true) cats.Add(JunkCategoryType.RegistryGarbage);
            if (ChkCatLnk.IsChecked == true) cats.Add(JunkCategoryType.ShortcutGarbage);
            if (ChkCatTrace.IsChecked == true) cats.Add(JunkCategoryType.UsageTraces);

            if (cats.Count == 0)
            {
                MessageBox.Show("请至少勾选一个需要扫描的垃圾分类。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _isJunkBusy = true;
            _junkCts = new CancellationTokenSource();
            CancellationToken token = _junkCts.Token;

            _junkGroups.Clear();
            LbJunkDetailFiles.ItemsSource = null;
            EmptyJunkHint.Visibility = Visibility.Collapsed;
            PbJunkProgress.Visibility = Visibility.Visible;
            PbJunkProgress.Value = 4;
            BtnJunkScan.Content = "取消扫描";
            BtnJunkClean.IsEnabled = false;
            TxtJunkHeadline.Text = "正在扫描系统与软件垃圾...";

            Task.Run(delegate()
            {
                List<JunkRuleGroup> scanned = _junkEngine.Scan(
                    cats,
                    delegate(string msg, int pct)
                    {
                        Dispatcher.BeginInvoke(new Action(delegate()
                        {
                            TxtJunkSubtitle.Text = msg;
                            PbJunkProgress.Value = pct;
                        }));
                    },
                    token);

                Dispatcher.BeginInvoke(new Action(delegate()
                {
                    _isJunkBusy = false;
                    BtnJunkScan.Content = "重新扫描";
                    PbJunkProgress.Visibility = Visibility.Collapsed;

                    foreach (JunkRuleGroup g in scanned)
                    {
                        g.SelectionChanged = UpdateJunkSelectionBanner;
                        _junkGroups.Add(g);
                    }

                    if (_junkGroups.Count == 0)
                    {
                        EmptyJunkHint.Visibility = Visibility.Visible;
                        TxtJunkHeadline.Text = "电脑很干净，暂未发现可清理垃圾";
                        TxtJunkSubtitle.Text = "常清理，保持电脑轻盈畅快状态";
                        BtnJunkClean.IsEnabled = false;
                    }
                    else
                    {
                        LbJunkGroups.SelectedIndex = 0;
                        UpdateJunkSelectionBanner();
                    }
                }));
            });
        }

        private void BtnJunkClean_Click(object sender, RoutedEventArgs e)
        {
            if (_isJunkBusy || _junkGroups.Count == 0) return;

            List<JunkRuleGroup> selected = _junkGroups.Where(g => g.IsChecked).ToList();
            if (selected.Count == 0) return;

            List<JunkRuleGroup> cautionSelected = selected.Where(g => g.IsCaution).ToList();
            if (cautionSelected.Count > 0)
            {
                string names = string.Join("、", cautionSelected.Select(x => x.Name).ToArray());
                MessageBoxResult mbr = MessageBox.Show(
                    string.Format("您勾选了包含谨慎清理标记的项目：\n[{0}]\n\n是否确认一并清理？（选择「否」将仅清理无风险建议项）", names),
                    "风险提示",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question);

                if (mbr == MessageBoxResult.Cancel) return;
                if (mbr == MessageBoxResult.No)
                {
                    foreach (JunkRuleGroup cg in cautionSelected) cg.IsChecked = false;
                    selected = _junkGroups.Where(g => g.IsChecked).ToList();
                    if (selected.Count == 0) return;
                }
            }

            _isJunkBusy = true;
            _junkCts = new CancellationTokenSource();
            CancellationToken token = _junkCts.Token;

            BtnJunkClean.IsEnabled = false;
            BtnJunkScan.IsEnabled = false;
            PbJunkProgress.Visibility = Visibility.Visible;
            PbJunkProgress.Value = 5;
            TxtJunkHeadline.Text = "正在为您极速清理垃圾，请稍候...";

            Task.Run(delegate()
            {
                JunkCleanReport report = _junkEngine.Clean(
                    selected,
                    delegate(string msg, int pct)
                    {
                        Dispatcher.BeginInvoke(new Action(delegate()
                        {
                            TxtJunkSubtitle.Text = msg;
                            PbJunkProgress.Value = pct;
                        }));
                    },
                    token);

                Dispatcher.BeginInvoke(new Action(delegate()
                {
                    _isJunkBusy = false;
                    BtnJunkScan.IsEnabled = true;
                    PbJunkProgress.Visibility = Visibility.Collapsed;

                    foreach (JunkRuleGroup doneGroup in selected)
                        _junkGroups.Remove(doneGroup);

                    LbJunkDetailFiles.ItemsSource = null;
                    if (_junkGroups.Count == 0)
                        EmptyJunkHint.Visibility = Visibility.Visible;

                    TxtJunkHeadline.Text = string.Format("清理完成！共释放 {0} 磁盘空间，清理 {1} 项",
                        AppConfig.FormatSize(report.FreedBytes), report.CleanedItems);
                    TxtJunkSubtitle.Text = report.SkippedLockedItems > 0
                        ? string.Format("已自动跳过 {0} 个正在被运行中程序占用的文件", report.SkippedLockedItems)
                        : "所有选中垃圾均已安全清理完毕";

                    UpdateJunkSelectionBanner();
                }));
            });
        }

        private void BtnJunkDefaultCheck_Click(object sender, RoutedEventArgs e)
        {
            foreach (JunkRuleGroup g in _junkGroups)
                g.IsChecked = g.DefaultChecked;
            UpdateJunkSelectionBanner();
        }

        private void BtnJunkUncheckAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (JunkRuleGroup g in _junkGroups)
                g.IsChecked = false;
            UpdateJunkSelectionBanner();
        }

        private void LbJunkGroups_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            JunkRuleGroup sel = LbJunkGroups.SelectedItem as JunkRuleGroup;
            if (sel == null)
            {
                TxtJunkDetailTitle.Text = "项目文件明细预览";
                LbJunkDetailFiles.ItemsSource = null;
                return;
            }

            TxtJunkDetailTitle.Text = string.Format("{0}（前 {1}/{2} 项预览）",
                sel.Name, sel.PreviewEntries.Count, sel.ItemCount);
            LbJunkDetailFiles.ItemsSource = sel.PreviewEntries;
        }

        private void LbJunkDetailFiles_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            JunkDetailEntry entry = LbJunkDetailFiles.SelectedItem as JunkDetailEntry;
            if (entry != null && entry.Kind == JunkEntryKind.FileEntry)
            {
                PrivilegeHelper.OpenFileLocation(entry.DisplayPath);
            }
        }

        private void BtnIgnoreJunkGroup_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            JunkRuleGroup group = btn != null ? btn.Tag as JunkRuleGroup : null;
            if (group == null) return;

            if (!AppConfig.Current.JunkIgnoredIds.Contains(group.Id))
            {
                AppConfig.Current.JunkIgnoredIds.Add(group.Id);
                AppConfig.SaveSettings();
            }
            _junkGroups.Remove(group);
            RefreshJunkIgnoreCount();
            UpdateJunkSelectionBanner();
        }

        private void BtnJunkIgnoreArea_Click(object sender, RoutedEventArgs e)
        {
            _currentDrawerMode = DrawerMode.JunkIgnore;
            TxtDrawerTitle.Text = "垃圾清理 - 忽略区（忽略项目下次不再扫描）";
            BtnDrawerClearAll.Content = "全部取消忽略";

            _drawerRows.Clear();
            foreach (Tuple<string, string> pair in _junkEngine.GetIgnoredItemDescriptions())
            {
                _drawerRows.Add(new DrawerRowItem
                {
                    Key = pair.Item1,
                    Title = pair.Item2,
                    Subtitle = "规则 ID: " + pair.Item1,
                    ActionLabel = "取消忽略"
                });
            }
            ModalDrawerOverlay.Visibility = Visibility.Visible;
        }

        // ======================= 模块 1：启动项管理 =======================

        private void ReloadStartupEntriesAsync()
        {
            bool showMs = ChkShowMicrosoftStartup.IsChecked == true;
            TxtStartupHeadline.Text = "正在扫描启动项、系统服务与计划任务...";

            Task.Run(delegate()
            {
                List<StartupEntry> loaded = _startupEngine.LoadAll(showMs);
                Dispatcher.BeginInvoke(new Action(delegate()
                {
                    _allStartupEntries = loaded;
                    RefreshStartupCountsAndFilter();
                }));
            });
        }

        private void RefreshStartupCountsAndFilter()
        {
            if (!_isUiReady || _allStartupEntries == null || TabStartupApp == null || TabStartupSvc == null || TabStartupTask == null) return;

            List<StartupEntry> activePool = _allStartupEntries.Where(x => !x.IsIgnored).ToList();
            int cApp = activePool.Count(x => x.Category == StartupTabCategory.Startup);
            int cSvc = activePool.Count(x => x.Category == StartupTabCategory.Service);
            int cTask = activePool.Count(x => x.Category == StartupTabCategory.ScheduledTask);

            TabStartupApp.Content = string.Format("启动项 ({0})", cApp);
            TabStartupSvc.Content = string.Format("服务项 ({0})", cSvc);
            TabStartupTask.Content = string.Format("计划任务 ({0})", cTask);

            BtnStartupIgnoreArea.Content = string.Format("忽略区 ({0})", AppConfig.Current.StartupIgnoredKeys.Count);
            BtnStartupHistory.Content = string.Format("优化记录 ({0})", _startupEngine.History.Count);

            int optimizableCount = activePool.Count(x =>
                x.IsEnabled && (x.Recommendation == StartupRecommendation.RecommendDisable ||
                                x.Recommendation == StartupRecommendation.RecommendDelete));

            TxtStartupHeadline.Text = optimizableCount > 0
                ? string.Format("发现 {0} 项可优化的自启动项目", optimizableCount)
                : "开机启动项状态良好，您可随时手动开启或禁止";
            BtnStartupOneClickOpt.IsEnabled = optimizableCount > 0;

            StartupTabCategory selectedTab = TabStartupSvc.IsChecked == true ? StartupTabCategory.Service :
                                             TabStartupTask.IsChecked == true ? StartupTabCategory.ScheduledTask :
                                             StartupTabCategory.Startup;

            bool hideDisabled = ChkHideDisabledStartup.IsChecked == true;
            string kw = (TbStartupSearch.Text ?? "").Trim();

            _filteredStartupEntries.Clear();
            foreach (StartupEntry item in activePool)
            {
                if (item.Category != selectedTab) continue;
                if (hideDisabled && !item.IsEnabled) continue;
                if (!string.IsNullOrEmpty(kw))
                {
                    string hay = (item.Name + " " + item.RawCommand + " " + item.Publisher + " " + item.LocationLabel);
                    if (hay.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                }
                _filteredStartupEntries.Add(item);
            }
        }

        private void StartupSubTab_Changed(object sender, RoutedEventArgs e)
        {
            RefreshStartupCountsAndFilter();
        }

        private void StartupFilter_Changed(object sender, RoutedEventArgs e)
        {
            RefreshStartupCountsAndFilter();
        }

        private void BtnStartupRefresh_Click(object sender, RoutedEventArgs e)
        {
            ReloadStartupEntriesAsync();
        }

        private void BtnToggleStartupItem_Click(object sender, RoutedEventArgs e)
        {
            CheckBox cb = sender as CheckBox;
            StartupEntry entry = cb != null ? cb.Tag as StartupEntry : null;
            if (entry == null) return;

            bool targetState = !entry.IsEnabled;
            string msg;
            if (!_startupEngine.SetEntryEnabled(entry, targetState, true, out msg))
            {
                MessageBox.Show(msg, "权限或操作提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                TxtTopStatusBanner.Text = msg;
            }
            RefreshStartupCountsAndFilter();
        }

        private void BtnStartupOneClickOpt_Click(object sender, RoutedEventArgs e)
        {
            List<StartupEntry> targets = _allStartupEntries
                .Where(x => !x.IsIgnored && x.IsEnabled &&
                            (x.Recommendation == StartupRecommendation.RecommendDisable ||
                             x.Recommendation == StartupRecommendation.RecommendDelete))
                .ToList();

            if (targets.Count == 0) return;

            if (targets.Any(t => t.RequiresAdmin) && !PrivilegeHelper.IsAdministrator())
            {
                MessageBoxResult ask = MessageBox.Show(
                    "部分系统服务或全局启动项需要管理员权限才能禁用。\n是否仅优化当前用户权限可修改的项目？（也可点击右上角「提权至管理员模式」后一键全部优化）",
                    "提示", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (ask != MessageBoxResult.Yes) return;
            }

            int success = 0;
            foreach (StartupEntry t in targets)
            {
                string msg;
                if (_startupEngine.SetEntryEnabled(t, false, true, out msg))
                    success++;
            }

            TxtTopStatusBanner.Text = string.Format("一键优化完成：已成功禁止 {0} 项非必要开机启动项目", success);
            RefreshStartupCountsAndFilter();
        }

        private void BtnLocateStartup_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            StartupEntry entry = btn != null ? btn.Tag as StartupEntry : null;
            if (entry != null)
            {
                PrivilegeHelper.OpenFileLocation(!string.IsNullOrEmpty(entry.ExecutablePath) ? entry.ExecutablePath : entry.RawCommand);
            }
        }

        private void BtnIgnoreStartup_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            StartupEntry entry = btn != null ? btn.Tag as StartupEntry : null;
            if (entry == null) return;

            entry.IsIgnored = true;
            if (!AppConfig.Current.StartupIgnoredKeys.Contains(entry.UniqueKey))
            {
                AppConfig.Current.StartupIgnoredKeys.Add(entry.UniqueKey);
                AppConfig.SaveSettings();
            }
            RefreshStartupCountsAndFilter();
        }

        private void BtnDeleteStartup_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            StartupEntry entry = btn != null ? btn.Tag as StartupEntry : null;
            if (entry == null) return;

            if (MessageBox.Show(
                string.Format("确定永久删除启动项 [{0}] 吗？\n（删除后无法一键恢复；若仅需临时关闭，请使用左侧开关禁止启动）", entry.Name),
                "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                return;
            }

            string msg;
            if (_startupEngine.DeleteEntry(entry, out msg))
            {
                _allStartupEntries.Remove(entry);
                TxtTopStatusBanner.Text = msg;
                RefreshStartupCountsAndFilter();
            }
            else
            {
                MessageBox.Show(msg, "删除失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void BtnStartupIgnoreArea_Click(object sender, RoutedEventArgs e)
        {
            _currentDrawerMode = DrawerMode.StartupIgnore;
            TxtDrawerTitle.Text = "启动项管理 - 忽略区";
            BtnDrawerClearAll.Content = "全部取消忽略";

            _drawerRows.Clear();
            foreach (string key in AppConfig.Current.StartupIgnoredKeys)
            {
                StartupEntry match = _allStartupEntries.FirstOrDefault(x => string.Equals(x.UniqueKey, key, StringComparison.OrdinalIgnoreCase));
                _drawerRows.Add(new DrawerRowItem
                {
                    Key = key,
                    Title = match != null ? match.Name : key,
                    Subtitle = match != null ? match.LocationLabel : key,
                    ActionLabel = "取消忽略"
                });
            }
            ModalDrawerOverlay.Visibility = Visibility.Visible;
        }

        private void BtnStartupHistory_Click(object sender, RoutedEventArgs e)
        {
            _currentDrawerMode = DrawerMode.StartupHistory;
            TxtDrawerTitle.Text = "启动项优化操作记录（支持随时恢复原状态）";
            BtnDrawerClearAll.Content = "清空历史记录";

            _drawerRows.Clear();
            foreach (StartupHistoryRecord rec in _startupEngine.History)
            {
                _drawerRows.Add(new DrawerRowItem
                {
                    Key = rec.UniqueKey,
                    Title = string.Format("[{0}] {1} — {2}", rec.CategoryText, rec.Name, rec.ActionSummary),
                    Subtitle = "操作时间：" + rec.TimeText,
                    ActionLabel = "恢复原状",
                    Payload = rec
                });
            }
            ModalDrawerOverlay.Visibility = Visibility.Visible;
        }

        // ======================= 模块 2：弹窗拦截（含截图拦截 & 窗口记录） =======================

        public void LaunchScreenshotPopupPicker()
        {
            if (_app.PopupEngine.IsPickerActive) return;

            bool wasMainWindowVisible = IsVisible && WindowState != WindowState.Minimized;
            IntPtr mainHwnd = new WindowInteropHelper(this).Handle;

            if (wasMainWindowVisible)
            {
                Hide();
                // 留出 200ms 让主窗口动画消失，以便冻结干净的桌面弹窗画面
                Thread.Sleep(200);
            }

            PopupPickerWindow picker = new PopupPickerWindow(_app.PopupEngine, mainHwnd);
            bool? ok = picker.ShowDialog();

            if (wasMainWindowVisible)
            {
                Show();
                Activate();
            }

            if (ok == true && picker.PickedWindow != null)
            {
                InspectedWindowInfo target = picker.PickedWindow;

                if (picker.WantsAdvancedDialog)
                {
                    Show();
                    Activate();
                    SwitchToTab(2);

                    PopupRuleDialog dlg = new PopupRuleDialog(target, null);
                    dlg.Owner = this;
                    if (dlg.ShowDialog() == true && dlg.ResultRule != null)
                    {
                        _app.PopupEngine.AddOrUpdateRule(dlg.ResultRule);
                        if (NativeMethods.IsWindow(target.Hwnd))
                            _app.PopupEngine.ExecuteIntercept(target.Hwnd, target, dlg.ResultRule);
                        TxtTopStatusBanner.Text = "已通过截图拦截添加规则并封杀弹窗：" + dlg.ResultRule.Name;
                    }
                }
                else if (picker.QuickCreatedRule != null)
                {
                    _app.PopupEngine.AddOrUpdateRule(picker.QuickCreatedRule);
                    if (NativeMethods.IsWindow(target.Hwnd))
                        _app.PopupEngine.ExecuteIntercept(target.Hwnd, target, picker.QuickCreatedRule);

                    TxtTopStatusBanner.Text = "截图拦截成功！已立即拦截并记住规则：" + picker.QuickCreatedRule.Name;
                    _app.Tray.ShowNotification(
                        "截图拦截已生效",
                        string.Format("已拦截 [{0}]，今后再次弹出将自动静默关闭。", picker.QuickCreatedRule.Name),
                        System.Windows.Forms.ToolTipIcon.Info);
                }

                RefreshPopupAllViews();
            }
        }

        private void BtnLaunchPicker_Click(object sender, RoutedEventArgs e)
        {
            LaunchScreenshotPopupPicker();
        }

        public void OnRealtimePopupBlocked(PopupRule rule, PopupWindowRecord rec)
        {
            RefreshPopupAllViews();
            TxtTopStatusBanner.Text = string.Format("刚刚自动拦截弹窗：{0} ({1})", rule.Name, rec.ProcessName);
        }

        public void OnRealtimeWindowRecorded(PopupWindowRecord rec)
        {
            if (PagePopup.Visibility == Visibility.Visible)
            {
                RefreshPopupAllViews();
            }
        }

        private void RefreshPopupAllViews()
        {
            if (_app.PopupEngine == null || TxtPopupHeadline == null) return;

            TxtPopupHeadline.Text = string.Format("已为您累计拦截 {0} 次烦人弹窗", _app.PopupEngine.TotalBlockedCount);
            TabPopupRules.Content = string.Format("拦截规则库 ({0})", _app.PopupEngine.Rules.Count);
            TabPopupRecords.Content = string.Format("窗口记录 · 一闪而过快照 ({0})", _app.PopupEngine.WindowRecords.Count);

            RefreshPopupRulesList();
            RefreshPopupRecordsList();
        }

        private void RefreshPopupRulesView(object sender, RoutedEventArgs e)
        {
            RefreshPopupRulesList();
        }

        private void TbPopupRuleSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            RefreshPopupRulesList();
        }

        private void RefreshPopupRulesList()
        {
            if (!_isUiReady || _app.PopupEngine == null || ChkHideUntriggeredRules == null || TbPopupRuleSearch == null) return;
            bool hideZero = ChkHideUntriggeredRules.IsChecked == true;
            string kw = (TbPopupRuleSearch.Text ?? "").Trim();

            _filteredPopupRules.Clear();
            foreach (PopupRule r in _app.PopupEngine.Rules)
            {
                if (hideZero && r.BlockCount <= 0) continue;
                if (!string.IsNullOrEmpty(kw))
                {
                    string hay = (r.Name + " " + r.ProcessName + " " + r.ClassName + " " + r.TitleKeyword);
                    if (hay.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0) continue;
                }
                _filteredPopupRules.Add(r);
            }
        }

        private void RefreshPopupRecordsList()
        {
            if (!_isUiReady || _app.PopupEngine == null || CbRecordDaysFilter == null || CbRecordPosFilter == null) return;

            int daysFilter = 0;
            ComboBoxItem dayItem = CbRecordDaysFilter.SelectedItem as ComboBoxItem;
            if (dayItem != null) int.TryParse(Convert.ToString(dayItem.Tag), out daysFilter);

            int posFilter = -1;
            ComboBoxItem posItem = CbRecordPosFilter.SelectedItem as ComboBoxItem;
            if (posItem != null) int.TryParse(Convert.ToString(posItem.Tag), out posFilter);

            DateTime cutoff = daysFilter > 0 ? DateTime.Now.AddDays(-daysFilter) : DateTime.MinValue;

            _filteredPopupRecords.Clear();
            foreach (PopupWindowRecord rec in _app.PopupEngine.WindowRecords)
            {
                if (daysFilter > 0 && new DateTime(rec.TimestampTicks) < cutoff) continue;
                if (posFilter >= 0 && (int)rec.Region != posFilter) continue;
                _filteredPopupRecords.Add(rec);
            }

            if (EmptyPopupRecordHint != null)
                EmptyPopupRecordHint.Visibility = _filteredPopupRecords.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void PopupSubTab_Changed(object sender, RoutedEventArgs e)
        {
            if (!_isUiReady || ViewPopupRules == null || ViewPopupRecords == null) return;
            bool showRules = TabPopupRules.IsChecked == true;
            ViewPopupRules.Visibility = showRules ? Visibility.Visible : Visibility.Collapsed;
            ToolbarPopupRules.Visibility = showRules ? Visibility.Visible : Visibility.Collapsed;

            ViewPopupRecords.Visibility = showRules ? Visibility.Collapsed : Visibility.Visible;
            ToolbarPopupRecords.Visibility = showRules ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ChkPopupAutoEnable_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressUiEvents) return;
            AppConfig.Current.AutoBlockPopups = ChkPopupAutoEnable.IsChecked == true;
            AppConfig.SaveSettings();
            RefreshGlobalToggleStates();
        }

        private void ChkEnableWindowRecord_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressUiEvents) return;
            AppConfig.Current.RecordTransientWindows = ChkEnableWindowRecord.IsChecked == true;
            AppConfig.SaveSettings();
        }

        private void PopupRecordFilter_Changed(object sender, SelectionChangedEventArgs e)
        {
            RefreshPopupRecordsList();
        }

        private void BtnAddManualPopupRule_Click(object sender, RoutedEventArgs e)
        {
            PopupRuleDialog dlg = new PopupRuleDialog(null, null);
            dlg.Owner = this;
            if (dlg.ShowDialog() == true && dlg.ResultRule != null)
            {
                _app.PopupEngine.AddOrUpdateRule(dlg.ResultRule);
                RefreshPopupAllViews();
            }
        }

        private void ChkSinglePopupRule_Click(object sender, RoutedEventArgs e)
        {
            _app.PopupEngine.SaveRules();
        }

        private void BtnEditPopupRule_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            PopupRule rule = btn != null ? btn.Tag as PopupRule : null;
            if (rule == null) return;

            PopupRuleDialog dlg = new PopupRuleDialog(null, rule);
            dlg.Owner = this;
            if (dlg.ShowDialog() == true)
            {
                _app.PopupEngine.SaveRules();
                RefreshPopupAllViews();
            }
        }

        private void BtnLocatePopupRule_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            PopupRule rule = btn != null ? btn.Tag as PopupRule : null;
            if (rule == null) return;

            if (!string.IsNullOrWhiteSpace(rule.ExecutablePath) && File.Exists(rule.ExecutablePath))
            {
                PrivilegeHelper.OpenFileLocation(rule.ExecutablePath);
            }
            else
            {
                MessageBox.Show("该内置通用规则通过进程名 (" + rule.ProcessName + ") 匹配，尚未绑定具体本地文件路径。",
                    "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void BtnDeletePopupRule_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            PopupRule rule = btn != null ? btn.Tag as PopupRule : null;
            if (rule == null) return;

            if (MessageBox.Show("确定删除规则 [" + rule.Name + "] 吗？", "确认删除",
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                _app.PopupEngine.DeleteRule(rule);
                RefreshPopupAllViews();
            }
        }

        private void BtnCleanInvalidRules_Click(object sender, RoutedEventArgs e)
        {
            int removed = _app.PopupEngine.CleanInvalidCustomRules();
            RefreshPopupAllViews();
            MessageBox.Show(removed > 0
                ? string.Format("已清理 {0} 条目标软件已卸载的无效自定义规则。", removed)
                : "当前所有拦截规则均有效，无需清理。",
                "清理完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void BtnBlockFromRecord_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            PopupWindowRecord rec = btn != null ? btn.Tag as PopupWindowRecord : null;
            if (rec == null) return;

            InspectedWindowInfo picked = new InspectedWindowInfo
            {
                ProcessName = rec.ProcessName,
                ExecutablePath = rec.ExecutablePath,
                Title = rec.WindowTitle,
                ClassName = rec.ClassName,
                Width = rec.Width,
                Height = rec.Height,
                Region = rec.Region,
                SnapshotPath = rec.SnapshotPath
            };

            PopupRuleDialog dlg = new PopupRuleDialog(picked, null);
            dlg.Owner = this;
            if (dlg.ShowDialog() == true && dlg.ResultRule != null)
            {
                _app.PopupEngine.AddOrUpdateRule(dlg.ResultRule);
                TabPopupRules.IsChecked = true;
                RefreshPopupAllViews();
                TxtTopStatusBanner.Text = "已从历史快照成功添加拦截规则：" + dlg.ResultRule.Name;
            }
        }

        private void BtnLocateRecord_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            PopupWindowRecord rec = btn != null ? btn.Tag as PopupWindowRecord : null;
            if (rec != null && !string.IsNullOrEmpty(rec.ExecutablePath))
            {
                PrivilegeHelper.OpenFileLocation(rec.ExecutablePath);
            }
        }

        private void BtnDeleteRecord_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            PopupWindowRecord rec = btn != null ? btn.Tag as PopupWindowRecord : null;
            if (rec != null)
            {
                _app.PopupEngine.DeleteWindowRecord(rec);
                RefreshPopupAllViews();
            }
        }

        private void BtnClearPopupRecords_Click(object sender, RoutedEventArgs e)
        {
            if (_app.PopupEngine.WindowRecords.Count == 0) return;
            if (MessageBox.Show("确定清空所有窗口快照记录吗？", "确认清空",
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                _app.PopupEngine.ClearAllWindowRecords();
                RefreshPopupAllViews();
            }
        }

        // ======================= 模块 3：断网修复 =======================

        private void BtnNetCheck_Click(object sender, RoutedEventArgs e)
        {
            if (_isNetBusy) return;

            _isNetBusy = true;
            _netCts = new CancellationTokenSource();
            CancellationToken token = _netCts.Token;

            BtnNetCheck.IsEnabled = false;
            BtnNetRepair.IsEnabled = false;
            PbNetProgress.Visibility = Visibility.Visible;
            PbNetProgress.Value = 5;
            TxtNetHeadline.Text = "正在全面检查网络配置与连通状态，请稍候...";

            List<NetworkDiagItem> listCopy = _netDiagItems.ToList();

            Task.Run(delegate()
            {
                _netEngine.RunFullDiagnosis(
                    listCopy,
                    delegate(NetworkDiagItem item, Action updateAct)
                    {
                        Dispatcher.Invoke(updateAct);
                    },
                    delegate(int pct)
                    {
                        Dispatcher.BeginInvoke(new Action(delegate()
                        {
                            PbNetProgress.Value = pct;
                            TxtNetSubtitle.Text = string.Format("正在诊断网络模块，已完成 {0}%", pct);
                        }));
                    },
                    token);

                Dispatcher.BeginInvoke(new Action(delegate()
                {
                    _isNetBusy = false;
                    BtnNetCheck.IsEnabled = true;
                    BtnNetCheck.Content = "重新检查";
                    PbNetProgress.Visibility = Visibility.Collapsed;

                    int anomalyCount = _netDiagItems.Count(x => x.State == NetDiagState.Anomaly);
                    int manualCount = _netDiagItems.Count(x => x.State == NetDiagState.ManualRequired);
                    int ignoredCount = _netDiagItems.Count(x => x.State == NetDiagState.Ignored);

                    if (anomalyCount > 0)
                    {
                        TxtNetHeadline.Text = string.Format("共发现 {0} 项可自动修复的网络异常", anomalyCount);
                        TxtNetSubtitle.Text = string.Format("建议点击右侧「立即修复」自动恢复网络（已忽略 {0} 项）", ignoredCount);
                        BtnNetRepair.IsEnabled = true;
                    }
                    else if (manualCount > 0)
                    {
                        TxtNetHeadline.Text = "检测到物理连接未就绪，请按提示检查网线或 Wi-Fi";
                        TxtNetSubtitle.Text = "请确认路由器电源开启、网线插紧或已连接上可用 Wi-Fi 热点";
                        BtnNetRepair.IsEnabled = false;
                    }
                    else
                    {
                        TxtNetHeadline.Text = "检查完成，未发现网络异常问题";
                        TxtNetSubtitle.Text = "您当前的本机网络配置、代理状态、DNS 解析及互联网链路均正常";
                        BtnNetRepair.IsEnabled = false;
                    }
                }));
            });
        }

        private void BtnNetRepair_Click(object sender, RoutedEventArgs e)
        {
            if (_isNetBusy) return;
            List<NetworkDiagItem> anomalies = _netDiagItems.Where(x => x.State == NetDiagState.Anomaly || x.State == NetDiagState.RepairFailed).ToList();
            if (anomalies.Count == 0) return;

            if (anomalies.Any(a => a.RequiresAdminForRepair) && !PrivilegeHelper.IsAdministrator())
            {
                MessageBoxResult r = MessageBox.Show(
                    "部分网络异常项（如网卡启用、HOSTS 还原、Winsock 重置）需要管理员权限。\n是否立即点击右上角提权运行？\n（选「是」立即提权重启至断网修复页；选「否」先尝试修复无需提权的项目如系统代理与 DNS 缓存）",
                    "管理员权限提示", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (r == MessageBoxResult.Yes)
                {
                    if (PrivilegeHelper.RestartAsAdministrator("--tab=3"))
                        _app.ExitApplicationCompletely();
                    return;
                }
            }

            _isNetBusy = true;
            _netCts = new CancellationTokenSource();
            CancellationToken token = _netCts.Token;
            BtnNetCheck.IsEnabled = false;
            BtnNetRepair.IsEnabled = false;
            PbNetProgress.Visibility = Visibility.Visible;
            TxtNetHeadline.Text = "正在修复网络问题，请稍候...";

            List<NetworkDiagItem> listCopy = _netDiagItems.ToList();

            Task.Run(delegate()
            {
                bool needReboot;
                bool allOk = _netEngine.RepairItems(
                    listCopy,
                    delegate(NetworkDiagItem item, Action act) { Dispatcher.Invoke(act); },
                    delegate(int cur, int total)
                    {
                        Dispatcher.BeginInvoke(new Action(delegate()
                        {
                            PbNetProgress.Value = (cur * 100) / Math.Max(1, total);
                            TxtNetSubtitle.Text = string.Format("正在修复第 {0} / {1} 项网络异常...", cur, total);
                        }));
                    },
                    token,
                    out needReboot);

                Dispatcher.BeginInvoke(new Action(delegate()
                {
                    _isNetBusy = false;
                    BtnNetCheck.IsEnabled = true;
                    PbNetProgress.Visibility = Visibility.Collapsed;

                    TxtNetHeadline.Text = allOk ? "网络异常修复完成！" : "部分项目已修复（受权限或硬件限制的项目请查看列表说明）";
                    TxtNetSubtitle.Text = needReboot
                        ? "协议栈已重置，部分项目需重启电脑后彻底生效；您可先点击「立即验证网络」测试联网"
                        : "建议您点击「立即验证网络」，查看网页访问是否已恢复正常";
                    BtnNetRepair.IsEnabled = _netDiagItems.Any(x => x.State == NetDiagState.RepairFailed);
                }));
            });
        }

        private void BtnNetVerify_Click(object sender, RoutedEventArgs e)
        {
            TxtNetSubtitle.Text = "正在实测本地网关、阿里/腾讯公共节点与 HTTP 网页连通延迟...";
            BtnNetVerify.IsEnabled = false;

            Task.Run(delegate()
            {
                NetworkVerifyResult vr = _netEngine.VerifyNetworkNow();
                Dispatcher.BeginInvoke(new Action(delegate()
                {
                    BtnNetVerify.IsEnabled = true;
                    TxtNetHeadline.Text = vr.AllHealthy ? "✓ 网络连通验证通过！" : "⚠ 网络连通仍然受阻";
                    TxtNetSubtitle.Text = vr.OverallSummary + "  |  " + vr.ActiveAdapterSummary;
                }));
            });
        }

        private void BtnToggleNetIgnore_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            NetworkDiagItem item = btn != null ? btn.Tag as NetworkDiagItem : null;
            if (item == null || !item.CanIgnore)
            {
                MessageBox.Show("网络硬件基础项不可忽略。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (item.IsIgnored)
            {
                item.IsIgnored = false;
                AppConfig.Current.NetworkIgnoredIds.RemoveAll(x => string.Equals(x, item.Id, StringComparison.OrdinalIgnoreCase));
                if (item.State == NetDiagState.Ignored) item.State = NetDiagState.Pending;
            }
            else
            {
                item.IsIgnored = true;
                if (!AppConfig.Current.NetworkIgnoredIds.Contains(item.Id))
                    AppConfig.Current.NetworkIgnoredIds.Add(item.Id);
                item.State = NetDiagState.Ignored;
            }
            AppConfig.SaveSettings();
            BtnNetRepair.IsEnabled = _netDiagItems.Any(x => x.State == NetDiagState.Anomaly);
        }

        private void BtnQuickClearProxy_Click(object sender, RoutedEventArgs e)
        {
            string msg;
            NetworkRepairEngine.ClearResidualSystemProxy(out msg);
            TxtTopStatusBanner.Text = msg;
            MessageBox.Show(msg, "代理清理完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void BtnQuickFlushDns_Click(object sender, RoutedEventArgs e)
        {
            string msg;
            NetworkRepairEngine.FlushDnsCache(out msg);
            TxtTopStatusBanner.Text = msg;
            MessageBox.Show(msg, "DNS 刷新完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void BtnQuickOpenHosts_Click(object sender, RoutedEventArgs e)
        {
            string hosts = Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts");
            try
            {
                Process.Start("notepad.exe", "\"" + hosts + "\"");
            }
            catch (Exception ex)
            {
                MessageBox.Show("无法打开 HOSTS 文件：" + ex.Message, "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void BtnQuickOpenNcpa_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("ncpa.cpl") { UseShellExecute = true });
            }
            catch { }
        }

        // ======================= 模块 4：开机自启与设置 =======================

        private void ChkAutoStart_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressUiEvents) return;
            CheckBox cb = sender as CheckBox;
            bool enable = cb != null && cb.IsChecked == true;

            string msg;
            bool ok = AutoStartSelfManager.SetAutoStart(enable, out msg);
            RefreshGlobalToggleStates();
            TxtTopStatusBanner.Text = msg;
            if (!ok)
            {
                MessageBox.Show(msg, "开机自启设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void ChkSettingsOption_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressUiEvents) return;
            AppConfig.Current.MinimizeToTrayOnClose = ChkMinimizeOnClose.IsChecked == true;
            AppConfig.Current.ShowTrayBalloonOnBlock = ChkBalloonOnBlock.IsChecked == true;
            AppConfig.SaveSettings();
        }

        private void CbKeepRecordDays_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressUiEvents) return;
            ComboBoxItem item = CbKeepRecordDays.SelectedItem as ComboBoxItem;
            int days;
            if (item != null && int.TryParse(Convert.ToString(item.Tag), out days))
            {
                AppConfig.Current.WindowRecordKeepDays = days;
                AppConfig.SaveSettings();
            }
        }

        private void BtnCreateDesktopShortcut_Click(object sender, RoutedEventArgs e)
        {
            if (ShortcutHelper.CreateDesktopShortcut("清绒工具箱", "垃圾清理 · 启动项管理 · 弹窗拦截 · 断网修复"))
            {
                MessageBox.Show("已在桌面成功创建「清绒工具箱」快捷方式！", "成功", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show("创建桌面快捷方式失败。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void BtnOpenBackupFolder_Click(object sender, RoutedEventArgs e)
        {
            AppConfig.EnsureDirectories();
            PrivilegeHelper.OpenFileLocation(AppConfig.DataDir);
        }

        // ======================= 通用抽屉（忽略区 / 优化历史）操作 =======================

        private void BtnCloseDrawer_Click(object sender, RoutedEventArgs e)
        {
            ModalDrawerOverlay.Visibility = Visibility.Collapsed;
        }

        private void BtnDrawerItemAction_Click(object sender, RoutedEventArgs e)
        {
            Button btn = sender as Button;
            DrawerRowItem row = btn != null ? btn.Tag as DrawerRowItem : null;
            if (row == null) return;

            if (_currentDrawerMode == DrawerMode.JunkIgnore)
            {
                AppConfig.Current.JunkIgnoredIds.RemoveAll(x => string.Equals(x, row.Key, StringComparison.OrdinalIgnoreCase));
                AppConfig.SaveSettings();
                _drawerRows.Remove(row);
                RefreshJunkIgnoreCount();
            }
            else if (_currentDrawerMode == DrawerMode.StartupIgnore)
            {
                AppConfig.Current.StartupIgnoredKeys.RemoveAll(x => string.Equals(x, row.Key, StringComparison.OrdinalIgnoreCase));
                AppConfig.SaveSettings();
                StartupEntry match = _allStartupEntries.FirstOrDefault(x => string.Equals(x.UniqueKey, row.Key, StringComparison.OrdinalIgnoreCase));
                if (match != null) match.IsIgnored = false;
                _drawerRows.Remove(row);
                RefreshStartupCountsAndFilter();
            }
            else if (_currentDrawerMode == DrawerMode.StartupHistory)
            {
                StartupHistoryRecord rec = row.Payload as StartupHistoryRecord;
                if (rec != null)
                {
                    StartupEntry match = _allStartupEntries.FirstOrDefault(x => string.Equals(x.UniqueKey, rec.UniqueKey, StringComparison.OrdinalIgnoreCase));
                    if (match != null)
                    {
                        string msg;
                        if (_startupEngine.SetEntryEnabled(match, rec.PreviousEnabledState, false, out msg))
                        {
                            _startupEngine.History.Remove(rec);
                            AppConfig.SaveJson(Path.Combine(AppConfig.DataDir, "startup_history.json"), _startupEngine.History);
                            _drawerRows.Remove(row);
                            RefreshStartupCountsAndFilter();
                            TxtTopStatusBanner.Text = "已恢复启动项原状态：" + match.Name;
                        }
                        else
                        {
                            MessageBox.Show(msg, "恢复失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                        }
                    }
                    else
                    {
                        MessageBox.Show("未在当前启动项列表中找到该项目（可能已被卸载或需开启「显示微软系统项」）。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                }
            }
        }

        private void BtnDrawerClearAll_Click(object sender, RoutedEventArgs e)
        {
            if (_currentDrawerMode == DrawerMode.JunkIgnore)
            {
                AppConfig.Current.JunkIgnoredIds.Clear();
                AppConfig.SaveSettings();
                _drawerRows.Clear();
                RefreshJunkIgnoreCount();
            }
            else if (_currentDrawerMode == DrawerMode.StartupIgnore)
            {
                AppConfig.Current.StartupIgnoredKeys.Clear();
                AppConfig.SaveSettings();
                foreach (StartupEntry s in _allStartupEntries) s.IsIgnored = false;
                _drawerRows.Clear();
                RefreshStartupCountsAndFilter();
            }
            else if (_currentDrawerMode == DrawerMode.StartupHistory)
            {
                _startupEngine.History.Clear();
                AppConfig.SaveJson(Path.Combine(AppConfig.DataDir, "startup_history.json"), _startupEngine.History);
                _drawerRows.Clear();
                RefreshStartupCountsAndFilter();
            }
        }
    }
}

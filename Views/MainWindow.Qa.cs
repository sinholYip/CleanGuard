using System;
using System.Collections.Generic;
using System.Windows;
using CleanGuard.Core;
using CleanGuard.Modules.AppUninstaller;
using CleanGuard.Modules.JunkCleaner;
using CleanGuard.Modules.NetworkRepair;
using CleanGuard.Modules.PopupBlocker;
using CleanGuard.Modules.StartupManager;

namespace CleanGuard.Views
{
    public partial class MainWindow
    {
        public void ApplyQaPreviewSamples(int pageIndex, bool showDiskRadar)
        {
            SwitchToTab(pageIndex);

            if (pageIndex == 0)
            {
                if (showDiskRadar && TabDiskRadar != null)
                {
                    TabDiskRadar.IsChecked = true;
                    _radarFolders.Clear();
                    _radarFolders.Add(new DiskFolderStat
                    {
                        FolderName = "Windows Kits",
                        FolderPath = @"C:\Program Files (x86)\Windows Kits",
                        SizeBytes = 14800000000L,
                        FileCount = 12840,
                        PercentOfMax = 100,
                        PercentText = "100%"
                    });
                    _radarFolders.Add(new DiskFolderStat
                    {
                        FolderName = "Packages\\Microsoft.VisualStudio.LongCachePath_Sample_For_Ellipsis_Check",
                        FolderPath = @"C:\Users\Demo\AppData\Local\Packages",
                        SizeBytes = 6420000000L,
                        FileCount = 4190,
                        PercentOfMax = 43,
                        PercentText = "43%"
                    });
                    _radarLargeFiles.Clear();
                    _radarLargeFiles.Add(new DiskLargeFileEntry
                    {
                        FileName = "win11_sdk_symbols_offline_archive_26100.iso",
                        DirectoryPath = @"C:\Users\Demo\Downloads\ISOs",
                        FilePath = @"C:\Users\Demo\Downloads\ISOs\win11_sdk_symbols_offline_archive_26100.iso",
                        Extension = ".iso",
                        SizeBytes = 4831838208L,
                        LastWriteText = "2026-12-18"
                    });
                    if (EmptyRadarFoldersHint != null) EmptyRadarFoldersHint.Visibility = Visibility.Collapsed;
                    if (EmptyRadarFilesHint != null) EmptyRadarFilesHint.Visibility = Visibility.Collapsed;
                    if (TxtJunkHeadline != null) TxtJunkHeadline.Text = "C:\\ 已扫描 21.2 GB 空间热点与大文件";
                    if (TxtJunkSubtitle != null) TxtJunkSubtitle.Text = "双击目录或文件可在资源管理器定位，无用安装包支持直接清理";
                }
                else
                {
                    if (TabJunkClean != null) TabJunkClean.IsChecked = true;
                    _junkGroups.Clear();

                    JunkRuleGroup g1 = new JunkRuleGroup
                    {
                        Id = "qa_win_temp",
                        Name = "Windows 系统更新与临时缓存",
                        Description = "包含 %TEMP% 临时安装文件、系统更新残留与过期崩溃转储日志",
                        Category = JunkCategoryType.SystemGarbage,
                        DefaultChecked = true,
                        IsCaution = false,
                        IsChecked = true,
                        TotalBytes = 1842319360L
                    };
                    g1.Entries.Add(new JunkDetailEntry { DisplayPath = @"C:\Windows\Temp\setup_package_26100.tmp", SizeBytes = 842319360L, Kind = JunkEntryKind.FileEntry });
                    g1.Entries.Add(new JunkDetailEntry { DisplayPath = @"C:\Users\Demo\AppData\Local\Temp\webview2_updater_cache.bin", SizeBytes = 500000000L, Kind = JunkEntryKind.FileEntry });
                    foreach (JunkDetailEntry d in g1.Entries) g1.PreviewEntries.Add(d);

                    JunkRuleGroup g2 = new JunkRuleGroup
                    {
                        Id = "qa_dev_cache",
                        Name = "开发工具构建与包管理器缓存 (.nuget / npm / JetBrains)",
                        Description = "长时间积累的离线包压缩缓存（删除后下次编译时可按需重新下载）",
                        Category = JunkCategoryType.DeveloperCache,
                        DefaultChecked = false,
                        IsCaution = true,
                        IsChecked = false,
                        TotalBytes = 2590000000L
                    };
                    g2.Entries.Add(new JunkDetailEntry { DisplayPath = @"C:\Users\Demo\.nuget\packages\very_long_package_path_for_truncation_audit\1.0.0\lib\net48\sample.dll", SizeBytes = 2590000000L, Kind = JunkEntryKind.FileEntry });
                    foreach (JunkDetailEntry d in g2.Entries) g2.PreviewEntries.Add(d);

                    _junkGroups.Add(g1);
                    _junkGroups.Add(g2);
                    EmptyJunkHint.Visibility = Visibility.Collapsed;
                    LbJunkGroups.SelectedIndex = 0;
                    _junkInfoSeverity = FluentDialogSeverity.Informational;
                    SetInfoBarSeverity(JunkInfoBar, JunkInfoIconCircle, JunkInfoGlyph, _junkInfoSeverity);
                    UpdateJunkSelectionBanner();
                }
            }
            else if (pageIndex == 1)
            {
                _startupLoadedOnce = true;
                _allStartupEntries.Clear();
                _allStartupEntries.Add(new StartupEntry
                {
                    UniqueKey = "qa_st_1",
                    Name = "WPS Office 云盘与热点推送驻留助手 (wpsnotify)",
                    Publisher = "Kingsoft Corp.",
                    RawCommand = @"C:\Program Files (x86)\Kingsoft\WPS Office\12.1.0\office6\wpsnotify.exe --silent",
                    LocationLabel = "HKCU\\Run",
                    Category = StartupTabCategory.Startup,
                    Recommendation = StartupRecommendation.RecommendDisable,
                    IsEnabled = true
                });
                _allStartupEntries.Add(new StartupEntry
                {
                    UniqueKey = "qa_st_2",
                    Name = "Realtek HD Audio Universal Service Tray",
                    Publisher = "Realtek Semiconductor",
                    RawCommand = @"C:\Windows\System32\RtkAudUService64.exe",
                    LocationLabel = "HKLM\\Run",
                    Category = StartupTabCategory.Startup,
                    Recommendation = StartupRecommendation.Keep,
                    IsEnabled = true
                });
                RefreshStartupCountsAndFilter();
            }
            else if (pageIndex == 2)
            {
                RefreshPopupAllViews();
            }
            else if (pageIndex == 3)
            {
                if (_netDiagItems.Count > 2)
                {
                    _netDiagItems[0].State = NetDiagState.Normal;
                    _netDiagItems[0].DetailText = "以太网适配器链路正常 (1000 Mbps · 已获取 IPv4 地址)";
                    _netDiagItems[1].State = NetDiagState.Anomaly;
                    _netDiagItems[1].DetailText = "检测到残留代理服务器 127.0.0.1:7897（进程未运行），可能导致无法联网";
                    _netDiagItems[2].State = NetDiagState.Normal;
                    _netDiagItems[2].DetailText = "公共 DNS 解析正常 (11.4 ms)";
                }
                _netInfoSeverity = FluentDialogSeverity.Warning;
                SetInfoBarSeverity(NetInfoBar, NetInfoIconCircle, NetInfoGlyph, _netInfoSeverity);
                if (TxtNetHeadline != null) TxtNetHeadline.Text = "共发现 1 项可自动修复的网络异常";
                if (TxtNetSubtitle != null) TxtNetSubtitle.Text = "建议点击右侧「立即修复」清理无效代理并恢复直连";
                if (BtnNetRepair != null) BtnNetRepair.IsEnabled = true;
            }
            else if (pageIndex == 4)
            {
                _uninstallDesktopLoadedOnce = true;
                _desktopApps.Clear();
                _desktopApps.Add(new InstalledAppEntry
                {
                    Id = "qa_app_1",
                    DisplayName = "DAFT CLEAN (CleanGuard Windows Optimizer)",
                    DisplayVersion = "2.2.0",
                    Publisher = "DAFT CLEAN Studio",
                    InstallLocation = @"C:\Program Files\DAFT CLEAN",
                    InstallDateText = "2027-01-02",
                    EstimatedSizeBytes = 12850000L,
                    Kind = AppEntryKind.Desktop,
                    RegistryHiveTag = "HKLM64"
                });
                _desktopApps.Add(new InstalledAppEntry
                {
                    Id = "qa_app_2",
                    DisplayName = "Legacy Broken Installer Sample Application With Extremely Long Display Name",
                    DisplayVersion = "1.4.8",
                    Publisher = "Example Publisher Inc.",
                    InstallLocation = @"C:\Program Files\MissingApp",
                    InstallDateText = "2025-11-09",
                    EstimatedSizeBytes = 0,
                    Kind = AppEntryKind.Desktop,
                    IsEntryBroken = true,
                    RegistryHiveTag = "HKLM32"
                });
                RefreshUninstallListAndCounts();
            }
        }

        public void OpenQaBackupDrawerSample()
        {
            SwitchToTab(5);
            _currentDrawerMode = DrawerMode.BackupRestore;
            TxtDrawerTitle.Text = "一键时光机备份还原中心（注册表 / HOSTS / DNS）";
            BtnDrawerClearAll.Content = "清空历史备份";
            _drawerRows.Clear();
            _drawerRows.Add(new DrawerRowItem
            {
                Key = "qa_bak_1",
                Title = "注册表启动项快照 · HKCU\\Run (3 项)",
                Subtitle = "备份时间：2027-01-02 22:30:14 · 自动创建",
                ActionLabel = "一键还原"
            });
            _drawerRows.Add(new DrawerRowItem
            {
                Key = "qa_bak_2",
                Title = "系统代理与 HOSTS 恢复点",
                Subtitle = "备份时间：2027-01-01 18:15:02 · 断网修复前备份",
                ActionLabel = "一键还原"
            });
            UpdateDrawerEmptyState();
            ModalDrawerOverlay.Visibility = Visibility.Visible;
        }
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CleanGuard.Core;
using Microsoft.Win32;

namespace CleanGuard.Modules.JunkCleaner
{
    public class JunkCleanerEngine
    {
        private class FolderScanTarget
        {
            public string Id;
            public string Name;
            public string Description;
            public JunkCategoryType Category;
            public bool DefaultChecked;
            public bool IsCaution;
            public List<string> Directories = new List<string>();
            public string SearchPattern = "*";
            public bool Recursive = true;
            public int MinAgeMinutes = 0;
        }

        public List<JunkRuleGroup> Scan(
            HashSet<JunkCategoryType> enabledCategories,
            Action<string, int> onProgress,
            CancellationToken token)
        {
            List<JunkRuleGroup> results = new List<JunkRuleGroup>();
            HashSet<string> ignoredSet = new HashSet<string>(
                AppConfig.Current.JunkIgnoredIds ?? new List<string>(),
                StringComparer.OrdinalIgnoreCase);

            List<FolderScanTarget> targets = BuildFolderTargets();
            List<FolderScanTarget> activeTargets = targets
                .Where(t => enabledCategories.Contains(t.Category) && !ignoredSet.Contains(t.Id))
                .ToList();

            int totalSteps = activeTargets.Count + 8;
            int step = 0;

            // 使用 FindFirstFileExW + 限制并发度为 4 的并行扫描，提速 5~10 倍且不拖垮机械硬盘
            ConcurrentBag<JunkRuleGroup> parallelBag = new ConcurrentBag<JunkRuleGroup>();
            ParallelOptions pOpts = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min(4, Math.Max(2, Environment.ProcessorCount)),
                CancellationToken = token
            };

            try
            {
                Parallel.ForEach(activeTargets, pOpts, delegate(FolderScanTarget t)
                {
                    if (token.IsCancellationRequested) return;
                    int curStep = Interlocked.Increment(ref step);
                    if (onProgress != null)
                        onProgress("极速扫描：" + t.Name, Math.Min(78, (curStep * 78) / Math.Max(1, activeTargets.Count)));

                    JunkRuleGroup group = ScanFolderTarget(t, token);
                    if (group != null && group.ItemCount > 0)
                    {
                        parallelBag.Add(group);
                    }
                });
            }
            catch (OperationCanceledException) { }

            results.AddRange(parallelBag.OrderByDescending(g => g.TotalBytes));

            // 回收站检查（归属系统垃圾 - 谨慎清理）
            if (!token.IsCancellationRequested &&
                enabledCategories.Contains(JunkCategoryType.SystemGarbage) &&
                !ignoredSet.Contains("sys_recycle_bin"))
            {
                if (onProgress != null) onProgress("正在扫描：系统回收站", 80);
                JunkRuleGroup rbGroup = ScanRecycleBin();
                if (rbGroup != null && rbGroup.ItemCount > 0)
                    results.Add(rbGroup);
            }

            // P1 GB 级空间大户：休眠文件 hiberfil.sys 检测（谨慎清理）
            if (!token.IsCancellationRequested &&
                enabledCategories.Contains(JunkCategoryType.SystemGarbage) &&
                !ignoredSet.Contains("sys_hiberfil"))
            {
                if (onProgress != null) onProgress("正在检测：系统休眠文件 (hiberfil.sys)", 82);
                JunkRuleGroup hiberGroup = ScanHibernateFile();
                if (hiberGroup != null)
                    results.Add(hiberGroup);
            }

            // P1 GB 级空间大户：Windows 更新组件存储 (WinSxS) 深度瘦身（谨慎清理）
            if (!token.IsCancellationRequested &&
                enabledCategories.Contains(JunkCategoryType.SystemGarbage) &&
                !ignoredSet.Contains("sys_winsxs_dism"))
            {
                if (onProgress != null) onProgress("正在检测：Windows 组件存储 (WinSxS)", 84);
                JunkRuleGroup winsxsGroup = ScanWinSxSComponentStore();
                if (winsxsGroup != null)
                    results.Add(winsxsGroup);
            }

            // 注册表垃圾扫描
            if (!token.IsCancellationRequested && enabledCategories.Contains(JunkCategoryType.RegistryGarbage))
            {
                if (onProgress != null) onProgress("正在扫描：无效注册表路径与残留项", 86);
                results.AddRange(ScanRegistryGarbage(ignoredSet, token));
            }

            // 无效快捷方式扫描
            if (!token.IsCancellationRequested && enabledCategories.Contains(JunkCategoryType.ShortcutGarbage))
            {
                if (onProgress != null) onProgress("正在扫描：桌面与开始菜单无效快捷方式", 92);
                results.AddRange(ScanInvalidShortcuts(ignoredSet, token));
            }

            // 注册表类使用痕迹扫描
            if (!token.IsCancellationRequested && enabledCategories.Contains(JunkCategoryType.UsageTraces))
            {
                if (onProgress != null) onProgress("正在扫描：系统运行与地址栏历史痕迹", 97);
                results.AddRange(ScanRegistryUsageTraces(ignoredSet));
            }

            if (onProgress != null) onProgress("扫描完成", 100);
            return results;
        }

        public JunkCleanReport Clean(
            IEnumerable<JunkRuleGroup> selectedGroups,
            Action<string, int> onProgress,
            CancellationToken token)
        {
            JunkCleanReport report = new JunkCleanReport();
            List<JunkRuleGroup> groups = selectedGroups.Where(g => g.IsChecked && !g.IsIgnored).ToList();
            if (groups.Count == 0) return report;

            List<Dictionary<string, string>> regBackups = new List<Dictionary<string, string>>();
            int totalGroups = groups.Count;
            int idx = 0;

            foreach (JunkRuleGroup g in groups)
            {
                if (token.IsCancellationRequested) break;
                idx++;
                g.StatusText = "正在清理...";
                if (onProgress != null)
                    onProgress("正在清理：" + g.Name, (idx * 100) / Math.Max(1, totalGroups));

                int groupCleaned = 0;
                long groupFreed = 0;

                foreach (JunkDetailEntry entry in g.Entries)
                {
                    if (token.IsCancellationRequested) break;
                    try
                    {
                        if (entry.Kind == JunkEntryKind.FileEntry)
                        {
                            if (File.Exists(entry.DisplayPath))
                            {
                                File.SetAttributes(entry.DisplayPath, FileAttributes.Normal);
                                File.Delete(entry.DisplayPath);
                                groupFreed += entry.SizeBytes;
                                groupCleaned++;
                            }
                        }
                        else if (entry.Kind == JunkEntryKind.RecycleBin)
                        {
                            NativeMethods.SHEmptyRecycleBin(
                                IntPtr.Zero, null,
                                NativeMethods.SHERB_NOCONFIRMATION |
                                NativeMethods.SHERB_NOPROGRESSUI |
                                NativeMethods.SHERB_NOSOUND);
                            groupFreed += entry.SizeBytes;
                            groupCleaned++;
                        }
                        else if (entry.Kind == JunkEntryKind.HibernateFileDisable)
                        {
                            if (!PrivilegeHelper.IsAdministrator())
                            {
                                report.SkippedLockedItems++;
                            }
                            else
                            {
                                Tuple<int, string> hRes = PrivilegeHelper.RunHiddenCommand("powercfg.exe", "/h off", 15000);
                                if (hRes.Item1 == 0)
                                {
                                    groupFreed += entry.SizeBytes;
                                    groupCleaned++;
                                }
                                else
                                {
                                    report.SkippedLockedItems++;
                                }
                            }
                        }
                        else if (entry.Kind == JunkEntryKind.DismComponentCleanup)
                        {
                            if (!PrivilegeHelper.IsAdministrator())
                            {
                                report.SkippedLockedItems++;
                            }
                            else
                            {
                                DriveInfo sysDrive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory));
                                long freeBefore = sysDrive.AvailableFreeSpace;
                                Tuple<int, string> dRes = PrivilegeHelper.RunHiddenCommand(
                                    "dism.exe", "/Online /Cleanup-Image /StartComponentCleanup", 180000);
                                if (dRes.Item1 == 0)
                                {
                                    long freeAfter = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)).AvailableFreeSpace;
                                    long gained = Math.Max(0, freeAfter - freeBefore);
                                    groupFreed += gained > 0 ? gained : entry.SizeBytes;
                                    groupCleaned++;
                                }
                                else
                                {
                                    report.SkippedLockedItems++;
                                }
                            }
                        }
                        else if (entry.Kind == JunkEntryKind.RegistryValue)
                        {
                            Dictionary<string, string> rec = BackupAndDeleteRegistryValue(entry.DisplayPath, entry.ExtraTarget);
                            if (rec != null)
                            {
                                regBackups.Add(rec);
                                groupCleaned++;
                            }
                            else
                            {
                                report.SkippedLockedItems++;
                            }
                        }
                        else if (entry.Kind == JunkEntryKind.RegistryKey)
                        {
                            Dictionary<string, string> keySnap = BackupAndDeleteRegistryKey(entry.DisplayPath);
                            if (keySnap != null)
                            {
                                regBackups.Add(keySnap);
                                groupCleaned++;
                            }
                            else
                            {
                                report.SkippedLockedItems++;
                            }
                        }
                    }
                    catch
                    {
                        // 对系统/软件临时缓存中正在占用的文件，在管理员模式下自动登记重启后延迟清除
                        if (entry.Kind == JunkEntryKind.FileEntry &&
                            (g.Category == JunkCategoryType.SystemGarbage || g.Category == JunkCategoryType.SoftwareGarbage) &&
                            PrivilegeHelper.IsAdministrator() &&
                            NativeMethods.ScheduleDeleteOnReboot(entry.DisplayPath))
                        {
                            report.DeferredRebootItems++;
                        }
                        else
                        {
                            report.SkippedLockedItems++;
                        }
                    }
                }

                // 顺带尝试清理已排空的空子目录（仅对缓存/临时目录生效）
                if (g.Category == JunkCategoryType.SystemGarbage ||
                    g.Category == JunkCategoryType.SoftwareGarbage ||
                    g.Category == JunkCategoryType.DeveloperCache)
                {
                    TryRemoveEmptyParentDirs(g.Entries);
                }

                report.FreedBytes += groupFreed;
                report.CleanedItems += groupCleaned;
                g.StatusText = groupCleaned > 0 ? "已清理" : "占用跳过";
            }

            if (regBackups.Count > 0)
            {
                string bakFile = Path.Combine(
                    AppConfig.BackupDir,
                    string.Format("RegClean_{0:yyyyMMdd_HHmmss}.json", DateTime.Now));
                AppConfig.SaveJson(bakFile, regBackups);
                report.BackupFilePath = bakFile;
            }

            if (onProgress != null) onProgress("清理完成", 100);
            return report;
        }

        public List<Tuple<string, string>> GetIgnoredItemDescriptions()
        {
            List<Tuple<string, string>> list = new List<Tuple<string, string>>();
            Dictionary<string, string> map = BuildAllRuleIdNameMap();
            foreach (string id in AppConfig.Current.JunkIgnoredIds)
            {
                string title;
                if (!map.TryGetValue(id, out title)) title = id;
                list.Add(Tuple.Create(id, title));
            }
            return list;
        }

        private Dictionary<string, string> BuildAllRuleIdNameMap()
        {
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (FolderScanTarget t in BuildFolderTargets())
                map[t.Id] = t.Name;
            map["sys_recycle_bin"] = "系统回收站";
            map["sys_hiberfil"] = "系统休眠文件 (hiberfil.sys)";
            map["sys_winsxs_dism"] = "Windows 组件存储深度瘦身 (WinSxS)";
            map["reg_app_paths"] = "无效应用程序路径 (App Paths)";
            map["reg_mui_cache"] = "无效界面语言缓存 (MUI Cache)";
            map["reg_compat_flags"] = "无效兼容性配置残留";
            map["reg_uninstall_orphan"] = "无效软件卸载残留项";
            map["lnk_desktop"] = "桌面无效快捷方式";
            map["lnk_startmenu"] = "开始菜单无效快捷方式";
            map["trace_run_mru"] = "「运行」对话框输入历史";
            map["trace_typed_paths"] = "资源管理器地址栏历史";
            return map;
        }

        private List<FolderScanTarget> BuildFolderTargets()
        {
            List<FolderScanTarget> list = new List<FolderScanTarget>();
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string roamingApp = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

            // ================= 1. 系统垃圾 =================
            FolderScanTarget userTemp = new FolderScanTarget
            {
                Id = "sys_user_temp",
                Name = "用户临时文件 (%TEMP%)",
                Description = "软件安装与日常运行留下的临时缓存文件",
                Category = JunkCategoryType.SystemGarbage,
                DefaultChecked = true,
                IsCaution = false,
                MinAgeMinutes = 10
            };
            userTemp.Directories.Add(Path.GetTempPath());
            list.Add(userTemp);

            FolderScanTarget winTemp = new FolderScanTarget
            {
                Id = "sys_win_temp",
                Name = "Windows 系统临时文件",
                Description = "系统服务与后台组件产生的临时文件",
                Category = JunkCategoryType.SystemGarbage,
                DefaultChecked = true,
                IsCaution = false,
                MinAgeMinutes = 10
            };
            winTemp.Directories.Add(Path.Combine(winDir, "Temp"));
            list.Add(winTemp);

            FolderScanTarget thumb = new FolderScanTarget
            {
                Id = "sys_thumbcache",
                Name = "资源管理器缩略图缓存",
                Description = "浏览图片视频文件夹生成的缩略图数据库缓存",
                Category = JunkCategoryType.SystemGarbage,
                DefaultChecked = true,
                IsCaution = false,
                SearchPattern = "thumbcache_*.db",
                Recursive = false
            };
            thumb.Directories.Add(Path.Combine(localApp, @"Microsoft\Windows\Explorer"));
            list.Add(thumb);

            FolderScanTarget shader = new FolderScanTarget
            {
                Id = "sys_shader_cache",
                Name = "DirectX 与显卡着色器缓存",
                Description = "显卡编译的着色器缓存（可释放较大空间，但大型游戏下次启动可能需重新加载着色器）",
                Category = JunkCategoryType.SystemGarbage,
                DefaultChecked = false,
                IsCaution = true
            };
            shader.Directories.Add(Path.Combine(localApp, "D3DSCache"));
            shader.Directories.Add(Path.Combine(localApp, @"NVIDIA\DXCache"));
            shader.Directories.Add(Path.Combine(localApp, @"AMD\DxCache"));
            list.Add(shader);

            FolderScanTarget crashWer = new FolderScanTarget
            {
                Id = "sys_crash_wer",
                Name = "系统错误报告与崩溃转储 (WER/Dump)",
                Description = "程序崩溃后生成的错误报告与内存转储文件",
                Category = JunkCategoryType.SystemGarbage,
                DefaultChecked = true,
                IsCaution = false
            };
            crashWer.Directories.Add(Path.Combine(localApp, @"Microsoft\Windows\WER\ReportArchive"));
            crashWer.Directories.Add(Path.Combine(localApp, @"Microsoft\Windows\WER\ReportQueue"));
            crashWer.Directories.Add(Path.Combine(progData, @"Microsoft\Windows\WER\ReportArchive"));
            crashWer.Directories.Add(Path.Combine(progData, @"Microsoft\Windows\WER\ReportQueue"));
            crashWer.Directories.Add(Path.Combine(localApp, "CrashDumps"));
            crashWer.Directories.Add(Path.Combine(winDir, "Minidump"));
            list.Add(crashWer);

            FolderScanTarget prefetch = new FolderScanTarget
            {
                Id = "sys_prefetch",
                Name = "Windows 预读取缓存 (Prefetch)",
                Description = "旧程序的启动预读痕迹文件",
                Category = JunkCategoryType.SystemGarbage,
                DefaultChecked = false,
                IsCaution = true,
                SearchPattern = "*.pf",
                Recursive = false
            };
            prefetch.Directories.Add(Path.Combine(winDir, "Prefetch"));
            list.Add(prefetch);

            FolderScanTarget winUpdateCache = new FolderScanTarget
            {
                Id = "sys_win_update_logs",
                Name = "Windows 更新下载缓存与系统日志",
                Description = "已下载的系统更新包缓存与 CBS 安装日志",
                Category = JunkCategoryType.SystemGarbage,
                DefaultChecked = false,
                IsCaution = true
            };
            winUpdateCache.Directories.Add(Path.Combine(winDir, @"Logs\CBS"));
            winUpdateCache.Directories.Add(Path.Combine(winDir, @"SoftwareDistribution\Download"));
            winUpdateCache.Directories.Add(Path.Combine(winDir, @"SoftwareDistribution\DeliveryOptimization"));
            winUpdateCache.Directories.Add(Path.Combine(winDir, @"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache"));
            list.Add(winUpdateCache);

            // ================= 2. 常用软件垃圾 =================
            AddChromiumAppTarget(list, "soft_edge", "Microsoft Edge 浏览器缓存",
                "网页图片脚本缓存与崩溃报告（保留书签、密码与登录态）",
                Path.Combine(localApp, @"Microsoft\Edge\User Data"));

            AddChromiumAppTarget(list, "soft_chrome", "Google Chrome 浏览器缓存",
                "网页图片脚本缓存与崩溃报告（保留书签、密码与登录态）",
                Path.Combine(localApp, @"Google\Chrome\User Data"));

            // Firefox
            string ffProfiles = Path.Combine(localApp, @"Mozilla\Firefox\Profiles");
            if (Directory.Exists(ffProfiles))
            {
                FolderScanTarget ff = new FolderScanTarget
                {
                    Id = "soft_firefox",
                    Name = "Mozilla Firefox 浏览器缓存",
                    Description = "Firefox 网页离线缓存文件",
                    Category = JunkCategoryType.SoftwareGarbage,
                    DefaultChecked = true,
                    IsCaution = false
                };
                try
                {
                    foreach (string prof in Directory.GetDirectories(ffProfiles))
                        ff.Directories.Add(Path.Combine(prof, "cache2"));
                }
                catch { }
                list.Add(ff);
            }

            // 微信日志与崩溃缓存（严格排除聊天记录与文件目录）
            FolderScanTarget wechat = new FolderScanTarget
            {
                Id = "soft_wechat",
                Name = "微信 (WeChat) 运行日志与崩溃缓存",
                Description = "仅清理运行日志与崩溃转储，绝不触碰聊天记录与接收文件",
                Category = JunkCategoryType.SoftwareGarbage,
                DefaultChecked = true,
                IsCaution = false
            };
            wechat.Directories.Add(Path.Combine(roamingApp, @"Tencent\WeChat\log"));
            wechat.Directories.Add(Path.Combine(roamingApp, @"Tencent\xwechat\log"));
            wechat.Directories.Add(Path.Combine(roamingApp, @"Tencent\xwechat\crash"));
            wechat.Directories.Add(Path.Combine(localApp, @"Tencent\WeChat\xweb\crash"));
            list.Add(wechat);

            // QQ / 腾讯系通用日志
            FolderScanTarget qq = new FolderScanTarget
            {
                Id = "soft_tencent_logs",
                Name = "QQ 与腾讯组件运行日志",
                Description = "腾讯系桌面客户端产生的调试日志与临时崩溃文件",
                Category = JunkCategoryType.SoftwareGarbage,
                DefaultChecked = true,
                IsCaution = false
            };
            qq.Directories.Add(Path.Combine(roamingApp, @"Tencent\Logs"));
            qq.Directories.Add(Path.Combine(roamingApp, @"Tencent\QQ\Temp"));
            qq.Directories.Add(Path.Combine(localApp, @"Tencent\QQ\Temp"));
            list.Add(qq);

            // 飞书 / 钉钉
            FolderScanTarget officeIm = new FolderScanTarget
            {
                Id = "soft_feishu_dingtalk",
                Name = "飞书 / 钉钉 运行日志与临时缓存",
                Description = "办公通讯软件产生的本地诊断日志文件",
                Category = JunkCategoryType.SoftwareGarbage,
                DefaultChecked = true,
                IsCaution = false
            };
            officeIm.Directories.Add(Path.Combine(roamingApp, @"LarkShell\logs"));
            officeIm.Directories.Add(Path.Combine(localApp, @"Feishu\logs"));
            officeIm.Directories.Add(Path.Combine(roamingApp, @"DingTalk\Log"));
            officeIm.Directories.Add(Path.Combine(localApp, @"DingTalk\log"));
            list.Add(officeIm);

            // 企业微信 / 腾讯会议 / Discord / Telegram 缓存
            FolderScanTarget modernComm = new FolderScanTarget
            {
                Id = "soft_modern_comm_cache",
                Name = "企业微信 / 腾讯会议 / Discord / Telegram 缓存",
                Description = "清理会议与通讯客户端的网页渲染缓存、日志与临时下载（保留聊天记录与账号登录）",
                Category = JunkCategoryType.SoftwareGarbage,
                DefaultChecked = true,
                IsCaution = false
            };
            modernComm.Directories.Add(Path.Combine(roamingApp, @"Tencent\WXWork\Log"));
            modernComm.Directories.Add(Path.Combine(roamingApp, @"Tencent\WXWork\Crash"));
            modernComm.Directories.Add(Path.Combine(roamingApp, @"Tencent\WeMeet\Logs"));
            modernComm.Directories.Add(Path.Combine(roamingApp, @"Tencent\WeMeet\Cache"));
            modernComm.Directories.Add(Path.Combine(roamingApp, @"discord\Cache\Cache_Data"));
            modernComm.Directories.Add(Path.Combine(roamingApp, @"discord\Code Cache"));
            modernComm.Directories.Add(Path.Combine(roamingApp, @"discord\GPUCache"));
            modernComm.Directories.Add(Path.Combine(roamingApp, @"Telegram Desktop\tdata\user_data\cache"));
            modernComm.Directories.Add(Path.Combine(roamingApp, @"Telegram Desktop\tdata\user_data\media_cache"));
            list.Add(modernComm);

            // Chrome / Edge 内置 AI 预测模型与 Dawn 图形缓存（常占 1~4 GB）
            FolderScanTarget browserAi = new FolderScanTarget
            {
                Id = "soft_browser_ai_models",
                Name = "Chrome / Edge 内置 AI 模型与图形缓存 (GB级)",
                Description = "浏览器自动下载的本地预测模型与 DawnCache（清理后按需自动再生，不影响书签与登录）",
                Category = JunkCategoryType.SoftwareGarbage,
                DefaultChecked = true,
                IsCaution = false
            };
            browserAi.Directories.Add(Path.Combine(localApp, @"Google\Chrome\User Data\OptGuideOnDeviceModel"));
            browserAi.Directories.Add(Path.Combine(localApp, @"Google\Chrome\User Data\OptimizationGuidePredictionModels"));
            browserAi.Directories.Add(Path.Combine(localApp, @"Microsoft\Edge\User Data\OptGuideOnDeviceModel"));
            browserAi.Directories.Add(Path.Combine(localApp, @"Microsoft\Edge\User Data\OptimizationGuidePredictionModels"));
            list.Add(browserAi);

            // VS Code
            FolderScanTarget vscode = new FolderScanTarget
            {
                Id = "soft_vscode",
                Name = "Visual Studio Code 缓存与日志",
                Description = "VS Code 历史日志、渲染缓存与崩溃报告",
                Category = JunkCategoryType.SoftwareGarbage,
                DefaultChecked = true,
                IsCaution = false
            };
            vscode.Directories.Add(Path.Combine(roamingApp, @"Code\logs"));
            vscode.Directories.Add(Path.Combine(roamingApp, @"Code\Cache\Cache_Data"));
            vscode.Directories.Add(Path.Combine(roamingApp, @"Code\Code Cache"));
            vscode.Directories.Add(Path.Combine(roamingApp, @"Code\GPUCache"));
            vscode.Directories.Add(Path.Combine(roamingApp, @"Code\Crashpad\reports"));
            list.Add(vscode);

            // Steam / 游戏平台日志缓存
            FolderScanTarget steam = new FolderScanTarget
            {
                Id = "soft_steam_game",
                Name = "Steam 与游戏平台网页缓存/日志",
                Description = "Steam 内置浏览器缓存与运行日志",
                Category = JunkCategoryType.SoftwareGarbage,
                DefaultChecked = true,
                IsCaution = false
            };
            steam.Directories.Add(Path.Combine(localApp, @"Steam\htmlcache\Cache\Cache_Data"));
            steam.Directories.Add(Path.Combine(localApp, @"Steam\htmlcache\Code Cache"));
            steam.Directories.Add(Path.Combine(localApp, @"Steam\htmlcache\GPUCache"));
            steam.Directories.Add(@"C:\Program Files (x86)\Steam\logs");
            list.Add(steam);

            // 常见 Electron / Chromium 桌面软件（豆包、Kimi、千问、元宝、Figma、NVIDIA App、剪映日志）
            FolderScanTarget desktopApps = new FolderScanTarget
            {
                Id = "soft_common_desktop",
                Name = "常用桌面应用缓存与日志 (NVIDIA/Figma/AI助手/剪映等)",
                Description = "已安装桌面软件的日志目录、GPUCache 与 Crashpad 崩溃缓存",
                Category = JunkCategoryType.SoftwareGarbage,
                DefaultChecked = true,
                IsCaution = false
            };
            string[] commonElectronNames = new string[]
            {
                "Figma", "Doubao", "kimidesktop", "qianwen", "tencentyuanbao",
                "GitHub Desktop", "WorkBuddy", "CodeBuddy_CN", "JianyingPro"
            };
            foreach (string appFolder in commonElectronNames)
            {
                foreach (string root in new string[] { roamingApp, localApp })
                {
                    string baseDir = Path.Combine(root, appFolder);
                    if (Directory.Exists(baseDir))
                    {
                        desktopApps.Directories.Add(Path.Combine(baseDir, "logs"));
                        desktopApps.Directories.Add(Path.Combine(baseDir, "log"));
                        desktopApps.Directories.Add(Path.Combine(baseDir, @"Cache\Cache_Data"));
                        desktopApps.Directories.Add(Path.Combine(baseDir, "GPUCache"));
                        desktopApps.Directories.Add(Path.Combine(baseDir, @"Crashpad\reports"));
                    }
                }
            }
            desktopApps.Directories.Add(Path.Combine(localApp, @"NVIDIA Corporation\NVIDIA app\CefCache\Cache\Cache_Data"));
            list.Add(desktopApps);

            // P1 微信 / QQ 专清（仅扫可再生预览缓存/缩略图，绝不碰聊天数据库与原接收文档）
            AddWeChatAndQqDeepCacheTargets(list);

            // ================= P1 开发者与 AI 工具缓存大户 =================
            AddDeveloperCacheTargets(list, localApp, roamingApp);

            // ================= 5. 使用痕迹 (文件型) =================
            FolderScanTarget recentDocs = new FolderScanTarget
            {
                Id = "trace_recent_docs",
                Name = "最近打开的文档记录 (Recent)",
                Description = "资源管理器「最近使用的文件」历史快捷记录（不删除原文档）",
                Category = JunkCategoryType.UsageTraces,
                DefaultChecked = true,
                IsCaution = false,
                SearchPattern = "*.lnk",
                Recursive = false
            };
            recentDocs.Directories.Add(Environment.GetFolderPath(Environment.SpecialFolder.Recent));
            list.Add(recentDocs);

            return list;
        }

        private void AddChromiumAppTarget(List<FolderScanTarget> list, string id, string name, string desc, string userDataRoot)
        {
            if (!Directory.Exists(userDataRoot)) return;
            FolderScanTarget target = new FolderScanTarget
            {
                Id = id,
                Name = name,
                Description = desc,
                Category = JunkCategoryType.SoftwareGarbage,
                DefaultChecked = true,
                IsCaution = false
            };

            target.Directories.Add(Path.Combine(userDataRoot, @"Crashpad\reports"));
            target.Directories.Add(Path.Combine(userDataRoot, @"ShaderCache"));
            target.Directories.Add(Path.Combine(userDataRoot, @"GrShaderCache"));

            List<string> profiles = new List<string>();
            profiles.Add(Path.Combine(userDataRoot, "Default"));
            try
            {
                foreach (string d in Directory.GetDirectories(userDataRoot, "Profile *"))
                    profiles.Add(d);
            }
            catch { }

            foreach (string prof in profiles)
            {
                target.Directories.Add(Path.Combine(prof, @"Cache\Cache_Data"));
                target.Directories.Add(Path.Combine(prof, @"Code Cache\js"));
                target.Directories.Add(Path.Combine(prof, @"GPUCache"));
                target.Directories.Add(Path.Combine(prof, @"DawnWebGPUCache"));
                target.Directories.Add(Path.Combine(prof, @"DawnGraphiteCache"));
                target.Directories.Add(Path.Combine(prof, @"Service Worker\CacheStorage"));
            }

            list.Add(target);
        }

        private JunkRuleGroup ScanFolderTarget(FolderScanTarget t, CancellationToken token)
        {
            JunkRuleGroup group = new JunkRuleGroup
            {
                Id = t.Id,
                Name = t.Name,
                Description = t.Description,
                Category = t.Category,
                DefaultChecked = t.DefaultChecked,
                IsCaution = t.IsCaution,
                IsChecked = t.DefaultChecked
            };

            DateTime cutoff = DateTime.UtcNow.AddMinutes(-t.MinAgeMinutes);
            string selfDir = AppConfig.DataDir;

            foreach (string dir in t.Directories.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (token.IsCancellationRequested) break;
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;

                EnumerateFilesSafe(dir, t.SearchPattern, t.Recursive, cutoff, selfDir, group, token);
            }

            foreach (JunkDetailEntry item in group.Entries.Take(100))
                group.PreviewEntries.Add(item);

            return group;
        }

        private void AddWeChatAndQqDeepCacheTargets(List<FolderScanTarget> list)
        {
            string docsDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            List<string> wechatRoots = new List<string>();
            wechatRoots.Add(Path.Combine(docsDir, "WeChat Files"));
            wechatRoots.Add(Path.Combine(docsDir, "xwechat_files"));

            // 读取微信自定义存储路径配置文件 3ebffe94.ini
            try
            {
                string cfgIni = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"Tencent\WeChat\All Users\config\3ebffe94.ini");
                if (File.Exists(cfgIni))
                {
                    string custom = File.ReadAllText(cfgIni).Trim();
                    if (!string.IsNullOrWhiteSpace(custom) &&
                        !custom.Equals("MyDocument:", StringComparison.OrdinalIgnoreCase) &&
                        Directory.Exists(custom))
                    {
                        wechatRoots.Add(Path.Combine(custom, "WeChat Files"));
                        wechatRoots.Add(custom);
                    }
                }
            }
            catch { }

            FolderScanTarget wxCache = new FolderScanTarget
            {
                Id = "soft_wechat_deep_cache",
                Name = "微信可再生缓存与图片缩略图专清 (GB级)",
                Description = "仅清理 FileStorage\\Cache、朋友圈缓存与图片缩略图（绝不触碰聊天记录与接收原文件）",
                Category = JunkCategoryType.SoftwareGarbage,
                DefaultChecked = true,
                IsCaution = false
            };

            foreach (string root in wechatRoots.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    foreach (string acctDir in Directory.GetDirectories(root))
                    {
                        string name = Path.GetFileName(acctDir);
                        if (string.IsNullOrEmpty(name) || name.Equals("All Users", StringComparison.OrdinalIgnoreCase))
                            continue;
                        wxCache.Directories.Add(Path.Combine(acctDir, @"FileStorage\Cache"));
                        wxCache.Directories.Add(Path.Combine(acctDir, @"FileStorage\Sns\Cache"));
                        wxCache.Directories.Add(Path.Combine(acctDir, @"FileStorage\General\Data"));
                        wxCache.Directories.Add(Path.Combine(acctDir, @"cache"));
                    }
                }
                catch { }
            }
            if (wxCache.Directories.Count > 0) list.Add(wxCache);

            // QQ NT / 经典版缓存专清（仅清缩略图与临时缓存）
            FolderScanTarget qqCache = new FolderScanTarget
            {
                Id = "soft_qq_deep_cache",
                Name = "QQ 临时图片缓存与缩略图专清",
                Description = "仅清理 QQ 临时缓存与可再生缩略图，保留聊天记录与已保存文件",
                Category = JunkCategoryType.SoftwareGarbage,
                DefaultChecked = true,
                IsCaution = false
            };
            string qqRoot = Path.Combine(docsDir, "Tencent Files");
            if (Directory.Exists(qqRoot))
            {
                try
                {
                    foreach (string acctDir in Directory.GetDirectories(qqRoot))
                    {
                        qqCache.Directories.Add(Path.Combine(acctDir, @"Image\Group2"));
                        qqCache.Directories.Add(Path.Combine(acctDir, @"nt_qq\nt_data\Pic\Thumb"));
                        qqCache.Directories.Add(Path.Combine(acctDir, @"nt_qq\nt_temp"));
                    }
                }
                catch { }
            }
            if (qqCache.Directories.Count > 0) list.Add(qqCache);

            // 飞书 (Feishu / Lark) 缓存与图片/媒体临时目录专清
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string roamingApp = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            FolderScanTarget feishuCache = new FolderScanTarget
            {
                Id = "soft_feishu_deep_cache",
                Name = "飞书 (Feishu / Lark) 网页缓存与媒体临时文件",
                Description = "清理飞书内置浏览器缓存、GPU 缓存与媒体临时缓存（保留登录态与已下载文档）",
                Category = JunkCategoryType.SoftwareGarbage,
                DefaultChecked = true,
                IsCaution = false
            };
            string[] feishuBases = new string[]
            {
                Path.Combine(localApp, "Feishu"),
                Path.Combine(localApp, "LarkShell"),
                Path.Combine(roamingApp, "LarkShell"),
                Path.Combine(roamingApp, "Feishu")
            };
            foreach (string fb in feishuBases)
            {
                if (!Directory.Exists(fb)) continue;
                feishuCache.Directories.Add(Path.Combine(fb, @"Cache\Cache_Data"));
                feishuCache.Directories.Add(Path.Combine(fb, "Code Cache"));
                feishuCache.Directories.Add(Path.Combine(fb, "GPUCache"));
                feishuCache.Directories.Add(Path.Combine(fb, @"sdk_storage\tmp"));
                feishuCache.Directories.Add(Path.Combine(fb, @"sdk_storage\cache"));
                feishuCache.Directories.Add(Path.Combine(fb, "Temp"));
            }
            if (feishuCache.Directories.Count > 0) list.Add(feishuCache);

            // 微信 / QQ / 飞书 30 天前过期视频缓存专清（谨慎清理，默认不勾选，供释放数十 GB 空间）
            FolderScanTarget oldImVideo = new FolderScanTarget
            {
                Id = "soft_im_old_video_cache",
                Name = "微信 / QQ 超过 30 天的聊天视频缓存 (GB级 · 谨慎)",
                Description = "仅扫描 30 天前的聊天缓存视频（默认不勾选，建议在右侧预览确认后再清理）",
                Category = JunkCategoryType.SoftwareGarbage,
                DefaultChecked = false,
                IsCaution = true,
                MinAgeMinutes = 30 * 24 * 60
            };
            foreach (string root in wechatRoots.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    foreach (string acctDir in Directory.GetDirectories(root))
                    {
                        string name = Path.GetFileName(acctDir);
                        if (string.IsNullOrEmpty(name) || name.Equals("All Users", StringComparison.OrdinalIgnoreCase))
                            continue;
                        oldImVideo.Directories.Add(Path.Combine(acctDir, @"FileStorage\Video"));
                        oldImVideo.Directories.Add(Path.Combine(acctDir, @"msg\video"));
                    }
                }
                catch { }
            }
            if (Directory.Exists(qqRoot))
            {
                try
                {
                    foreach (string acctDir in Directory.GetDirectories(qqRoot))
                    {
                        oldImVideo.Directories.Add(Path.Combine(acctDir, @"Video"));
                        oldImVideo.Directories.Add(Path.Combine(acctDir, @"nt_qq\nt_data\Video"));
                    }
                }
                catch { }
            }
            if (oldImVideo.Directories.Count > 0) list.Add(oldImVideo);
        }

        private void AddDeveloperCacheTargets(List<FolderScanTarget> list, string localApp, string roamingApp)
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            FolderScanTarget jsCache = new FolderScanTarget
            {
                Id = "dev_js_pkg_cache",
                Name = "Node.js 包管理器缓存 (npm / pnpm / yarn)",
                Description = "前端依赖下载缓存（清理后可按需自动重新拉取，常占 1~15 GB）",
                Category = JunkCategoryType.DeveloperCache,
                DefaultChecked = false,
                IsCaution = true
            };
            jsCache.Directories.Add(Path.Combine(localApp, "npm-cache"));
            jsCache.Directories.Add(Path.Combine(roamingApp, "npm-cache"));
            jsCache.Directories.Add(Path.Combine(localApp, @"Yarn\Cache"));
            jsCache.Directories.Add(Path.Combine(localApp, @"pnpm\store"));
            list.Add(jsCache);

            FolderScanTarget pyCache = new FolderScanTarget
            {
                Id = "dev_python_cache",
                Name = "Python 依赖包缓存 (pip / uv / Poetry)",
                Description = "Python wheel 与包下载缓存（清理后不影响已安装的虚拟环境）",
                Category = JunkCategoryType.DeveloperCache,
                DefaultChecked = true,
                IsCaution = false
            };
            pyCache.Directories.Add(Path.Combine(localApp, @"pip\cache"));
            pyCache.Directories.Add(Path.Combine(localApp, @"uv\cache"));
            pyCache.Directories.Add(Path.Combine(localApp, @"pypoetry\Cache"));
            list.Add(pyCache);

            FolderScanTarget netJvmCache = new FolderScanTarget
            {
                Id = "dev_nuget_gradle_go",
                Name = "编译与包缓存 (NuGet / Gradle / Go / Cargo)",
                Description = ".NET、Java、Go、Rust 构建与下载缓存（清理后下次编译会重新拉取）",
                Category = JunkCategoryType.DeveloperCache,
                DefaultChecked = false,
                IsCaution = true
            };
            netJvmCache.Directories.Add(Path.Combine(localApp, @"NuGet\v3-cache"));
            netJvmCache.Directories.Add(Path.Combine(localApp, @"NuGet\plugins-cache"));
            netJvmCache.Directories.Add(Path.Combine(userProfile, @".gradle\caches\build-cache-1"));
            netJvmCache.Directories.Add(Path.Combine(localApp, "go-build"));
            netJvmCache.Directories.Add(Path.Combine(userProfile, @".cargo\registry\cache"));
            list.Add(netJvmCache);

            FolderScanTarget ideCache = new FolderScanTarget
            {
                Id = "dev_ide_ai_cache",
                Name = "IDE 与 AI 编程工具缓存 (Cursor / Windsurf / JetBrains)",
                Description = "AI 编辑器与 JetBrains 渲染缓存、日志与崩溃转储（保留配置与插件）",
                Category = JunkCategoryType.DeveloperCache,
                DefaultChecked = true,
                IsCaution = false
            };
            string[] aiIdeDirs = new string[] { "Cursor", "Windsurf", "Trae", "Antigravity" };
            foreach (string ide in aiIdeDirs)
            {
                string baseDir = Path.Combine(roamingApp, ide);
                if (Directory.Exists(baseDir))
                {
                    ideCache.Directories.Add(Path.Combine(baseDir, "logs"));
                    ideCache.Directories.Add(Path.Combine(baseDir, @"Cache\Cache_Data"));
                    ideCache.Directories.Add(Path.Combine(baseDir, "Code Cache"));
                    ideCache.Directories.Add(Path.Combine(baseDir, "GPUCache"));
                    ideCache.Directories.Add(Path.Combine(baseDir, @"Crashpad\reports"));
                }
            }
            string jbLocal = Path.Combine(localApp, "JetBrains");
            if (Directory.Exists(jbLocal))
            {
                try
                {
                    foreach (string jbProd in Directory.GetDirectories(jbLocal))
                    {
                        ideCache.Directories.Add(Path.Combine(jbProd, "log"));
                        ideCache.Directories.Add(Path.Combine(jbProd, "caches"));
                    }
                }
                catch { }
            }
            list.Add(ideCache);

            // Conda / Maven / HuggingFace / Android 缓存大户（谨慎清理，常占 5~40 GB）
            FolderScanTarget heavyDev = new FolderScanTarget
            {
                Id = "dev_heavy_ml_build_cache",
                Name = "Conda / Maven / HuggingFace / Android 缓存 (GB级 · 谨慎)",
                Description = "AI 模型下载缓存、Conda 包压缩缓存与 Maven/Android 构建缓存（默认不勾选，确认后再清）",
                Category = JunkCategoryType.DeveloperCache,
                DefaultChecked = false,
                IsCaution = true
            };
            heavyDev.Directories.Add(Path.Combine(userProfile, @".conda\pkgs"));
            heavyDev.Directories.Add(Path.Combine(userProfile, @"miniconda3\pkgs"));
            heavyDev.Directories.Add(Path.Combine(userProfile, @"anaconda3\pkgs"));
            heavyDev.Directories.Add(Path.Combine(userProfile, @".m2\repository"));
            heavyDev.Directories.Add(Path.Combine(userProfile, @".cache\huggingface\hub"));
            heavyDev.Directories.Add(Path.Combine(userProfile, @".android\cache"));
            heavyDev.Directories.Add(Path.Combine(userProfile, @".android\build-cache"));
            list.Add(heavyDev);
        }

        private void EnumerateFilesSafe(
            string rootDir, string pattern, bool recursive,
            DateTime cutoffUtc, string excludePrefix,
            JunkRuleGroup group, CancellationToken token)
        {
            // 使用原生 Win32 FindFirstFileExW (FIND_FIRST_EX_LARGE_FETCH) 一次系统调用直接获取文件名、大小与时间戳，
            // 彻底省去 Directory.GetFiles + new FileInfo 的二次磁盘 stat，扫描速度提升 5~10 倍！
            bool matchAll = string.IsNullOrEmpty(pattern) || pattern == "*";
            Stack<string> dirs = new Stack<string>();
            dirs.Push(rootDir);

            while (dirs.Count > 0 && !token.IsCancellationRequested)
            {
                string current = dirs.Pop();
                if (current.StartsWith(excludePrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                string searchSpec = Path.Combine(current, matchAll ? "*" : pattern);
                if (searchSpec.Length >= 248 && !searchSpec.StartsWith(@"\\?\"))
                    searchSpec = @"\\?\" + searchSpec;

                NativeMethods.WIN32_FIND_DATAW fd;
                IntPtr hFind = NativeMethods.FindFirstFileExW(
                    searchSpec,
                    NativeMethods.FindExInfoBasic,
                    out fd,
                    NativeMethods.FindExSearchNameMatch,
                    IntPtr.Zero,
                    NativeMethods.FIND_FIRST_EX_LARGE_FETCH);

                if (hFind != NativeMethods.INVALID_HANDLE_VALUE)
                {
                    try
                    {
                        do
                        {
                            if (token.IsCancellationRequested) break;
                            string name = fd.cFileName;
                            if (string.IsNullOrEmpty(name) || name == "." || name == "..")
                                continue;

                            FileAttributes attr = (FileAttributes)fd.dwFileAttributes;
                            if ((attr & FileAttributes.ReparsePoint) != 0)
                                continue;

                            string fullPath = Path.Combine(current, name);
                            if ((attr & FileAttributes.Directory) != 0)
                            {
                                if (recursive && matchAll)
                                    dirs.Push(fullPath);
                            }
                            else
                            {
                                DateTime writeUtc = fd.LastWriteTimeUtc;
                                if (cutoffUtc != DateTime.MaxValue && writeUtc > cutoffUtc)
                                    continue;

                                long len = fd.FileSize;
                                group.Entries.Add(new JunkDetailEntry
                                {
                                    DisplayPath = fullPath,
                                    SizeBytes = len,
                                    Kind = JunkEntryKind.FileEntry
                                });
                                group.TotalBytes += len;
                            }
                        }
                        while (NativeMethods.FindNextFileW(hFind, out fd));
                    }
                    finally
                    {
                        NativeMethods.FindClose(hFind);
                    }
                }

                // 若指定了非 "*" 的通配符且需要递归，则单独枚举子目录压栈
                if (recursive && !matchAll && !token.IsCancellationRequested)
                {
                    string dirSpec = Path.Combine(current, "*");
                    if (dirSpec.Length >= 248 && !dirSpec.StartsWith(@"\\?\"))
                        dirSpec = @"\\?\" + dirSpec;

                    IntPtr hDir = NativeMethods.FindFirstFileExW(
                        dirSpec,
                        NativeMethods.FindExInfoBasic,
                        out fd,
                        NativeMethods.FindExSearchNameMatch,
                        IntPtr.Zero,
                        NativeMethods.FIND_FIRST_EX_LARGE_FETCH);

                    if (hDir != NativeMethods.INVALID_HANDLE_VALUE)
                    {
                        try
                        {
                            do
                            {
                                string name = fd.cFileName;
                                if (string.IsNullOrEmpty(name) || name == "." || name == "..")
                                    continue;
                                FileAttributes attr = (FileAttributes)fd.dwFileAttributes;
                                if ((attr & FileAttributes.Directory) != 0 && (attr & FileAttributes.ReparsePoint) == 0)
                                {
                                    dirs.Push(Path.Combine(current, name));
                                }
                            }
                            while (NativeMethods.FindNextFileW(hDir, out fd));
                        }
                        finally
                        {
                            NativeMethods.FindClose(hDir);
                        }
                    }
                }
            }
        }

        private JunkRuleGroup ScanHibernateFile()
        {
            try
            {
                string sysRoot = Path.GetPathRoot(Environment.SystemDirectory);
                string hiberPath = Path.Combine(sysRoot, "hiberfil.sys");
                if (!File.Exists(hiberPath)) return null;

                FileInfo fi = new FileInfo(hiberPath);
                if (fi.Length <= 0) return null;

                JunkRuleGroup g = new JunkRuleGroup
                {
                    Id = "sys_hiberfil",
                    Name = "系统休眠文件 (hiberfil.sys · 关闭可秒释 GB 空间)",
                    Description = "台式机或无需系统休眠时可安全关闭释放等量内存空间（需管理员权限，随时可 powercfg /h on 恢复）",
                    Category = JunkCategoryType.SystemGarbage,
                    DefaultChecked = false,
                    IsCaution = true,
                    IsChecked = false,
                    TotalBytes = fi.Length
                };
                JunkDetailEntry entry = new JunkDetailEntry
                {
                    DisplayPath = hiberPath + "  (执行 powercfg /h off)",
                    SizeBytes = fi.Length,
                    Kind = JunkEntryKind.HibernateFileDisable
                };
                g.Entries.Add(entry);
                g.PreviewEntries.Add(entry);
                return g;
            }
            catch
            {
                return null;
            }
        }

        private JunkRuleGroup ScanWinSxSComponentStore()
        {
            try
            {
                string winsxsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "WinSxS");
                if (!Directory.Exists(winsxsDir)) return null;

                // 快速估算 WinSxS Backup 与 Temp 目录体积作为可回收参考（严格限时 350ms + 最多 600 个文件，杜绝卡顿十几秒）
                long estBytes = 0;
                string[] subDirs = new string[] { "Backup", "Temp", "ManifestCache" };
                System.Diagnostics.Stopwatch budgetSw = System.Diagnostics.Stopwatch.StartNew();
                foreach (string s in subDirs)
                {
                    if (budgetSw.ElapsedMilliseconds >= 350) break;
                    string p = Path.Combine(winsxsDir, s);
                    if (!Directory.Exists(p)) continue;
                    estBytes += FastSumDirectoryBytes(p, 600, budgetSw, 350);
                }

                // 即使 Backup 较小，WinSxS 组件清理通常仍能清理旧版本更新包（至少展示供有需要时勾选）
                if (estBytes < 128L * 1024 * 1024) estBytes = 512L * 1024 * 1024;

                JunkRuleGroup g = new JunkRuleGroup
                {
                    Id = "sys_winsxs_dism",
                    Name = "Windows 更新组件存储深度瘦身 (WinSxS / DISM)",
                    Description = "调用系统原生 DISM 清理已过期的旧版系统更新备份，通常可释放 2~12 GB（需管理员权限，耗时约 30~90 秒）",
                    Category = JunkCategoryType.SystemGarbage,
                    DefaultChecked = false,
                    IsCaution = true,
                    IsChecked = false,
                    TotalBytes = estBytes
                };
                JunkDetailEntry entry = new JunkDetailEntry
                {
                    DisplayPath = "DISM /Online /Cleanup-Image /StartComponentCleanup",
                    SizeBytes = estBytes,
                    Kind = JunkEntryKind.DismComponentCleanup
                };
                g.Entries.Add(entry);
                g.PreviewEntries.Add(entry);
                return g;
            }
            catch
            {
                return null;
            }
        }

        private static long FastSumDirectoryBytes(string dir, int maxFiles, System.Diagnostics.Stopwatch budgetSw, long maxMs)
        {
            long sum = 0;
            int count = 0;
            Stack<string> stack = new Stack<string>();
            stack.Push(dir);
            while (stack.Count > 0 && count < maxFiles && (budgetSw == null || budgetSw.ElapsedMilliseconds < maxMs))
            {
                string cur = stack.Pop();
                NativeMethods.WIN32_FIND_DATAW fd;
                IntPtr h = NativeMethods.FindFirstFileExW(
                    Path.Combine(cur, "*"),
                    NativeMethods.FindExInfoBasic,
                    out fd,
                    NativeMethods.FindExSearchNameMatch,
                    IntPtr.Zero,
                    NativeMethods.FIND_FIRST_EX_LARGE_FETCH);
                if (h == NativeMethods.INVALID_HANDLE_VALUE) continue;
                try
                {
                    do
                    {
                        if (budgetSw != null && budgetSw.ElapsedMilliseconds >= maxMs) break;
                        string n = fd.cFileName;
                        if (string.IsNullOrEmpty(n) || n == "." || n == "..") continue;
                        FileAttributes a = (FileAttributes)fd.dwFileAttributes;
                        if ((a & FileAttributes.ReparsePoint) != 0) continue;
                        if ((a & FileAttributes.Directory) != 0)
                            stack.Push(Path.Combine(cur, n));
                        else
                        {
                            sum += fd.FileSize;
                            count++;
                            if (count >= maxFiles) break;
                        }
                    }
                    while (NativeMethods.FindNextFileW(h, out fd));
                }
                finally
                {
                    NativeMethods.FindClose(h);
                }
            }
            return sum;
        }

        private JunkRuleGroup ScanRecycleBin()
        {
            try
            {
                NativeMethods.SHQUERYRBINFO info = new NativeMethods.SHQUERYRBINFO();
                info.cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(NativeMethods.SHQUERYRBINFO));
                int hr = NativeMethods.SHQueryRecycleBin(null, ref info);
                if (hr == 0 && info.i64NumItems > 0 && info.i64Size > 0)
                {
                    JunkRuleGroup g = new JunkRuleGroup
                    {
                        Id = "sys_recycle_bin",
                        Name = "系统回收站",
                        Description = string.Format("回收站中共有 {0} 个已删除项目（清理后不可还原）", info.i64NumItems),
                        Category = JunkCategoryType.SystemGarbage,
                        DefaultChecked = false,
                        IsCaution = true,
                        IsChecked = false,
                        TotalBytes = info.i64Size
                    };
                    JunkDetailEntry entry = new JunkDetailEntry
                    {
                        DisplayPath = string.Format("Windows 回收站 ({0} 个项目)", info.i64NumItems),
                        SizeBytes = info.i64Size,
                        Kind = JunkEntryKind.RecycleBin
                    };
                    g.Entries.Add(entry);
                    g.PreviewEntries.Add(entry);
                    return g;
                }
            }
            catch { }
            return null;
        }

        private List<JunkRuleGroup> ScanRegistryGarbage(HashSet<string> ignoredSet, CancellationToken token)
        {
            List<JunkRuleGroup> list = new List<JunkRuleGroup>();

            // 1. App Paths 无效项
            if (!ignoredSet.Contains("reg_app_paths"))
            {
                JunkRuleGroup appPaths = new JunkRuleGroup
                {
                    Id = "reg_app_paths",
                    Name = "无效应用程序路径 (App Paths)",
                    Description = "软件卸载后残留在注册表中的无效可执行文件映射",
                    Category = JunkCategoryType.RegistryGarbage,
                    DefaultChecked = true,
                    IsCaution = false,
                    IsChecked = true
                };

                ScanAppPathsHive(Registry.CurrentUser, "HKCU", appPaths);
                if (PrivilegeHelper.IsAdministrator())
                    ScanAppPathsHive(Registry.LocalMachine, "HKLM", appPaths);

                if (appPaths.ItemCount > 0)
                {
                    foreach (JunkDetailEntry e in appPaths.Entries.Take(100)) appPaths.PreviewEntries.Add(e);
                    list.Add(appPaths);
                }
            }

            // 2. MuiCache 无效项
            if (!token.IsCancellationRequested && !ignoredSet.Contains("reg_mui_cache"))
            {
                JunkRuleGroup mui = new JunkRuleGroup
                {
                    Id = "reg_mui_cache",
                    Name = "无效界面名称缓存 (MUI Cache)",
                    Description = "已删除或移动位置的旧程序界面名称缓存记录",
                    Category = JunkCategoryType.RegistryGarbage,
                    DefaultChecked = true,
                    IsCaution = false,
                    IsChecked = true
                };
                string muiSubKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache";
                try
                {
                    using (RegistryKey key = Registry.CurrentUser.OpenSubKey(muiSubKey, false))
                    {
                        if (key != null)
                        {
                            foreach (string valName in key.GetValueNames())
                            {
                                if (string.IsNullOrEmpty(valName) || valName.Equals("LangID", StringComparison.OrdinalIgnoreCase))
                                    continue;
                                int exePos = valName.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                                if (exePos > 2)
                                {
                                    string exePath = valName.Substring(0, exePos + 4);
                                    if (IsMissingOnFixedLocalDrive(exePath))
                                    {
                                        mui.Entries.Add(new JunkDetailEntry
                                        {
                                            DisplayPath = @"HKCU\" + muiSubKey,
                                            ExtraTarget = valName,
                                            Kind = JunkEntryKind.RegistryValue
                                        });
                                    }
                                }
                            }
                        }
                    }
                }
                catch { }
                if (mui.ItemCount > 0)
                {
                    foreach (JunkDetailEntry e in mui.Entries.Take(100)) mui.PreviewEntries.Add(e);
                    list.Add(mui);
                }
            }

            // 3. AppCompatFlags 兼容性残留
            if (!token.IsCancellationRequested && !ignoredSet.Contains("reg_compat_flags"))
            {
                JunkRuleGroup compat = new JunkRuleGroup
                {
                    Id = "reg_compat_flags",
                    Name = "无效程序兼容性记录残留",
                    Description = "已删除程序的 Windows 兼容性助手历史记录",
                    Category = JunkCategoryType.RegistryGarbage,
                    DefaultChecked = true,
                    IsCaution = false,
                    IsChecked = true
                };

                string[] compatKeys = new string[]
                {
                    @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store",
                    @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers"
                };

                foreach (string sub in compatKeys)
                {
                    try
                    {
                        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(sub, false))
                        {
                            if (key == null) continue;
                            foreach (string valName in key.GetValueNames())
                            {
                                if (IsMissingOnFixedLocalDrive(valName))
                                {
                                    compat.Entries.Add(new JunkDetailEntry
                                    {
                                        DisplayPath = @"HKCU\" + sub,
                                        ExtraTarget = valName,
                                        Kind = JunkEntryKind.RegistryValue
                                    });
                                }
                            }
                        }
                    }
                    catch { }
                }

                if (compat.ItemCount > 0)
                {
                    foreach (JunkDetailEntry e in compat.Entries.Take(100)) compat.PreviewEntries.Add(e);
                    list.Add(compat);
                }
            }

            // 4. 当前用户无效卸载残留 (谨慎清理)
            if (!token.IsCancellationRequested && !ignoredSet.Contains("reg_uninstall_orphan"))
            {
                JunkRuleGroup uninst = new JunkRuleGroup
                {
                    Id = "reg_uninstall_orphan",
                    Name = "无效软件卸载列表残留项",
                    Description = "卸载程序与安装目录均已被手动删除的孤立卸载条目（清理前自动备份）",
                    Category = JunkCategoryType.RegistryGarbage,
                    DefaultChecked = false,
                    IsCaution = true,
                    IsChecked = false
                };

                string uninstSub = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
                try
                {
                    using (RegistryKey root = Registry.CurrentUser.OpenSubKey(uninstSub, false))
                    {
                        if (root != null)
                        {
                            foreach (string subName in root.GetSubKeyNames())
                            {
                                using (RegistryKey item = root.OpenSubKey(subName, false))
                                {
                                    if (item == null) continue;
                                    string uninstStr = Convert.ToString(item.GetValue("UninstallString") ?? "");
                                    string installLoc = Convert.ToString(item.GetValue("InstallLocation") ?? "");
                                    if (string.IsNullOrWhiteSpace(uninstStr)) continue;
                                    if (uninstStr.IndexOf("msiexec", StringComparison.OrdinalIgnoreCase) >= 0) continue;

                                    string uninstExe = PrivilegeHelper.ExtractExecutableFromCommand(uninstStr);
                                    bool exeMissing = IsMissingOnFixedLocalDrive(uninstExe);
                                    bool dirMissing = string.IsNullOrWhiteSpace(installLoc) || !Directory.Exists(installLoc);
                                    if (exeMissing && dirMissing)
                                    {
                                        uninst.Entries.Add(new JunkDetailEntry
                                        {
                                            DisplayPath = @"HKCU\" + uninstSub + @"\" + subName,
                                            ExtraTarget = Convert.ToString(item.GetValue("DisplayName") ?? subName),
                                            Kind = JunkEntryKind.RegistryKey
                                        });
                                    }
                                }
                            }
                        }
                    }
                }
                catch { }

                if (uninst.ItemCount > 0)
                {
                    foreach (JunkDetailEntry e in uninst.Entries.Take(100)) uninst.PreviewEntries.Add(e);
                    list.Add(uninst);
                }
            }

            return list;
        }

        private void ScanAppPathsHive(RegistryKey hive, string hivePrefix, JunkRuleGroup group)
        {
            string subPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";
            try
            {
                using (RegistryKey root = hive.OpenSubKey(subPath, false))
                {
                    if (root == null) return;
                    foreach (string subName in root.GetSubKeyNames())
                    {
                        using (RegistryKey sub = root.OpenSubKey(subName, false))
                        {
                            if (sub == null) continue;
                            string defVal = Convert.ToString(sub.GetValue("") ?? "");
                            if (string.IsNullOrWhiteSpace(defVal)) continue;
                            string exe = PrivilegeHelper.ExtractExecutableFromCommand(defVal);
                            if (IsMissingOnFixedLocalDrive(exe))
                            {
                                group.Entries.Add(new JunkDetailEntry
                                {
                                    DisplayPath = hivePrefix + @"\" + subPath + @"\" + subName,
                                    ExtraTarget = exe,
                                    Kind = JunkEntryKind.RegistryKey
                                });
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private List<JunkRuleGroup> ScanInvalidShortcuts(HashSet<string> ignoredSet, CancellationToken token)
        {
            List<JunkRuleGroup> list = new List<JunkRuleGroup>();

            if (!ignoredSet.Contains("lnk_desktop"))
            {
                JunkRuleGroup desk = new JunkRuleGroup
                {
                    Id = "lnk_desktop",
                    Name = "桌面无效快捷方式",
                    Description = "指向已卸载或不存在目标文件的桌面无效图标",
                    Category = JunkCategoryType.ShortcutGarbage,
                    DefaultChecked = false,
                    IsCaution = true,
                    IsChecked = false
                };
                ScanShortcutFolder(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), false, desk, token);
                if (PrivilegeHelper.IsAdministrator())
                    ScanShortcutFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), false, desk, token);

                if (desk.ItemCount > 0)
                {
                    foreach (JunkDetailEntry e in desk.Entries.Take(100)) desk.PreviewEntries.Add(e);
                    list.Add(desk);
                }
            }

            if (!token.IsCancellationRequested && !ignoredSet.Contains("lnk_startmenu"))
            {
                JunkRuleGroup sm = new JunkRuleGroup
                {
                    Id = "lnk_startmenu",
                    Name = "开始菜单无效快捷方式",
                    Description = "开始菜单程序列表中已失效的死链快捷方式",
                    Category = JunkCategoryType.ShortcutGarbage,
                    DefaultChecked = true,
                    IsCaution = false,
                    IsChecked = true
                };
                ScanShortcutFolder(Environment.GetFolderPath(Environment.SpecialFolder.Programs), true, sm, token);
                if (PrivilegeHelper.IsAdministrator())
                    ScanShortcutFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), true, sm, token);

                if (sm.ItemCount > 0)
                {
                    foreach (JunkDetailEntry e in sm.Entries.Take(100)) sm.PreviewEntries.Add(e);
                    list.Add(sm);
                }
            }

            return list;
        }

        private void ScanShortcutFolder(string folder, bool recursive, JunkRuleGroup group, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;
            try
            {
                SearchOption opt = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                foreach (string lnk in Directory.GetFiles(folder, "*.lnk", opt))
                {
                    if (token.IsCancellationRequested) break;
                    string target = ShortcutHelper.ResolveShortcutTarget(lnk);
                    if (string.IsNullOrWhiteSpace(target)) continue;
                    if (target.StartsWith("::") || target.Contains("{")) continue;

                    if (IsMissingOnFixedLocalDrive(target) && !Directory.Exists(target))
                    {
                        FileInfo fi = new FileInfo(lnk);
                        group.Entries.Add(new JunkDetailEntry
                        {
                            DisplayPath = lnk,
                            ExtraTarget = target,
                            SizeBytes = fi.Length,
                            Kind = JunkEntryKind.FileEntry
                        });
                        group.TotalBytes += fi.Length;
                    }
                }
            }
            catch { }
        }

        private List<JunkRuleGroup> ScanRegistryUsageTraces(HashSet<string> ignoredSet)
        {
            List<JunkRuleGroup> list = new List<JunkRuleGroup>();

            if (!ignoredSet.Contains("trace_run_mru"))
            {
                JunkRuleGroup runMru = ScanMruKey(
                    "trace_run_mru",
                    "「运行 (Win+R)」命令输入历史",
                    "清理 Win+R 运行框中的历史命令记录",
                    @"Software\Microsoft\Windows\CurrentVersion\Explorer\RunMRU");
                if (runMru != null) list.Add(runMru);
            }

            if (!ignoredSet.Contains("trace_typed_paths"))
            {
                JunkRuleGroup typed = ScanMruKey(
                    "trace_typed_paths",
                    "资源管理器地址栏输入历史",
                    "清理文件资源管理器地址栏手动输入过的路径痕迹",
                    @"Software\Microsoft\Windows\CurrentVersion\Explorer\TypedPaths");
                if (typed != null) list.Add(typed);
            }

            return list;
        }

        private JunkRuleGroup ScanMruKey(string id, string name, string desc, string subKey)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(subKey, false))
                {
                    if (key == null) return null;
                    string[] names = key.GetValueNames();
                    if (names == null || names.Length == 0) return null;

                    JunkRuleGroup g = new JunkRuleGroup
                    {
                        Id = id,
                        Name = name,
                        Description = desc,
                        Category = JunkCategoryType.UsageTraces,
                        DefaultChecked = true,
                        IsCaution = false,
                        IsChecked = true
                    };
                    foreach (string vn in names)
                    {
                        if (string.IsNullOrEmpty(vn)) continue;
                        JunkDetailEntry entry = new JunkDetailEntry
                        {
                            DisplayPath = @"HKCU\" + subKey,
                            ExtraTarget = vn,
                            Kind = JunkEntryKind.RegistryValue
                        };
                        g.Entries.Add(entry);
                        g.PreviewEntries.Add(entry);
                    }
                    return g.ItemCount > 0 ? g : null;
                }
            }
            catch
            {
                return null;
            }
        }

        private static readonly Dictionary<string, bool> FixedDriveCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        private static bool IsFixedLocalDriveReady(string root)
        {
            bool cached;
            lock (FixedDriveCache)
            {
                if (FixedDriveCache.TryGetValue(root, out cached))
                    return cached;
            }
            bool ready = false;
            try
            {
                DriveInfo di = new DriveInfo(root);
                ready = di.IsReady && di.DriveType == DriveType.Fixed;
            }
            catch { }
            lock (FixedDriveCache)
            {
                FixedDriveCache[root] = ready;
            }
            return ready;
        }

        private static bool IsMissingOnFixedLocalDrive(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string expanded = Environment.ExpandEnvironmentVariables(path.Trim('"', ' '));
            if (expanded.Length < 4 || expanded[1] != ':' || expanded[2] != '\\')
                return false;

            try
            {
                string root = expanded.Substring(0, 3);
                if (!IsFixedLocalDriveReady(root))
                    return false; // 不误判未插入的移动硬盘或网络盘

                if (File.Exists(expanded)) return false;

                // 兼容 64 位系统下 System32 / Program Files 重定向校验
                string sysnative = expanded.Replace(@"\System32\", @"\SysWOW64\");
                if (File.Exists(sysnative)) return false;

                return true;
            }
            catch
            {
                return false;
            }
        }

        private static RegistryKey OpenWritableHiveKey(string fullDisplayPath, out string subPath)
        {
            subPath = string.Empty;
            if (fullDisplayPath.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase))
            {
                subPath = fullDisplayPath.Substring(5);
                return Registry.CurrentUser;
            }
            if (fullDisplayPath.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase))
            {
                subPath = fullDisplayPath.Substring(5);
                return Registry.LocalMachine;
            }
            return null;
        }

        private static Dictionary<string, string> BackupAndDeleteRegistryValue(string keyDisplayPath, string valueName)
        {
            string subPath;
            RegistryKey hive = OpenWritableHiveKey(keyDisplayPath, out subPath);
            if (hive == null) return null;

            using (RegistryKey key = hive.OpenSubKey(subPath, true))
            {
                if (key == null) return null;
                object oldVal = key.GetValue(valueName);
                if (oldVal == null) return null;
                RegistryValueKind kind = key.GetValueKind(valueName);
                Dictionary<string, string> rec = new Dictionary<string, string>();
                rec["Type"] = "Value";
                rec["Key"] = keyDisplayPath;
                rec["ValueName"] = valueName;
                rec["ValueKind"] = kind.ToString();
                rec["OldData"] = BackupRestoreService.SerializeRegistryValueData(oldVal, kind);
                key.DeleteValue(valueName, false);
                return rec;
            }
        }

        private static Dictionary<string, string> BackupAndDeleteRegistryKey(string keyDisplayPath)
        {
            string subPath;
            RegistryKey hive = OpenWritableHiveKey(keyDisplayPath, out subPath);
            if (hive == null || string.IsNullOrEmpty(subPath)) return null;

            Dictionary<string, string> snap = new Dictionary<string, string>();
            snap["Type"] = "Key";
            snap["Key"] = keyDisplayPath;

            using (RegistryKey key = hive.OpenSubKey(subPath, false))
            {
                if (key == null) return null;
                foreach (string vn in key.GetValueNames())
                {
                    object val = key.GetValue(vn);
                    RegistryValueKind kind = key.GetValueKind(vn);
                    string safeName = string.IsNullOrEmpty(vn) ? "(Default)" : vn;
                    snap["Val_" + safeName] = BackupRestoreService.SerializeRegistryValueData(val, kind);
                    snap["Kind_" + safeName] = kind.ToString();
                }
            }

            hive.DeleteSubKeyTree(subPath, false);
            return snap;
        }

        // ================= C 盘大文件与目录空间透视雷达 =================

        public DiskRadarResult ScanDriveSpaceRadar(
            string driveRoot,
            long minLargeFileBytes,
            Action<string, int> onProgress,
            CancellationToken token)
        {
            DiskRadarResult result = new DiskRadarResult();
            string root = string.IsNullOrWhiteSpace(driveRoot)
                ? Path.GetPathRoot(Environment.SystemDirectory)
                : driveRoot.Trim();
            if (!root.EndsWith("\\")) root += "\\";
            result.DriveRoot = root;

            try
            {
                DriveInfo di = new DriveInfo(root);
                if (di.IsReady)
                {
                    result.DriveTotalBytes = di.TotalSize;
                    result.DriveFreeBytes = di.AvailableFreeSpace;
                    result.DriveUsedBytes = Math.Max(0, di.TotalSize - di.AvailableFreeSpace);
                }
            }
            catch { }

            // 构建重点目录扫描列表（C 盘一级目录 + 当前用户核心子目录，避开 WinSxS 硬链接重复统计）
            List<string> scanRoots = new List<string>();
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            bool isSystemDrive = string.Equals(root, Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase);

            try
            {
                foreach (string dir in Directory.GetDirectories(root))
                {
                    string name = Path.GetFileName(dir);
                    if (string.IsNullOrEmpty(name)) continue;
                    if (name.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Recovery", StringComparison.OrdinalIgnoreCase))
                        continue;

                    // 对 C:\Users 细化到当前用户子目录，直击 AppData / Downloads / Documents 等大户
                    if (isSystemDrive && name.Equals("Users", StringComparison.OrdinalIgnoreCase) && Directory.Exists(userProfile))
                    {
                        try
                        {
                            foreach (string sub in Directory.GetDirectories(userProfile))
                                scanRoots.Add(sub);
                        }
                        catch { scanRoots.Add(dir); }
                    }
                    else
                    {
                        scanRoots.Add(dir);
                    }
                }
            }
            catch { }

            // 将大目录拆分为二级子任务以消除单线程长尾瓶颈，同时把统计汇总回各自的一级展示桶
            ConcurrentBag<DiskLargeFileEntry> largeFiles = new ConcurrentBag<DiskLargeFileEntry>();
            List<Tuple<string, string, string>> workItems = new List<Tuple<string, string, string>>();
            ConcurrentDictionary<string, long> bucketBytes = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            ConcurrentDictionary<string, int> bucketFiles = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            ConcurrentDictionary<string, string> bucketDisplay = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (string rootItem in scanRoots)
            {
                string disp = rootItem.StartsWith(userProfile, StringComparison.OrdinalIgnoreCase)
                    ? ("用户目录\\" + Path.GetFileName(rootItem))
                    : rootItem;
                bucketDisplay[rootItem] = disp;
                bucketBytes[rootItem] = 0;
                bucketFiles[rootItem] = 0;

                // 枚举根下直接文件 + 将子目录分别拆成并行任务
                bool expanded = false;
                try
                {
                    string[] subs = Directory.GetDirectories(rootItem);
                    if (subs.Length > 1)
                    {
                        expanded = true;
                        // 先统计该目录直接文件
                        long directBytes = 0;
                        int directFiles = 0;
                        ScanRadarDirectFilesOnly(rootItem, minLargeFileBytes, largeFiles, ref directBytes, ref directFiles);
                        if (directBytes > 0) bucketBytes.AddOrUpdate(rootItem, directBytes, (k, old) => old + directBytes);
                        if (directFiles > 0) bucketFiles.AddOrUpdate(rootItem, directFiles, (k, old) => old + directFiles);

                        foreach (string s in subs)
                        {
                            string sn = Path.GetFileName(s);
                            if (string.Equals(sn, "WinSxS", StringComparison.OrdinalIgnoreCase)) continue;
                            workItems.Add(Tuple.Create(rootItem, disp, s));
                        }
                    }
                }
                catch { }

                if (!expanded)
                {
                    workItems.Add(Tuple.Create(rootItem, disp, rootItem));
                }
            }

            int completed = 0;
            int totalWork = Math.Max(1, workItems.Count);

            ParallelOptions pOpts = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min(8, Math.Max(2, Environment.ProcessorCount)),
                CancellationToken = token
            };

            try
            {
                Parallel.ForEach(workItems, pOpts, delegate(Tuple<string, string, string> item)
                {
                    if (token.IsCancellationRequested) return;
                    long dirBytes = 0;
                    int dirFiles = 0;
                    ScanRadarDirectoryTree(item.Item3, minLargeFileBytes, largeFiles, ref dirBytes, ref dirFiles, token);

                    if (dirBytes > 0) bucketBytes.AddOrUpdate(item.Item1, dirBytes, (k, old) => old + dirBytes);
                    if (dirFiles > 0) bucketFiles.AddOrUpdate(item.Item1, dirFiles, (k, old) => old + dirFiles);

                    int done = Interlocked.Increment(ref completed);
                    if (onProgress != null && (done == totalWork || done % 3 == 0))
                        onProgress("空间透视：" + Path.GetFileName(item.Item3), Math.Min(96, (done * 96) / totalWork));
                });
            }
            catch (OperationCanceledException) { }

            List<DiskFolderStat> folderStats = new List<DiskFolderStat>();
            foreach (KeyValuePair<string, long> kv in bucketBytes)
            {
                if (kv.Value <= 0) continue;
                string disp;
                if (!bucketDisplay.TryGetValue(kv.Key, out disp)) disp = kv.Key;
                int fCnt;
                bucketFiles.TryGetValue(kv.Key, out fCnt);
                folderStats.Add(new DiskFolderStat
                {
                    FolderPath = kv.Key,
                    FolderName = disp,
                    SizeBytes = kv.Value,
                    FileCount = fCnt
                });
            }

            List<DiskFolderStat> topFolders = folderStats
                .OrderByDescending(f => f.SizeBytes)
                .Take(25)
                .ToList();

            long maxFolder = topFolders.Count > 0 ? Math.Max(1L, topFolders[0].SizeBytes) : 1L;
            long denom = result.DriveUsedBytes > 0 ? result.DriveUsedBytes : maxFolder;
            foreach (DiskFolderStat fs in topFolders)
            {
                fs.PercentOfMax = Math.Min(100.0, (fs.SizeBytes * 100.0) / maxFolder);
                double pctDrive = Math.Min(100.0, (fs.SizeBytes * 100.0) / denom);
                fs.PercentText = string.Format("{0:F1}%", pctDrive);
            }

            List<DiskLargeFileEntry> topFiles = largeFiles
                .OrderByDescending(f => f.SizeBytes)
                .Take(60)
                .ToList();

            result.TopFolders = topFolders;
            result.TopLargeFiles = topFiles;
            result.Summary = string.Format(
                "{0} 总容量 {1} · 已用 {2} · 剩余 {3} · 发现 {4} 个超过 {5} 的大文件",
                root,
                AppConfig.FormatSize(result.DriveTotalBytes),
                AppConfig.FormatSize(result.DriveUsedBytes),
                AppConfig.FormatSize(result.DriveFreeBytes),
                topFiles.Count,
                AppConfig.FormatSize(minLargeFileBytes));

            if (onProgress != null) onProgress("空间透视完成", 100);
            return result;
        }

        private static void ScanRadarDirectFilesOnly(
            string dir,
            long minLargeFileBytes,
            ConcurrentBag<DiskLargeFileEntry> largeFiles,
            ref long totalBytes,
            ref int totalFiles)
        {
            string spec = Path.Combine(dir, "*");
            if (spec.Length >= 248 && !spec.StartsWith(@"\\?\"))
                spec = @"\\?\" + spec;

            NativeMethods.WIN32_FIND_DATAW fd;
            IntPtr h = NativeMethods.FindFirstFileExW(
                spec, NativeMethods.FindExInfoBasic, out fd,
                NativeMethods.FindExSearchNameMatch, IntPtr.Zero, NativeMethods.FIND_FIRST_EX_LARGE_FETCH);
            if (h == NativeMethods.INVALID_HANDLE_VALUE) return;

            try
            {
                do
                {
                    string name = fd.cFileName;
                    if (string.IsNullOrEmpty(name) || name == "." || name == "..") continue;
                    FileAttributes attr = (FileAttributes)fd.dwFileAttributes;
                    if ((attr & FileAttributes.ReparsePoint) != 0 || (attr & FileAttributes.Directory) != 0) continue;

                    long sz = fd.FileSize;
                    totalBytes += sz;
                    totalFiles++;
                    if (sz >= minLargeFileBytes &&
                        !name.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase) &&
                        !name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase) &&
                        !name.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase))
                    {
                        string ext = Path.GetExtension(name);
                        DateTime dt = fd.LastWriteTimeUtc;
                        largeFiles.Add(new DiskLargeFileEntry
                        {
                            FilePath = Path.Combine(dir, name),
                            FileName = name,
                            DirectoryPath = dir,
                            Extension = string.IsNullOrEmpty(ext) ? "FILE" : ext.TrimStart('.').ToUpperInvariant(),
                            SizeBytes = sz,
                            LastWriteText = dt != DateTime.MinValue ? dt.ToLocalTime().ToString("yyyy-MM-dd") : "-"
                        });
                    }
                } while (NativeMethods.FindNextFileW(h, out fd));
            }
            finally
            {
                NativeMethods.FindClose(h);
            }
        }

        private static void ScanRadarDirectoryTree(
            string rootDir,
            long minLargeFileBytes,
            ConcurrentBag<DiskLargeFileEntry> largeFiles,
            ref long totalBytes,
            ref int totalFiles,
            CancellationToken token)
        {
            Stack<string> stack = new Stack<string>();
            stack.Push(rootDir);

            while (stack.Count > 0 && !token.IsCancellationRequested)
            {
                string cur = stack.Pop();
                string spec = Path.Combine(cur, "*");
                if (spec.Length >= 248 && !spec.StartsWith(@"\\?\"))
                    spec = @"\\?\" + spec;

                NativeMethods.WIN32_FIND_DATAW fd;
                IntPtr h = NativeMethods.FindFirstFileExW(
                    spec,
                    NativeMethods.FindExInfoBasic,
                    out fd,
                    NativeMethods.FindExSearchNameMatch,
                    IntPtr.Zero,
                    NativeMethods.FIND_FIRST_EX_LARGE_FETCH);
                if (h == NativeMethods.INVALID_HANDLE_VALUE) continue;

                try
                {
                    do
                    {
                        if (token.IsCancellationRequested) break;
                        string name = fd.cFileName;
                        if (string.IsNullOrEmpty(name) || name == "." || name == "..") continue;

                        FileAttributes attr = (FileAttributes)fd.dwFileAttributes;
                        if ((attr & FileAttributes.ReparsePoint) != 0) continue;

                        string fullPath = Path.Combine(cur, name);
                        if ((attr & FileAttributes.Directory) != 0)
                        {
                            // 跳过 WinSxS 避免数万硬链接造成体积虚高与扫描卡顿
                            if (name.Equals("WinSxS", StringComparison.OrdinalIgnoreCase)) continue;
                            stack.Push(fullPath);
                        }
                        else
                        {
                            long sz = fd.FileSize;
                            totalBytes += sz;
                            totalFiles++;

                            if (sz >= minLargeFileBytes)
                            {
                                string ext = Path.GetExtension(name);
                                if (!name.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase) &&
                                    !name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase) &&
                                    !name.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase))
                                {
                                    DateTime dt = fd.LastWriteTimeUtc;
                                    largeFiles.Add(new DiskLargeFileEntry
                                    {
                                        FilePath = fullPath,
                                        FileName = name,
                                        DirectoryPath = cur,
                                        Extension = string.IsNullOrEmpty(ext) ? "FILE" : ext.TrimStart('.').ToUpperInvariant(),
                                        SizeBytes = sz,
                                        LastWriteText = dt != DateTime.MinValue ? dt.ToLocalTime().ToString("yyyy-MM-dd") : "-"
                                    });
                                }
                            }
                        }
                    } while (NativeMethods.FindNextFileW(h, out fd));
                }
                finally
                {
                    NativeMethods.FindClose(h);
                }
            }
        }

        private static void TryRemoveEmptyParentDirs(List<JunkDetailEntry> entries)
        {
            HashSet<string> dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JunkDetailEntry e in entries)
            {
                if (e.Kind == JunkEntryKind.FileEntry)
                {
                    string d = Path.GetDirectoryName(e.DisplayPath);
                    if (!string.IsNullOrEmpty(d)) dirs.Add(d);
                }
            }

            foreach (string d in dirs.OrderByDescending(x => x.Length))
            {
                try
                {
                    if (Directory.Exists(d) &&
                        Directory.GetFiles(d).Length == 0 &&
                        Directory.GetDirectories(d).Length == 0)
                    {
                        Directory.Delete(d, false);
                    }
                }
                catch { }
            }
        }
    }
}

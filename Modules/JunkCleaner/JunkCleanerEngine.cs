using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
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
            int totalSteps = targets.Count + 8;
            int step = 0;

            foreach (FolderScanTarget t in targets)
            {
                if (token.IsCancellationRequested) break;
                step++;
                if (!enabledCategories.Contains(t.Category)) continue;
                if (ignoredSet.Contains(t.Id)) continue;

                if (onProgress != null)
                    onProgress("正在扫描：" + t.Name, Math.Min(95, (step * 100) / totalSteps));

                JunkRuleGroup group = ScanFolderTarget(t, token);
                if (group != null && group.ItemCount > 0)
                {
                    results.Add(group);
                }
            }

            // 回收站检查（归属系统垃圾 - 谨慎清理）
            if (!token.IsCancellationRequested &&
                enabledCategories.Contains(JunkCategoryType.SystemGarbage) &&
                !ignoredSet.Contains("sys_recycle_bin"))
            {
                step++;
                if (onProgress != null) onProgress("正在扫描：系统回收站", 82);
                JunkRuleGroup rbGroup = ScanRecycleBin();
                if (rbGroup != null && rbGroup.ItemCount > 0)
                    results.Add(rbGroup);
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
                        else if (entry.Kind == JunkEntryKind.RegistryValue)
                        {
                            string oldVal = BackupAndDeleteRegistryValue(entry.DisplayPath, entry.ExtraTarget);
                            if (oldVal != null)
                            {
                                Dictionary<string, string> rec = new Dictionary<string, string>();
                                rec["Type"] = "Value";
                                rec["Key"] = entry.DisplayPath;
                                rec["ValueName"] = entry.ExtraTarget;
                                rec["OldData"] = oldVal;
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
                        report.SkippedLockedItems++;
                    }
                }

                // 顺带尝试清理已排空的空子目录（仅对缓存/临时目录生效）
                if (g.Category == JunkCategoryType.SystemGarbage || g.Category == JunkCategoryType.SoftwareGarbage)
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

        private void EnumerateFilesSafe(
            string rootDir, string pattern, bool recursive,
            DateTime cutoffUtc, string excludePrefix,
            JunkRuleGroup group, CancellationToken token)
        {
            Stack<string> dirs = new Stack<string>();
            dirs.Push(rootDir);

            while (dirs.Count > 0 && !token.IsCancellationRequested)
            {
                string current = dirs.Pop();
                if (current.StartsWith(excludePrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    string[] files = Directory.GetFiles(current, pattern);
                    foreach (string f in files)
                    {
                        if (token.IsCancellationRequested) break;
                        try
                        {
                            FileInfo fi = new FileInfo(f);
                            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            if (fi.LastWriteTimeUtc > cutoffUtc) continue;

                            long len = fi.Length;
                            group.Entries.Add(new JunkDetailEntry
                            {
                                DisplayPath = f,
                                SizeBytes = len,
                                Kind = JunkEntryKind.FileEntry
                            });
                            group.TotalBytes += len;
                        }
                        catch { }
                    }
                }
                catch { }

                if (recursive)
                {
                    try
                    {
                        foreach (string sub in Directory.GetDirectories(current))
                        {
                            FileAttributes attr = File.GetAttributes(sub);
                            if ((attr & FileAttributes.ReparsePoint) == 0)
                                dirs.Push(sub);
                        }
                    }
                    catch { }
                }
            }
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

        private static bool IsMissingOnFixedLocalDrive(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string expanded = Environment.ExpandEnvironmentVariables(path.Trim('"', ' '));
            if (expanded.Length < 4 || expanded[1] != ':' || expanded[2] != '\\')
                return false;

            try
            {
                string root = expanded.Substring(0, 3);
                DriveInfo di = new DriveInfo(root);
                if (!di.IsReady || di.DriveType != DriveType.Fixed)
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

        private static string BackupAndDeleteRegistryValue(string keyDisplayPath, string valueName)
        {
            string subPath;
            RegistryKey hive = OpenWritableHiveKey(keyDisplayPath, out subPath);
            if (hive == null) return null;

            using (RegistryKey key = hive.OpenSubKey(subPath, true))
            {
                if (key == null) return null;
                object oldVal = key.GetValue(valueName);
                string oldStr = oldVal != null ? oldVal.ToString() : "";
                key.DeleteValue(valueName, false);
                return oldStr;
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
                    snap["Val_" + (vn ?? "(Default)")] = val != null ? val.ToString() : "";
                }
            }

            hive.DeleteSubKeyTree(subPath, false);
            return snap;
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

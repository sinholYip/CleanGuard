using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CleanGuard.Core;
using Microsoft.Win32;

namespace CleanGuard.Modules.AppUninstaller
{
    public class AppUninstallerEngine
    {
        private static readonly HashSet<string> GenericFolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "windows", "system32", "syswow64", "program files", "program files (x86)", "programdata",
            "users", "public", "appdata", "local", "locallow", "roaming", "temp", "tmp", "common files",
            "microsoft", "windowsapps", "packages", "bin", "app", "apps", "application", "client",
            "server", "data", "cache", "logs", "log", "config", "tools", "utils", "setup", "install",
            "installer", "update", "updater", "software", "games", "game", "desktop", "documents",
            "downloads", "start menu", "programs", "tencent", "google", "adobe", "intel", "nvidia",
            "amd", "realtek", "apple", "oracle", "jetbrains", "kingsoft", "baidu", "alibaba", "netease",
            "bytedance", "huawei", "xiaomi", "lenovo", "asus", "hp", "dell", "common", "shared", "runtime"
        };

        private static readonly string[] ProtectedCoreKeywords = new string[]
        {
            "windows driver package", "microsoft visual c++", "microsoft .net",
            "windows desktop runtime", "windows sdk", "windows subsystem",
            "nvidia graphics driver", "amd chipset", "intel(r) processor",
            "realtek audio", "cleanguard", "daft clean", "ss clean", "ss cleaning"
        };

        // ================= 1. 枚举桌面软件与商店应用 =================

        public List<InstalledAppEntry> LoadDesktopApps(bool includeSystemComponents)
        {
            List<InstalledAppEntry> list = new List<InstalledAppEntry>();
            HashSet<string> dedup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string uninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

            ScanUninstallHive(list, dedup, RegistryHive.LocalMachine, RegistryView.Registry64, "HKLM64", uninstallPath, includeSystemComponents);
            ScanUninstallHive(list, dedup, RegistryHive.LocalMachine, RegistryView.Registry32, "HKLM32", uninstallPath, includeSystemComponents);
            ScanUninstallHive(list, dedup, RegistryHive.CurrentUser, RegistryView.Registry64, "HKCU64", @"Software\Microsoft\Windows\CurrentVersion\Uninstall", includeSystemComponents);
            ScanUninstallHive(list, dedup, RegistryHive.CurrentUser, RegistryView.Registry32, "HKCU32", @"Software\Microsoft\Windows\CurrentVersion\Uninstall", includeSystemComponents);

            return list.OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private void ScanUninstallHive(
            List<InstalledAppEntry> list,
            HashSet<string> dedup,
            RegistryHive hive,
            RegistryView view,
            string hiveTag,
            string subPath,
            bool includeSystemComponents)
        {
            try
            {
                using (RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view))
                using (RegistryKey root = baseKey.OpenSubKey(subPath, false))
                {
                    if (root == null) return;
                    foreach (string subName in root.GetSubKeyNames())
                    {
                        try
                        {
                            using (RegistryKey sk = root.OpenSubKey(subName, false))
                            {
                                if (sk == null) continue;
                                string displayName = Convert.ToString(sk.GetValue("DisplayName") ?? "").Trim();
                                if (string.IsNullOrWhiteSpace(displayName)) continue;

                                // 跳过 Windows 补丁 / 更新条目
                                string parentKey = Convert.ToString(sk.GetValue("ParentKeyName") ?? "");
                                string releaseType = Convert.ToString(sk.GetValue("ReleaseType") ?? "");
                                if (!string.IsNullOrWhiteSpace(parentKey) ||
                                    releaseType.IndexOf("Update", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    releaseType.IndexOf("Hotfix", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    releaseType.IndexOf("Service Pack", StringComparison.OrdinalIgnoreCase) >= 0)
                                    continue;

                                int sysComp = ConvertToInt(sk.GetValue("SystemComponent"), 0);
                                string uninstallStr = Convert.ToString(sk.GetValue("UninstallString") ?? "").Trim();
                                string quietUninstallStr = Convert.ToString(sk.GetValue("QuietUninstallString") ?? "").Trim();

                                bool isSystem = (sysComp == 1) || (string.IsNullOrEmpty(uninstallStr) && string.IsNullOrEmpty(quietUninstallStr));
                                if (isSystem && !includeSystemComponents)
                                    continue;

                                string version = Convert.ToString(sk.GetValue("DisplayVersion") ?? "").Trim();
                                string publisher = Convert.ToString(sk.GetValue("Publisher") ?? "").Trim();
                                string installLoc = NormalizeDirectoryPath(Convert.ToString(sk.GetValue("InstallLocation") ?? "").Trim());
                                string displayIcon = CleanIconPath(Convert.ToString(sk.GetValue("DisplayIcon") ?? "").Trim());
                                string modifyPath = Convert.ToString(sk.GetValue("ModifyPath") ?? "").Trim();
                                string urlAbout = Convert.ToString(sk.GetValue("URLInfoAbout") ?? sk.GetValue("HelpLink") ?? "").Trim();
                                string dateRaw = Convert.ToString(sk.GetValue("InstallDate") ?? "").Trim();

                                string dedupKey = (displayName + "|" + version + "|" + (hive == RegistryHive.LocalMachine ? "LM" : "CU")).ToLowerInvariant();
                                if (dedup.Contains(dedupKey)) continue;
                                dedup.Add(dedupKey);

                                // 智能推断安装目录（当 InstallLocation 缺失时从图标或卸载程序路径反推，并做安全校验）
                                if (string.IsNullOrWhiteSpace(installLoc) || !Directory.Exists(installLoc))
                                {
                                    string inferred = InferSafeInstallLocation(displayIcon, uninstallStr);
                                    if (!string.IsNullOrEmpty(inferred)) installLoc = inferred;
                                }

                                long estKb = ConvertToLong(sk.GetValue("EstimatedSize"), 0);
                                long estBytes = estKb > 0 ? estKb * 1024L : 0L;

                                int dateSortKey;
                                string dateText = FormatInstallDate(dateRaw, installLoc, out dateSortKey);

                                string fullRegPath = BuildFullRegeditPath(hive, view, subPath + "\\" + subName);

                                // 检测卸载目标是否疑似已丢失（无效条目提示）
                                bool isBroken = CheckUninstallTargetBroken(uninstallStr, installLoc);

                                // 图标解析
                                ImageSource icon = ResolveDesktopAppIcon(displayIcon, uninstallStr, installLoc);

                                InstalledAppEntry entry = new InstalledAppEntry
                                {
                                    Id = hiveTag + "\\" + subName,
                                    DisplayName = displayName,
                                    DisplayVersion = version,
                                    Publisher = publisher,
                                    InstallDateRaw = dateRaw,
                                    InstallDateText = dateText,
                                    InstallDateSortKey = dateSortKey,
                                    InstallLocation = installLoc,
                                    UninstallString = uninstallStr,
                                    QuietUninstallString = quietUninstallStr,
                                    ModifyPath = modifyPath,
                                    DisplayIconPath = displayIcon,
                                    UrlInfoAbout = urlAbout,
                                    RegistryHiveTag = hiveTag,
                                    RegistrySubKeyPath = subPath + "\\" + subName,
                                    RegistrySubKeyName = subName,
                                    RegistryFullPath = fullRegPath,
                                    EstimatedSizeBytes = estBytes,
                                    Kind = AppEntryKind.Desktop,
                                    IsSystemComponent = isSystem,
                                    IsProtectedCore = CheckProtectedCore(displayName, publisher, installLoc),
                                    IsEntryBroken = isBroken,
                                    AppIcon = icon
                                };

                                list.Add(entry);
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        private class AppxDto
        {
            public string Name { get; set; }
            public string PackageFullName { get; set; }
            public string PackageFamilyName { get; set; }
            public string Version { get; set; }
            public string Publisher { get; set; }
            public string InstallLocation { get; set; }
            public bool NonRemovable { get; set; }
            public string SignatureKind { get; set; }
        }

        public List<InstalledAppEntry> LoadStoreApps(bool includeSystemApps)
        {
            List<InstalledAppEntry> list = new List<InstalledAppEntry>();
            try
            {
                string filter = includeSystemApps
                    ? "$_.IsFramework -eq $false -and $_.IsResourcePackage -eq $false"
                    : "$_.IsFramework -eq $false -and $_.IsResourcePackage -eq $false -and $_.NonRemovable -eq $false -and $_.SignatureKind -ne 'System'";

                string psCmd = "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; " +
                               "Get-AppxPackage | Where-Object { " + filter + " } | " +
                               "Select-Object Name,PackageFullName,PackageFamilyName,Version,Publisher,InstallLocation,NonRemovable,@{N='SignatureKind';E={$_.SignatureKind.ToString()}} | " +
                               "ConvertTo-Json -Compress";

                string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(psCmd));
                Tuple<int, string> res = RunPowerShellUtf8("-NoProfile -ExecutionPolicy Bypass -EncodedCommand " + encoded, 15000);
                if (res.Item1 != 0 || string.IsNullOrWhiteSpace(res.Item2))
                    return list;

                string json = res.Item2.Trim();
                if (json.StartsWith("{")) json = "[" + json + "]";

                JavaScriptSerializer ser = new JavaScriptSerializer();
                ser.MaxJsonLength = 16 * 1024 * 1024;
                List<AppxDto> pkgs = ser.Deserialize<List<AppxDto>>(json);
                if (pkgs == null) return list;

                foreach (AppxDto p in pkgs)
                {
                    if (p == null || string.IsNullOrWhiteSpace(p.PackageFullName)) continue;
                    string friendlyName = p.Name ?? p.PackageFullName;
                    string logoPath = string.Empty;
                    string pubDisplay = CleanAppxPublisher(p.Publisher);

                    TryReadAppxManifestInfo(p.PackageFullName, p.InstallLocation, ref friendlyName, ref pubDisplay, out logoPath);

                    int dateSortKey;
                    string dateText = FormatInstallDate("", p.InstallLocation, out dateSortKey);

                    long estBytes = QuickEstimateFolderSize(p.InstallLocation, 600);
                    ImageSource icon = LoadAppxLogoOrFallback(logoPath);

                    list.Add(new InstalledAppEntry
                    {
                        Id = "APPX\\" + p.PackageFullName,
                        DisplayName = friendlyName,
                        DisplayVersion = p.Version ?? "",
                        Publisher = pubDisplay,
                        InstallDateText = dateText,
                        InstallDateSortKey = dateSortKey,
                        InstallLocation = p.InstallLocation ?? "",
                        PackageFullName = p.PackageFullName,
                        PackageFamilyName = p.PackageFamilyName ?? "",
                        EstimatedSizeBytes = estBytes,
                        Kind = AppEntryKind.StoreUwp,
                        IsSystemComponent = string.Equals(p.SignatureKind, "System", StringComparison.OrdinalIgnoreCase),
                        IsNonRemovable = p.NonRemovable,
                        IsProtectedCore = p.NonRemovable || string.Equals(p.SignatureKind, "System", StringComparison.OrdinalIgnoreCase),
                        AppIcon = icon
                    });
                }
            }
            catch { }

            return list.OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
        }

        // ================= 2. 标准卸载 =================

        public bool RunStandardUninstall(InstalledAppEntry app, out string message)
        {
            message = string.Empty;
            if (app == null)
            {
                message = "未选择要卸载的软件。";
                return false;
            }

            if (app.Kind == AppEntryKind.StoreUwp)
            {
                if (app.IsNonRemovable)
                {
                    message = "该应用为 Windows 系统不可移除组件，已阻止卸载。";
                    return false;
                }
                string ps = string.Format("Remove-AppxPackage -Package '{0}' -ErrorAction Stop",
                    (app.PackageFullName ?? "").Replace("'", "''"));
                string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(ps));
                Tuple<int, string> r = RunPowerShellUtf8("-NoProfile -ExecutionPolicy Bypass -EncodedCommand " + encoded, 60000);
                if (r.Item1 == 0)
                {
                    message = "已成功卸载 Windows 商店应用：" + app.DisplayName;
                    return true;
                }
                message = "卸载商店应用失败：" + r.Item2;
                return false;
            }

            string rawCmd = !string.IsNullOrWhiteSpace(app.UninstallString)
                ? app.UninstallString
                : app.QuietUninstallString;

            if (string.IsNullOrWhiteSpace(rawCmd))
            {
                message = "该软件未提供官方卸载程序，建议使用「强力卸载」清理。";
                return false;
            }

            // 自动修正 MsiExec /I -> /X，避免弹出“修复”而不是“卸载”
            string normalizedCmd = NormalizeMsiUninstallCommand(rawCmd);
            string exe;
            string args;
            SplitCommandLine(normalizedCmd, out exe, out args);

            if (string.IsNullOrWhiteSpace(exe))
            {
                message = "无法解析卸载命令行：" + rawCmd;
                return false;
            }

            try
            {
                HashSet<int> beforeTempUninstPids = SnapshotTempUninstallerPids();
                Stopwatch sw = Stopwatch.StartNew();

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = exe;
                psi.Arguments = args ?? string.Empty;
                psi.UseShellExecute = true;
                if (!string.IsNullOrWhiteSpace(app.InstallLocation) && Directory.Exists(app.InstallLocation))
                    psi.WorkingDirectory = app.InstallLocation;

                using (Process proc = Process.Start(psi))
                {
                    if (proc != null)
                    {
                        proc.WaitForExit();
                    }
                }
                sw.Stop();

                // Inno Setup / NSIS 等卸载器常在启动后 1 秒内把自身复制到 %TEMP% 子进程并立刻退出父进程
                if (sw.ElapsedMilliseconds < 2500)
                {
                    Thread.Sleep(900);
                    WaitForSpawnedTempUninstaller(beforeTempUninstPids);
                }

                message = "官方卸载程序已执行完毕，正在准备深度残留扫描...";
                return true;
            }
            catch (System.ComponentModel.Win32Exception wex)
            {
                if (wex.NativeErrorCode == 1223)
                {
                    message = "用户取消了卸载提权 (UAC) 授权。";
                    return false;
                }
                message = "启动卸载程序失败：" + wex.Message;
                return false;
            }
            catch (Exception ex)
            {
                message = "启动卸载程序失败：" + ex.Message;
                return false;
            }
        }

        // ================= 3. 强力卸载前安全终止关联进程 =================

        public int TerminateAppProcesses(InstalledAppEntry app)
        {
            if (app == null || !IsSafeAppDirectory(app.InstallLocation)) return 0;
            int killed = 0;
            string normDir = Path.GetFullPath(app.InstallLocation).TrimEnd('\\') + "\\";
            int selfPid = Process.GetCurrentProcess().Id;

            try
            {
                foreach (Process p in Process.GetProcesses())
                {
                    try
                    {
                        if (p.Id == selfPid || p.Id <= 4) continue;
                        string procPath = NativeMethods.GetProcessPathByPid((uint)p.Id);
                        if (!string.IsNullOrEmpty(procPath) &&
                            procPath.StartsWith(normDir, StringComparison.OrdinalIgnoreCase))
                        {
                            p.Kill();
                            p.WaitForExit(2000);
                            killed++;
                        }
                    }
                    catch { }
                    finally
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
            catch { }

            return killed;
        }

        // ================= 4. 深度残留扫描器（Geek 核心逻辑） =================

        public LeftoverScanResult ScanLeftovers(InstalledAppEntry app, bool isForceRemoval)
        {
            LeftoverScanResult result = new LeftoverScanResult();
            if (app == null) return result;
            result.AppName = app.DisplayName;

            HashSet<string> addedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<string> tokens = BuildSafeMatchTokens(app);
            string pubToken = CleanVendorToken(app.Publisher);

            // 1. 扫描原安装目录残留
            if (IsSafeAppDirectory(app.InstallLocation) && Directory.Exists(app.InstallLocation))
            {
                AddDirectoryLeftover(result.Items, addedPaths, app.InstallLocation,
                    isForceRemoval ? "强力卸载：主程序安装目录" : "卸载后残留的程序安装目录");
            }

            // 2. 扫描 AppData (Local / Roaming) 与 ProgramData 残留目录
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string roamingApp = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

            string[] dataRoots = new string[] { localApp, roamingApp, progData };
            foreach (string root in dataRoots)
            {
                ScanDataRootForTokens(root, tokens, pubToken, result.Items, addedPaths);
            }

            // UWP 商店应用专属数据目录 (%LOCALAPPDATA%\Packages\<PackageFamilyName>)
            if (app.Kind == AppEntryKind.StoreUwp && !string.IsNullOrWhiteSpace(app.PackageFamilyName))
            {
                string pkgDataDir = Path.Combine(localApp, @"Packages\" + app.PackageFamilyName);
                if (Directory.Exists(pkgDataDir))
                {
                    AddDirectoryLeftover(result.Items, addedPaths, pkgDataDir, "商店应用本地缓存与配置数据目录");
                }
            }

            // 3. 扫描桌面与开始菜单失效快捷方式
            string[] shortcutRoots = new string[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)
            };
            foreach (string sr in shortcutRoots)
            {
                ScanShortcutsForLeftovers(sr, app.InstallLocation, tokens, isForceRemoval, result.Items, addedPaths);
            }

            // 4. 扫描注册表残留项
            if (app.Kind == AppEntryKind.Desktop)
            {
                // 4.1 原 Uninstall 项若依然存在
                if (!string.IsNullOrWhiteSpace(app.RegistrySubKeyPath) && DoesRegistryKeyExist(app.RegistryHiveTag, app.RegistrySubKeyPath))
                {
                    AddRegistryKeyLeftover(result.Items, addedPaths, app.RegistryHiveTag, app.RegistrySubKeyPath,
                        isForceRemoval ? "强力卸载：卸载注册表主键" : "卸载后仍残留的程序列表项");
                }

                // 4.2 HKCU / HKLM Software 下的软件配置键
                ScanSoftwareRegRoot("HKCU64", @"Software", tokens, pubToken, result.Items, addedPaths);
                ScanSoftwareRegRoot("HKLM64", @"SOFTWARE", tokens, pubToken, result.Items, addedPaths);
                ScanSoftwareRegRoot("HKLM32", @"SOFTWARE", tokens, pubToken, result.Items, addedPaths);

                // 4.3 指向已卸载安装目录的开机启动项 / App Paths / MUICache
                if (IsSafeAppDirectory(app.InstallLocation))
                {
                    ScanRegistryValuesReferencingDir("HKCU64", @"Software\Microsoft\Windows\CurrentVersion\Run", app.InstallLocation, "开机自启残留项", result.Items, addedPaths);
                    ScanRegistryValuesReferencingDir("HKLM64", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", app.InstallLocation, "系统开机自启残留项", result.Items, addedPaths);
                    ScanRegistryValuesReferencingDir("HKLM32", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", app.InstallLocation, "32位开机自启残留项", result.Items, addedPaths);
                    ScanRegistryValuesReferencingDir("HKCU64", @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache", app.InstallLocation, "系统界面名称缓存残留", result.Items, addedPaths);
                    ScanAppPathsReferencingDir("HKLM64", @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths", app.InstallLocation, result.Items, addedPaths);
                }
            }

            result.TotalBytes = result.Items.Sum(x => x.SizeBytes);
            result.Summary = result.Items.Count > 0
                ? string.Format("共发现 {0} 项残留（含文件/目录 {1} 项，注册表 {2} 项，预计可释放 {3}）",
                    result.Items.Count,
                    result.Items.Count(x => x.Kind != LeftoverItemKind.RegistryKey && x.Kind != LeftoverItemKind.RegistryValue),
                    result.Items.Count(x => x.Kind == LeftoverItemKind.RegistryKey || x.Kind == LeftoverItemKind.RegistryValue),
                    AppConfig.FormatSize(result.TotalBytes))
                : "未发现明显残留文件和注册表垃圾，该软件卸载非常干净！";

            return result;
        }

        // ================= 5. 执行残留清理（自动备份注册表至时光机） =================

        public LeftoverCleanReport CleanLeftovers(IEnumerable<LeftoverEntry> entries, Action<string, int> onProgress)
        {
            LeftoverCleanReport report = new LeftoverCleanReport();
            List<LeftoverEntry> selected = entries != null
                ? entries.Where(x => x != null && x.IsChecked).ToList()
                : new List<LeftoverEntry>();
            if (selected.Count == 0) return report;

            List<Dictionary<string, string>> regBackups = new List<Dictionary<string, string>>();
            int total = selected.Count;
            int idx = 0;

            foreach (LeftoverEntry item in selected)
            {
                idx++;
                if (onProgress != null)
                {
                    int pct = Math.Min(98, (idx * 98) / Math.Max(1, total));
                    onProgress(string.Format("正在清理 ({0}/{1})：{2}", idx, total, item.DisplayPath), pct);
                }
                try
                {
                    if (item.Kind == LeftoverItemKind.File || item.Kind == LeftoverItemKind.Shortcut)
                    {
                        if (File.Exists(item.Path))
                        {
                            File.SetAttributes(item.Path, FileAttributes.Normal);
                            File.Delete(item.Path);
                            report.RemovedFiles++;
                            report.FreedBytes += item.SizeBytes;
                        }
                    }
                    else if (item.Kind == LeftoverItemKind.Directory)
                    {
                        if (Directory.Exists(item.Path) && IsSafeAppDirectory(item.Path))
                        {
                            int skippedInDir;
                            bool dirRemoved = DeleteDirectoryRobust(item.Path, out skippedInDir);
                            if (dirRemoved)
                            {
                                report.RemovedDirs++;
                                report.FreedBytes += item.SizeBytes;
                            }
                            else
                            {
                                report.SkippedItems += Math.Max(1, skippedInDir);
                            }
                        }
                        else
                        {
                            report.SkippedItems++;
                        }
                    }
                    else if (item.Kind == LeftoverItemKind.RegistryValue)
                    {
                        Dictionary<string, string> snap = BackupAndDeleteRegValue(item.RegistryHiveTag, item.Path, item.ExtraValueName);
                        if (snap != null)
                        {
                            regBackups.Add(snap);
                            report.RemovedRegItems++;
                        }
                        else
                        {
                            report.SkippedItems++;
                        }
                    }
                    else if (item.Kind == LeftoverItemKind.RegistryKey)
                    {
                        List<Dictionary<string, string>> snaps = BackupAndDeleteRegKeyTree(item.RegistryHiveTag, item.Path);
                        if (snaps != null && snaps.Count > 0)
                        {
                            regBackups.AddRange(snaps);
                            report.RemovedRegItems++;
                        }
                        else
                        {
                            report.SkippedItems++;
                        }
                    }
                }
                catch
                {
                    report.SkippedItems++;
                }
            }

            if (regBackups.Count > 0)
            {
                AppConfig.EnsureDirectories();
                string bakFile = Path.Combine(
                    AppConfig.BackupDir,
                    string.Format("RegClean_{0:yyyyMMdd_HHmmss}.json", DateTime.Now));
                AppConfig.SaveJson(bakFile, regBackups);
                report.RegistryBackupPath = bakFile;
            }

            return report;
        }

        // ================= 6. 后台补算缺失体积 & 批量清无效条目 & 快捷工具 =================

        public void FillMissingDesktopAppSizes(
            List<InstalledAppEntry> apps,
            Action<InstalledAppEntry, long> onSizeComputed,
            CancellationToken token)
        {
            if (apps == null || apps.Count == 0) return;
            List<InstalledAppEntry> targets = apps.Where(a =>
                a != null &&
                a.Kind == AppEntryKind.Desktop &&
                a.EstimatedSizeBytes <= 0 &&
                IsSafeAppDirectory(a.InstallLocation) &&
                Directory.Exists(a.InstallLocation)).ToList();

            if (targets.Count == 0) return;

            ParallelOptions opts = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min(3, Math.Max(2, Environment.ProcessorCount)),
                CancellationToken = token
            };

            try
            {
                Parallel.ForEach(targets, opts, delegate(InstalledAppEntry app)
                {
                    if (token.IsCancellationRequested) return;
                    try
                    {
                        long sz = QuickEstimateFolderSize(app.InstallLocation, 8000);
                        if (sz > 0 && onSizeComputed != null)
                            onSizeComputed(app, sz);
                    }
                    catch { }
                });
            }
            catch (OperationCanceledException) { }
        }

        public bool RemoveAllBrokenEntries(IEnumerable<InstalledAppEntry> apps, out int removedCount, out string message)
        {
            removedCount = 0;
            List<InstalledAppEntry> broken = apps != null
                ? apps.Where(a => a != null && a.Kind == AppEntryKind.Desktop && a.IsEntryBroken && !string.IsNullOrWhiteSpace(a.RegistrySubKeyPath)).ToList()
                : new List<InstalledAppEntry>();

            if (broken.Count == 0)
            {
                message = "当前没有检测到疑似残留的无效卸载条目。";
                return true;
            }

            List<Dictionary<string, string>> allSnaps = new List<Dictionary<string, string>>();
            int skippedAdmin = 0;

            foreach (InstalledAppEntry app in broken)
            {
                bool isLm = app.RegistryHiveTag != null && app.RegistryHiveTag.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase);
                if (isLm && !PrivilegeHelper.IsAdministrator())
                {
                    skippedAdmin++;
                    continue;
                }

                List<Dictionary<string, string>> snaps = BackupAndDeleteRegKeyTree(app.RegistryHiveTag, app.RegistrySubKeyPath);
                if (snaps != null && snaps.Count > 0)
                {
                    allSnaps.AddRange(snaps);
                    removedCount++;
                }
            }

            if (allSnaps.Count > 0)
            {
                AppConfig.EnsureDirectories();
                string bakFile = Path.Combine(
                    AppConfig.BackupDir,
                    string.Format("RegClean_{0:yyyyMMdd_HHmmss}.json", DateTime.Now));
                AppConfig.SaveJson(bakFile, allSnaps);
            }

            if (removedCount > 0)
            {
                message = skippedAdmin > 0
                    ? string.Format("已清理 {0} 条无效卸载条目（另有 {1} 条系统级条目需提权模式清理；已自动备份至时光机）。", removedCount, skippedAdmin)
                    : string.Format("已一键清理全部 {0} 条无效卸载条目（原注册表已自动备份至时光机还原中心）。", removedCount);
                return true;
            }

            message = skippedAdmin > 0
                ? string.Format("有 {0} 条系统级无效条目需要管理员权限才能删除，请以管理员身份运行程序后再试。", skippedAdmin)
                : "未能移除无效条目，请刷新后重试。";
            return false;
        }

        public string GuessPrimaryExecutableName(InstalledAppEntry app)
        {
            if (app == null) return string.Empty;
            string iconExe = PrivilegeHelper.ExtractExecutableFromCommand(app.DisplayIconPath);
            if (!string.IsNullOrWhiteSpace(iconExe) && iconExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return Path.GetFileName(iconExe);

            if (!string.IsNullOrWhiteSpace(app.InstallLocation) && Directory.Exists(app.InstallLocation))
            {
                try
                {
                    string exe = Directory.GetFiles(app.InstallLocation, "*.exe", SearchOption.TopDirectoryOnly)
                        .FirstOrDefault(f => f.IndexOf("unins", StringComparison.OrdinalIgnoreCase) < 0);
                    if (!string.IsNullOrEmpty(exe))
                        return Path.GetFileName(exe);
                }
                catch { }
            }
            return string.Empty;
        }

        public bool RemoveUninstallEntryOnly(InstalledAppEntry app, out string message)
        {
            message = string.Empty;
            if (app == null || app.Kind != AppEntryKind.Desktop || string.IsNullOrWhiteSpace(app.RegistrySubKeyPath))
            {
                message = "仅支持移除桌面软件的注册表卸载条目。";
                return false;
            }

            bool isLm = app.RegistryHiveTag != null && app.RegistryHiveTag.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase);
            if (isLm && !PrivilegeHelper.IsAdministrator())
            {
                message = "移除 HKLM 系统级卸载条目需要管理员权限，请以管理员身份运行程序后再试。";
                return false;
            }

            List<Dictionary<string, string>> snaps = BackupAndDeleteRegKeyTree(app.RegistryHiveTag, app.RegistrySubKeyPath);
            if (snaps != null && snaps.Count > 0)
            {
                AppConfig.EnsureDirectories();
                string bakFile = Path.Combine(
                    AppConfig.BackupDir,
                    string.Format("RegClean_{0:yyyyMMdd_HHmmss}.json", DateTime.Now));
                AppConfig.SaveJson(bakFile, snaps);
                message = string.Format("已移除条目 [{0}]（原注册表已自动备份至时光机还原中心）。", app.DisplayName);
                return true;
            }

            message = "无法移除该注册表条目，可能已被删除或权限不足。";
            return false;
        }

        public static bool OpenInRegedit(string fullRegPath, out string message)
        {
            message = string.Empty;
            if (string.IsNullOrWhiteSpace(fullRegPath))
            {
                message = "该条目没有对应的注册表路径。";
                return false;
            }

            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Applets\Regedit"))
                {
                    if (key != null)
                        key.SetValue("LastKey", "计算机\\" + fullRegPath, RegistryValueKind.String);
                }
                Process.Start(new ProcessStartInfo("regedit.exe") { UseShellExecute = true });
                message = "已打开注册表编辑器并定位至：" + fullRegPath;
                return true;
            }
            catch (Exception ex)
            {
                message = "打开注册表失败：" + ex.Message;
                return false;
            }
        }

        public static bool ExportAppsToHtml(IEnumerable<InstalledAppEntry> apps, string filePath, out string message)
        {
            try
            {
                List<InstalledAppEntry> list = apps != null ? apps.ToList() : new List<InstalledAppEntry>();
                long totalSize = list.Sum(x => x.EstimatedSizeBytes);
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">");
                sb.AppendLine("<title>DAFT CLEAN 已安装软件清单</title>");
                sb.AppendLine("<style>");
                sb.AppendLine("body{font-family:'Microsoft YaHei UI',sans-serif;background:#0b1120;color:#e2e8f0;margin:0;padding:28px;}");
                sb.AppendLine("h1{margin:0 0 8px;font-size:22px;color:#f8fafc;} .meta{color:#94a3b8;font-size:13px;margin-bottom:18px;}");
                sb.AppendLine("table{width:100%;border-collapse:collapse;background:#111a2e;border:1px solid #1e2f54;border-radius:8px;overflow:hidden;}");
                sb.AppendLine("th,td{padding:10px 12px;text-align:left;border-bottom:1px solid #1a2847;font-size:13px;}");
                sb.AppendLine("th{background:#0d1426;color:#93c5fd;font-weight:600;} tr:hover td{background:#16213a;}");
                sb.AppendLine(".size{color:#d9ff00;font-weight:600;white-space:nowrap;} .dim{color:#94a3b8;}");
                sb.AppendLine("</style></head><body>");
                sb.AppendFormat("<h1>DAFT CLEAN 已安装软件清单</h1><div class=\"meta\">导出时间：{0:yyyy-MM-dd HH:mm:ss} · 共 {1} 款软件 · 估算总占用：{2}</div>",
                    DateTime.Now, list.Count, AppConfig.FormatSize(totalSize));
                sb.AppendLine("<table><thead><tr><th>软件名称</th><th>类型</th><th>版本</th><th>发布者</th><th>安装日期</th><th>大小</th><th>安装路径</th></tr></thead><tbody>");
                foreach (InstalledAppEntry a in list)
                {
                    sb.AppendFormat("<tr><td>{0}</td><td class=\"dim\">{1}</td><td class=\"dim\">{2}</td><td class=\"dim\">{3}</td><td class=\"dim\">{4}</td><td class=\"size\">{5}</td><td class=\"dim\">{6}</td></tr>\r\n",
                        HtmlEncode(a.DisplayName),
                        HtmlEncode(a.KindBadgeText),
                        HtmlEncode(a.DisplayVersion),
                        HtmlEncode(a.Publisher),
                        HtmlEncode(a.InstallDateText),
                        HtmlEncode(a.SizeText),
                        HtmlEncode(a.InstallLocation));
                }
                sb.AppendLine("</tbody></table></body></html>");
                File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
                message = string.Format("已导出 {0} 款软件清单至：{1}", list.Count, filePath);
                return true;
            }
            catch (Exception ex)
            {
                message = "导出 HTML 清单失败：" + ex.Message;
                return false;
            }
        }

        // ================= 内部辅助与安全防护实现 =================

        private static string HtmlEncode(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        private static bool IsSafeAppDirectory(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return false;
            try
            {
                string full = Path.GetFullPath(dir).TrimEnd('\\');
                if (full.Length <= 3) return false; // 根目录如 C:

                string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
                string sysDir = Environment.SystemDirectory.TrimEnd('\\');
                string pf64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\');
                string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd('\\');
                string progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData).TrimEnd('\\');
                string userProf = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
                string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData).TrimEnd('\\');
                string roamApp = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData).TrimEnd('\\');
                string tempDir = Path.GetTempPath().TrimEnd('\\');

                if (full.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)) return false;
                if (full.StartsWith(sysDir, StringComparison.OrdinalIgnoreCase)) return false;
                if (string.Equals(full, pf64, StringComparison.OrdinalIgnoreCase)) return false;
                if (string.Equals(full, pf86, StringComparison.OrdinalIgnoreCase)) return false;
                if (string.Equals(full, progData, StringComparison.OrdinalIgnoreCase)) return false;
                if (string.Equals(full, userProf, StringComparison.OrdinalIgnoreCase)) return false;
                if (string.Equals(full, localApp, StringComparison.OrdinalIgnoreCase)) return false;
                if (string.Equals(full, roamApp, StringComparison.OrdinalIgnoreCase)) return false;
                if (string.Equals(full, tempDir, StringComparison.OrdinalIgnoreCase)) return false;

                // 防止误删根目录的一级公共目录（如 C:\Program Files\Common Files 或 C:\Program Files\WindowsApps）
                string leaf = Path.GetFileName(full);
                if (string.IsNullOrWhiteSpace(leaf) || GenericFolderNames.Contains(leaf))
                    return false;

                // 不能删除 DAFT CLEAN 自身目录
                string selfDir = (Path.GetDirectoryName(PrivilegeHelper.GetExecutablePath()) ?? "").TrimEnd('\\');
                if (!string.IsNullOrEmpty(selfDir) &&
                    (string.Equals(full, selfDir, StringComparison.OrdinalIgnoreCase) ||
                     selfDir.StartsWith(full + "\\", StringComparison.OrdinalIgnoreCase)))
                    return false;

                return true;
            }
            catch
            {
                return false;
            }
        }

        private static List<string> BuildSafeMatchTokens(InstalledAppEntry app)
        {
            List<string> raw = new List<string>();
            if (!string.IsNullOrWhiteSpace(app.DisplayName))
            {
                string dn = app.DisplayName.Trim();
                raw.Add(dn);
                // 去除版本号与括号后缀（例如 "QQMusic 19.52 (64-bit)" -> "QQMusic"）
                string stripped = Regex.Replace(dn, @"\s*\([^)]*\)", "").Trim();
                stripped = Regex.Replace(stripped, @"\s+v?\d+(\.\d+)*.*$", "", RegexOptions.IgnoreCase).Trim();
                if (!string.IsNullOrWhiteSpace(stripped)) raw.Add(stripped);
            }

            if (IsSafeAppDirectory(app.InstallLocation))
            {
                string leaf = Path.GetFileName(app.InstallLocation.TrimEnd('\\'));
                if (!string.IsNullOrWhiteSpace(leaf)) raw.Add(leaf);
            }

            if (!string.IsNullOrWhiteSpace(app.RegistrySubKeyName) &&
                !app.RegistrySubKeyName.StartsWith("{"))
            {
                string keyClean = Regex.Replace(app.RegistrySubKeyName, @"_is\d+$", "", RegexOptions.IgnoreCase).Trim();
                if (!string.IsNullOrWhiteSpace(keyClean)) raw.Add(keyClean);
            }

            if (!string.IsNullOrWhiteSpace(app.PackageFamilyName))
            {
                int us = app.PackageFamilyName.IndexOf('_');
                string basePkg = us > 0 ? app.PackageFamilyName.Substring(0, us) : app.PackageFamilyName;
                if (!string.IsNullOrWhiteSpace(basePkg)) raw.Add(basePkg);
            }

            List<string> safe = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string t in raw)
            {
                string clean = (t ?? "").Trim();
                if (clean.Length < 3) continue;
                if (GenericFolderNames.Contains(clean)) continue;
                if (seen.Add(clean)) safe.Add(clean);
            }
            return safe;
        }

        private static string CleanVendorToken(string publisher)
        {
            if (string.IsNullOrWhiteSpace(publisher)) return string.Empty;
            string p = publisher.Trim();
            p = Regex.Replace(p, @",?\s*(Inc\.?|Corp\.?|Corporation|Ltd\.?|Co\.?,?\s*Ltd\.?|LLC|Technology|Software|Technologies)$", "", RegexOptions.IgnoreCase).Trim();
            return p.Length >= 3 ? p : string.Empty;
        }

        private static bool IsTokenFolderMatch(string folderName, List<string> tokens)
        {
            if (string.IsNullOrWhiteSpace(folderName) || GenericFolderNames.Contains(folderName))
                return false;
            foreach (string tok in tokens)
            {
                if (string.Equals(folderName, tok, StringComparison.OrdinalIgnoreCase))
                    return true;
                // 去除空格后完全一致（如 "Baidu Netdisk" 与 "BaiduNetdisk"）
                if (string.Equals(folderName.Replace(" ", ""), tok.Replace(" ", ""), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static void ScanDataRootForTokens(
            string root, List<string> tokens, string pubToken,
            List<LeftoverEntry> list, HashSet<string> added)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
            try
            {
                foreach (string dir in Directory.GetDirectories(root))
                {
                    string name = Path.GetFileName(dir);
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    if (IsTokenFolderMatch(name, tokens))
                    {
                        if (IsSafeAppDirectory(dir))
                            AddDirectoryLeftover(list, added, dir, "应用配置/缓存残留目录");
                        continue;
                    }

                    // 若为厂商目录（如 AppData\Roaming\Kingsoft），仅向下一层精准匹配该软件子目录，绝不删整个厂商目录
                    if (!string.IsNullOrEmpty(pubToken) &&
                        (string.Equals(name, pubToken, StringComparison.OrdinalIgnoreCase) ||
                         name.IndexOf(pubToken, StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        try
                        {
                            foreach (string sub in Directory.GetDirectories(dir))
                            {
                                string subName = Path.GetFileName(sub);
                                if (IsTokenFolderMatch(subName, tokens) && IsSafeAppDirectory(sub))
                                    AddDirectoryLeftover(list, added, sub, "厂商目录下的应用专属残留");
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        private static void ScanShortcutsForLeftovers(
            string root, string installLoc, List<string> tokens, bool isForceRemoval,
            List<LeftoverEntry> list, HashSet<string> added)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
            string normInstall = IsSafeAppDirectory(installLoc) ? (Path.GetFullPath(installLoc).TrimEnd('\\') + "\\") : "";

            try
            {
                foreach (string lnk in Directory.GetFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    try
                    {
                        string target = ShortcutHelper.ResolveShortcutTarget(lnk);
                        string lnkBase = Path.GetFileNameWithoutExtension(lnk);
                        bool pointsToInstall = !string.IsNullOrEmpty(normInstall) &&
                                               !string.IsNullOrEmpty(target) &&
                                               target.StartsWith(normInstall, StringComparison.OrdinalIgnoreCase);

                        bool brokenAndNameMatch = !string.IsNullOrEmpty(target) &&
                                                  !File.Exists(target) &&
                                                  !Directory.Exists(target) &&
                                                  IsTokenFolderMatch(lnkBase, tokens);

                        if (pointsToInstall || brokenAndNameMatch)
                        {
                            if (added.Add("FILE:" + lnk))
                            {
                                long sz = 0;
                                try { sz = new FileInfo(lnk).Length; } catch { }
                                list.Add(new LeftoverEntry
                                {
                                    Kind = LeftoverItemKind.Shortcut,
                                    Path = lnk,
                                    Detail = pointsToInstall
                                        ? (isForceRemoval ? "强力卸载：指向程序目录的快捷方式" : "指向已卸载目录的失效快捷方式")
                                        : "目标已不存在的残留快捷方式",
                                    SizeBytes = sz
                                });
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static void ScanSoftwareRegRoot(
            string hiveTag, string rootSubPath, List<string> tokens, string pubToken,
            List<LeftoverEntry> list, HashSet<string> added)
        {
            try
            {
                using (RegistryKey baseKey = OpenHiveBase(hiveTag))
                using (RegistryKey root = baseKey.OpenSubKey(rootSubPath, false))
                {
                    if (root == null) return;
                    foreach (string name in root.GetSubKeyNames())
                    {
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        if (IsTokenFolderMatch(name, tokens))
                        {
                            AddRegistryKeyLeftover(list, added, hiveTag, rootSubPath + "\\" + name, "软件配置注册表残留键");
                            continue;
                        }

                        if (!string.IsNullOrEmpty(pubToken) &&
                            (string.Equals(name, pubToken, StringComparison.OrdinalIgnoreCase) ||
                             name.IndexOf(pubToken, StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            try
                            {
                                using (RegistryKey pubKey = root.OpenSubKey(name, false))
                                {
                                    if (pubKey == null) continue;
                                    foreach (string sub in pubKey.GetSubKeyNames())
                                    {
                                        if (IsTokenFolderMatch(sub, tokens))
                                        {
                                            AddRegistryKeyLeftover(list, added, hiveTag,
                                                rootSubPath + "\\" + name + "\\" + sub, "厂商键下的软件专属残留");
                                        }
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }
        }

        private static void ScanRegistryValuesReferencingDir(
            string hiveTag, string subPath, string installLoc, string detail,
            List<LeftoverEntry> list, HashSet<string> added)
        {
            string norm = Path.GetFullPath(installLoc).TrimEnd('\\') + "\\";
            try
            {
                using (RegistryKey baseKey = OpenHiveBase(hiveTag))
                using (RegistryKey key = baseKey.OpenSubKey(subPath, false))
                {
                    if (key == null) return;
                    foreach (string valName in key.GetValueNames())
                    {
                        string valStr = Convert.ToString(key.GetValue(valName) ?? "");
                        if (valName.IndexOf(norm, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            valStr.IndexOf(norm, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            string unique = "REGVAL:" + hiveTag + "\\" + subPath + "|" + valName;
                            if (added.Add(unique))
                            {
                                list.Add(new LeftoverEntry
                                {
                                    Kind = LeftoverItemKind.RegistryValue,
                                    RegistryHiveTag = hiveTag,
                                    Path = subPath,
                                    ExtraValueName = valName,
                                    Detail = detail
                                });
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private static void ScanAppPathsReferencingDir(
            string hiveTag, string appPathsRoot, string installLoc,
            List<LeftoverEntry> list, HashSet<string> added)
        {
            string norm = Path.GetFullPath(installLoc).TrimEnd('\\') + "\\";
            try
            {
                using (RegistryKey baseKey = OpenHiveBase(hiveTag))
                using (RegistryKey root = baseKey.OpenSubKey(appPathsRoot, false))
                {
                    if (root == null) return;
                    foreach (string sub in root.GetSubKeyNames())
                    {
                        try
                        {
                            using (RegistryKey sk = root.OpenSubKey(sub, false))
                            {
                                if (sk == null) continue;
                                string defVal = Convert.ToString(sk.GetValue("") ?? "");
                                string pathVal = Convert.ToString(sk.GetValue("Path") ?? "");
                                if (defVal.IndexOf(norm, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    pathVal.IndexOf(norm, StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    AddRegistryKeyLeftover(list, added, hiveTag, appPathsRoot + "\\" + sub, "App Paths 应用程序路径残留");
                                }
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        private static void AddDirectoryLeftover(List<LeftoverEntry> list, HashSet<string> added, string dir, string detail)
        {
            string norm = Path.GetFullPath(dir).TrimEnd('\\');
            if (!added.Add("DIR:" + norm)) return;
            long size = QuickEstimateFolderSize(norm, 2000);
            list.Add(new LeftoverEntry
            {
                Kind = LeftoverItemKind.Directory,
                Path = norm,
                Detail = detail,
                SizeBytes = size
            });
        }

        private static void AddRegistryKeyLeftover(List<LeftoverEntry> list, HashSet<string> added, string hiveTag, string subPath, string detail)
        {
            string unique = "REGKEY:" + hiveTag + "\\" + subPath;
            if (!added.Add(unique)) return;
            list.Add(new LeftoverEntry
            {
                Kind = LeftoverItemKind.RegistryKey,
                RegistryHiveTag = hiveTag,
                Path = subPath,
                Detail = string.Format("{0} ({1})", detail, hiveTag)
            });
        }

        private static bool DoesRegistryKeyExist(string hiveTag, string subPath)
        {
            try
            {
                using (RegistryKey baseKey = OpenHiveBase(hiveTag))
                using (RegistryKey k = baseKey.OpenSubKey(subPath, false))
                {
                    return k != null;
                }
            }
            catch { return false; }
        }

        private static RegistryKey OpenHiveBase(string hiveTag)
        {
            if (string.Equals(hiveTag, "HKLM32", StringComparison.OrdinalIgnoreCase))
                return RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            if (string.Equals(hiveTag, "HKLM64", StringComparison.OrdinalIgnoreCase))
                return RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            if (string.Equals(hiveTag, "HKCU32", StringComparison.OrdinalIgnoreCase))
                return RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry32);
            return RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        }

        private static string GetRestoreHivePrefix(string hiveTag)
        {
            if (hiveTag != null && hiveTag.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase))
                return @"HKLM\";
            return @"HKCU\";
        }

        private static Dictionary<string, string> BackupAndDeleteRegValue(string hiveTag, string subPath, string valName)
        {
            try
            {
                using (RegistryKey baseKey = OpenHiveBase(hiveTag))
                using (RegistryKey k = baseKey.OpenSubKey(subPath, true))
                {
                    if (k == null) return null;
                    object val = k.GetValue(valName);
                    if (val == null) return null;
                    RegistryValueKind kind = k.GetValueKind(valName);
                    Dictionary<string, string> snap = new Dictionary<string, string>();
                    snap["Type"] = "Value";
                    snap["Key"] = GetRestoreHivePrefix(hiveTag) + subPath;
                    snap["HiveView"] = hiveTag ?? "HKCU64";
                    snap["ValueName"] = valName;
                    snap["ValueKind"] = kind.ToString();
                    snap["OldData"] = BackupRestoreService.SerializeRegistryValueData(val, kind);
                    k.DeleteValue(valName, false);
                    return snap;
                }
            }
            catch { return null; }
        }

        private static List<Dictionary<string, string>> BackupAndDeleteRegKeyTree(string hiveTag, string subPath)
        {
            List<Dictionary<string, string>> snaps = new List<Dictionary<string, string>>();
            try
            {
                using (RegistryKey baseKey = OpenHiveBase(hiveTag))
                {
                    using (RegistryKey k = baseKey.OpenSubKey(subPath, false))
                    {
                        if (k == null) return null;
                        CollectRegKeySnapshotRecursive(k, hiveTag, GetRestoreHivePrefix(hiveTag) + subPath, snaps, 0);
                    }
                    baseKey.DeleteSubKeyTree(subPath, false);
                    return snaps;
                }
            }
            catch { return null; }
        }

        private static void CollectRegKeySnapshotRecursive(RegistryKey key, string hiveTag, string fullKeyPath, List<Dictionary<string, string>> snaps, int depth)
        {
            if (depth > 6 || snaps.Count > 200) return;
            Dictionary<string, string> rec = new Dictionary<string, string>();
            rec["Type"] = "Key";
            rec["Key"] = fullKeyPath;
            rec["HiveView"] = hiveTag ?? "HKCU64";
            foreach (string vn in key.GetValueNames())
            {
                try
                {
                    object val = key.GetValue(vn);
                    RegistryValueKind kind = key.GetValueKind(vn);
                    string safeName = string.IsNullOrEmpty(vn) ? "(Default)" : vn;
                    rec["Val_" + safeName] = BackupRestoreService.SerializeRegistryValueData(val, kind);
                    rec["Kind_" + safeName] = kind.ToString();
                }
                catch { }
            }
            snaps.Add(rec);

            foreach (string sub in key.GetSubKeyNames())
            {
                try
                {
                    using (RegistryKey child = key.OpenSubKey(sub, false))
                    {
                        if (child != null)
                            CollectRegKeySnapshotRecursive(child, hiveTag, fullKeyPath + "\\" + sub, snaps, depth + 1);
                    }
                }
                catch { }
            }
        }

        private static bool DeleteDirectoryRobust(string dir, out int skippedFiles)
        {
            skippedFiles = 0;
            try
            {
                foreach (string file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                        File.Delete(file);
                    }
                    catch { skippedFiles++; }
                }

                // 由深到浅删除子目录
                string[] subDirs = Directory.GetDirectories(dir, "*", SearchOption.AllDirectories)
                    .OrderByDescending(d => d.Length).ToArray();
                foreach (string sd in subDirs)
                {
                    try
                    {
                        File.SetAttributes(sd, FileAttributes.Normal);
                        Directory.Delete(sd, false);
                    }
                    catch { }
                }

                File.SetAttributes(dir, FileAttributes.Normal);
                Directory.Delete(dir, false);
                return !Directory.Exists(dir);
            }
            catch
            {
                return !Directory.Exists(dir);
            }
        }

        private static long QuickEstimateFolderSize(string dir, int maxFiles)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return 0;
            long total = 0;
            int count = 0;
            Stack<string> stack = new Stack<string>();
            stack.Push(dir);

            while (stack.Count > 0 && count < maxFiles)
            {
                string cur = stack.Pop();
                NativeMethods.WIN32_FIND_DATAW fd;
                IntPtr handle = NativeMethods.FindFirstFileExW(
                    Path.Combine(cur, "*"),
                    NativeMethods.FindExInfoBasic,
                    out fd,
                    NativeMethods.FindExSearchNameMatch,
                    IntPtr.Zero,
                    NativeMethods.FIND_FIRST_EX_LARGE_FETCH);
                if (handle == NativeMethods.INVALID_HANDLE_VALUE) continue;
                try
                {
                    do
                    {
                        string name = fd.cFileName;
                        if (name == "." || name == "..") continue;
                        bool isReparse = (fd.dwFileAttributes & 0x400u) != 0;
                        if (isReparse) continue;

                        if ((fd.dwFileAttributes & 0x10u) != 0)
                        {
                            stack.Push(Path.Combine(cur, name));
                        }
                        else
                        {
                            total += fd.FileSize;
                            count++;
                            if (count >= maxFiles) break;
                        }
                    } while (NativeMethods.FindNextFileW(handle, out fd));
                }
                finally
                {
                    NativeMethods.FindClose(handle);
                }
            }
            return total;
        }

        private static string NormalizeDirectoryPath(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
            if (File.Exists(s)) s = Path.GetDirectoryName(s);
            return (s ?? "").TrimEnd('\\');
        }

        private static string CleanIconPath(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = Environment.ExpandEnvironmentVariables(raw.Trim());
            int comma = s.LastIndexOf(',');
            if (comma > 2)
            {
                string after = s.Substring(comma + 1).Trim();
                int dummy;
                if (int.TryParse(after, out dummy))
                    s = s.Substring(0, comma);
            }
            return s.Trim().Trim('"');
        }

        private static string InferSafeInstallLocation(string displayIcon, string uninstallStr)
        {
            string[] candidates = new string[]
            {
                PrivilegeHelper.ExtractExecutableFromCommand(displayIcon),
                PrivilegeHelper.ExtractExecutableFromCommand(uninstallStr)
            };
            foreach (string c in candidates)
            {
                if (string.IsNullOrWhiteSpace(c)) continue;
                try
                {
                    string dir = File.Exists(c) ? Path.GetDirectoryName(c) : (Directory.Exists(c) ? c : "");
                    if (IsSafeAppDirectory(dir) && Directory.Exists(dir))
                        return dir.TrimEnd('\\');
                }
                catch { }
            }
            return string.Empty;
        }

        private static bool CheckUninstallTargetBroken(string uninstallStr, string installLoc)
        {
            if (string.IsNullOrWhiteSpace(uninstallStr)) return false;
            if (uninstallStr.IndexOf("msiexec", StringComparison.OrdinalIgnoreCase) >= 0 ||
                uninstallStr.IndexOf("rundll32", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;

            string exe = PrivilegeHelper.ExtractExecutableFromCommand(uninstallStr);
            if (!string.IsNullOrWhiteSpace(exe) && exe.Length > 3 && exe[1] == ':' && !File.Exists(exe))
            {
                if (string.IsNullOrWhiteSpace(installLoc) || !Directory.Exists(installLoc))
                    return true;
            }
            return false;
        }

        private static ImageSource ResolveDesktopAppIcon(string displayIcon, string uninstallStr, string installLoc)
        {
            if (!string.IsNullOrWhiteSpace(displayIcon) && File.Exists(displayIcon))
                return IconHelper.GetFileIcon(displayIcon);

            string uExe = PrivilegeHelper.ExtractExecutableFromCommand(uninstallStr);
            if (!string.IsNullOrWhiteSpace(uExe) && File.Exists(uExe) &&
                uExe.IndexOf("msiexec", StringComparison.OrdinalIgnoreCase) < 0)
                return IconHelper.GetFileIcon(uExe);

            if (!string.IsNullOrWhiteSpace(installLoc) && Directory.Exists(installLoc))
            {
                try
                {
                    string firstExe = Directory.GetFiles(installLoc, "*.exe", SearchOption.TopDirectoryOnly)
                        .FirstOrDefault(f => f.IndexOf("unins", StringComparison.OrdinalIgnoreCase) < 0);
                    if (!string.IsNullOrEmpty(firstExe))
                        return IconHelper.GetFileIcon(firstExe);
                }
                catch { }
            }

            return IconHelper.GetFallbackAppIcon();
        }

        private static bool CheckProtectedCore(string name, string publisher, string installLoc)
        {
            string lower = ((name ?? "") + " " + (publisher ?? "") + " " + (installLoc ?? "")).ToLowerInvariant();
            for (int i = 0; i < ProtectedCoreKeywords.Length; i++)
            {
                if (lower.Contains(ProtectedCoreKeywords[i]))
                    return true;
            }
            return false;
        }

        private static string FormatInstallDate(string raw, string installLoc, out int sortKey)
        {
            sortKey = 0;
            if (!string.IsNullOrWhiteSpace(raw) && raw.Length == 8)
            {
                DateTime dt;
                if (DateTime.TryParseExact(raw, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
                {
                    sortKey = dt.Year * 10000 + dt.Month * 100 + dt.Day;
                    return dt.ToString("yyyy-MM-dd");
                }
            }
            if (!string.IsNullOrWhiteSpace(installLoc) && Directory.Exists(installLoc))
            {
                try
                {
                    DateTime ct = Directory.GetCreationTime(installLoc);
                    if (ct.Year >= 2000)
                    {
                        sortKey = ct.Year * 10000 + ct.Month * 100 + ct.Day;
                        return ct.ToString("yyyy-MM-dd");
                    }
                }
                catch { }
            }
            return "-";
        }

        private static string BuildFullRegeditPath(RegistryHive hive, RegistryView view, string subPath)
        {
            string root = hive == RegistryHive.LocalMachine ? "HKEY_LOCAL_MACHINE" : "HKEY_CURRENT_USER";
            if (hive == RegistryHive.LocalMachine && view == RegistryView.Registry32 &&
                subPath.StartsWith(@"SOFTWARE\", StringComparison.OrdinalIgnoreCase))
            {
                return root + @"\SOFTWARE\WOW6432Node\" + subPath.Substring(9);
            }
            return root + "\\" + subPath;
        }

        private static string NormalizeMsiUninstallCommand(string raw)
        {
            if (raw.IndexOf("msiexec", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return Regex.Replace(raw, @"(?i)(^|\s)/I(\s*\{)", "$1/X$2");
            }
            return raw;
        }

        private static void SplitCommandLine(string cmd, out string exe, out string args)
        {
            exe = string.Empty;
            args = string.Empty;
            if (string.IsNullOrWhiteSpace(cmd)) return;

            string s = Environment.ExpandEnvironmentVariables(cmd.Trim());
            if (s.StartsWith("\""))
            {
                int end = s.IndexOf('"', 1);
                if (end > 1)
                {
                    exe = s.Substring(1, end - 1).Trim();
                    args = s.Substring(end + 1).Trim();
                    return;
                }
            }

            if (File.Exists(s))
            {
                exe = s;
                return;
            }

            // 匹配 .exe 位置（处理含空格但未加引号的路径，如 C:\Program Files\App\uninst.exe /S）
            Match m = Regex.Match(s, @"^(.+?\.exe)(?:\s+(.*))?$", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                exe = m.Groups[1].Value.Trim('"');
                args = m.Groups[2].Success ? m.Groups[2].Value.Trim() : "";
                return;
            }

            int sp = s.IndexOf(' ');
            if (sp > 0)
            {
                exe = s.Substring(0, sp);
                args = s.Substring(sp + 1).Trim();
            }
            else
            {
                exe = s;
            }
        }

        private static HashSet<int> SnapshotTempUninstallerPids()
        {
            HashSet<int> set = new HashSet<int>();
            string tempDir = Path.GetTempPath();
            try
            {
                foreach (Process p in Process.GetProcesses())
                {
                    try
                    {
                        string path = NativeMethods.GetProcessPathByPid((uint)p.Id);
                        if (!string.IsNullOrEmpty(path) && path.StartsWith(tempDir, StringComparison.OrdinalIgnoreCase))
                            set.Add(p.Id);
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
            return set;
        }

        private static void WaitForSpawnedTempUninstaller(HashSet<int> beforePids)
        {
            string tempDir = Path.GetTempPath();
            try
            {
                foreach (Process p in Process.GetProcesses())
                {
                    try
                    {
                        if (beforePids.Contains(p.Id)) continue;
                        string path = NativeMethods.GetProcessPathByPid((uint)p.Id);
                        if (string.IsNullOrEmpty(path)) continue;
                        if (path.StartsWith(tempDir, StringComparison.OrdinalIgnoreCase) &&
                            (path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                             path.IndexOf("unins", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             path.IndexOf("Au_", StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            p.WaitForExit();
                        }
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
        }

        private static void TryReadAppxManifestInfo(string packageFullName, string installLoc, ref string friendlyName, ref string pubDisplay, out string logoPath)
        {
            logoPath = string.Empty;
            if (string.IsNullOrWhiteSpace(installLoc)) return;
            string manifest = Path.Combine(installLoc, "AppxManifest.xml");
            if (!File.Exists(manifest)) return;

            try
            {
                string xml = File.ReadAllText(manifest, Encoding.UTF8);
                Match mName = Regex.Match(xml, @"<DisplayName>([^<]+)</DisplayName>", RegexOptions.IgnoreCase);
                if (mName.Success)
                {
                    string v = NativeMethods.ResolveAppxResourceString(packageFullName, mName.Groups[1].Value);
                    if (!string.IsNullOrEmpty(v))
                        friendlyName = v;
                }

                Match mPub = Regex.Match(xml, @"<PublisherDisplayName>([^<]+)</PublisherDisplayName>", RegexOptions.IgnoreCase);
                if (mPub.Success)
                {
                    string pv = NativeMethods.ResolveAppxResourceString(packageFullName, mPub.Groups[1].Value);
                    if (!string.IsNullOrEmpty(pv))
                        pubDisplay = pv;
                }

                string[] logoPatterns = new[]
                {
                    @"Square44x44Logo=""([^""]+)""",
                    @"<Logo>([^<]+)</Logo>"
                };
                foreach (string pat in logoPatterns)
                {
                    Match mLogo = Regex.Match(xml, pat, RegexOptions.IgnoreCase);
                    if (!mLogo.Success) continue;
                    string rel = mLogo.Groups[1].Value.Trim().Replace('/', '\\');
                    string exact = Path.Combine(installLoc, rel);
                    if (File.Exists(exact))
                    {
                        logoPath = exact;
                        break;
                    }
                    else
                    {
                        string dir = Path.GetDirectoryName(exact);
                        string stem = Path.GetFileNameWithoutExtension(exact);
                        string ext = Path.GetExtension(exact);
                        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                        {
                            string[] candidates = Directory.GetFiles(dir, stem + "*" + ext);
                            string candidate = candidates.FirstOrDefault(f =>
                                f.IndexOf("contrast", StringComparison.OrdinalIgnoreCase) < 0 &&
                                (f.IndexOf("scale-100", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 f.IndexOf("targetsize-48", StringComparison.OrdinalIgnoreCase) >= 0))
                                ?? candidates.FirstOrDefault(f => f.IndexOf("contrast", StringComparison.OrdinalIgnoreCase) < 0)
                                ?? candidates.FirstOrDefault();
                            if (!string.IsNullOrEmpty(candidate))
                            {
                                logoPath = candidate;
                                break;
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private static ImageSource LoadAppxLogoOrFallback(string logoPath)
        {
            if (!string.IsNullOrWhiteSpace(logoPath) && File.Exists(logoPath))
            {
                try
                {
                    BitmapImage bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = 36;
                    bmp.UriSource = new Uri(logoPath, UriKind.Absolute);
                    bmp.EndInit();
                    bmp.Freeze();
                    return bmp;
                }
                catch { }
            }
            return IconHelper.GetFallbackAppIcon();
        }

        private static string CleanAppxPublisher(string rawPub)
        {
            if (string.IsNullOrWhiteSpace(rawPub)) return "Microsoft Store";
            Match m = Regex.Match(rawPub, @"CN=([^,]+)", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value.Trim() : rawPub;
        }

        private static Tuple<int, string> RunPowerShellUtf8(string arguments, int timeoutMs)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "powershell.exe";
                psi.Arguments = arguments;
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;
                using (Process p = Process.Start(psi))
                {
                    if (p == null) return Tuple.Create(-1, "无法启动 PowerShell");
                    string stdout = p.StandardOutput.ReadToEnd();
                    string stderr = p.StandardError.ReadToEnd();
                    p.WaitForExit(timeoutMs);
                    return Tuple.Create(p.ExitCode, string.IsNullOrWhiteSpace(stdout) ? stderr.Trim() : stdout.Trim());
                }
            }
            catch (Exception ex)
            {
                return Tuple.Create(-1, ex.Message);
            }
        }

        private static int ConvertToInt(object obj, int fallback)
        {
            if (obj == null) return fallback;
            try { return Convert.ToInt32(obj); }
            catch { return fallback; }
        }

        private static long ConvertToLong(object obj, long fallback)
        {
            if (obj == null) return fallback;
            try { return Convert.ToInt64(obj); }
            catch { return fallback; }
        }
    }
}

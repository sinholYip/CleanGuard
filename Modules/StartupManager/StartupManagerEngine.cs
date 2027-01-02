using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CleanGuard.Core;
using CleanGuard.Services;
using Microsoft.Win32;

namespace CleanGuard.Modules.StartupManager
{
    public class StartupManagerEngine
    {
        private readonly string _historyPath;
        private readonly string _disabledRegStorePath;
        public List<StartupHistoryRecord> History { get; private set; }

        public StartupManagerEngine()
        {
            _historyPath = Path.Combine(AppConfig.DataDir, "startup_history.json");
            _disabledRegStorePath = Path.Combine(AppConfig.DataDir, "disabled_reg_items.json");
            History = AppConfig.LoadJson<List<StartupHistoryRecord>>(_historyPath) ?? new List<StartupHistoryRecord>();
        }

        public List<StartupEntry> LoadAll(bool includeMicrosoftServicesAndTasks)
        {
            List<StartupEntry> items = new List<StartupEntry>();
            HashSet<string> ignored = new HashSet<string>(
                AppConfig.Current.StartupIgnoredKeys ?? new List<string>(),
                StringComparer.OrdinalIgnoreCase);

            // 1. 注册表启动项 (HKCU / HKLM / WOW6432Node)
            LoadRegistryRunKey(items, false, false,
                @"Software\Microsoft\Windows\CurrentVersion\Run",
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run",
                "注册表 (当前用户)");

            LoadRegistryRunKey(items, true, false,
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run",
                "注册表 (系统全局)");

            LoadRegistryRunKey(items, true, true,
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32",
                "注册表 (32位全局)");

            // 同时加载由本工具回退备份禁用的注册表项（当无权限写 HKLM StartupApproved 时的本地备份）
            LoadFallbackDisabledRegItems(items);

            // 2. 启动文件夹
            LoadStartupFolder(items,
                Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                false,
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder",
                "启动文件夹 (当前用户)");

            LoadStartupFolder(items,
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
                true,
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder",
                "启动文件夹 (公共)");

            // 2.5 UWP / 商店应用自启 (AppModel StartupTask)
            LoadUwpStartupTasks(items);

            // 3. Windows 服务项
            LoadServices(items, includeMicrosoftServicesAndTasks);

            // 4. 计划任务
            LoadScheduledTasks(items, includeMicrosoftServicesAndTasks);

            // 一次性采集当前活跃进程内存占用，直观展示启动项此刻是否在后台驻留吃内存
            Dictionary<string, long> runningProcMem = CaptureRunningProcessMemoryMap();

            foreach (StartupEntry entry in items)
            {
                entry.IsIgnored = ignored.Contains(entry.UniqueKey);
                EvaluateRecommendation(entry);
                if (!string.IsNullOrWhiteSpace(entry.ExecutablePath))
                {
                    string procStem = Path.GetFileNameWithoutExtension(entry.ExecutablePath);
                    long memBytes;
                    if (!string.IsNullOrEmpty(procStem) && runningProcMem.TryGetValue(procStem, out memBytes) && memBytes > 0)
                    {
                        entry.RuntimeStatusText = string.Format("后台运行中 · {0}", AppConfig.FormatSize(memBytes));
                    }
                }
            }

            return items
                .OrderByDescending(x => x.IsEnabled)
                .ThenBy(x => x.Recommendation == StartupRecommendation.Keep ? 1 : 0)
                .ThenBy(x => x.Name)
                .ToList();
        }

        public bool SetEntryEnabled(StartupEntry entry, bool enable, bool recordHistory, out string message)
        {
            message = string.Empty;
            if (entry.RequiresAdmin && !PrivilegeHelper.IsAdministrator())
            {
                message = "修改系统全局启动项/服务/计划任务需要管理员权限，请以管理员身份运行程序后再试。";
                return false;
            }

            bool prev = entry.IsEnabled;
            bool ok = false;

            try
            {
                switch (entry.SourceKind)
                {
                    case StartupSourceKind.RegistryRun:
                        ok = SetRegistryStartupApproved(entry, enable, out message);
                        break;

                    case StartupSourceKind.StartupFolder:
                        ok = SetStartupFolderApproved(entry, enable, out message);
                        break;

                    case StartupSourceKind.WindowsService:
                        ok = SetWindowsServiceEnabled(entry, enable, out message);
                        break;

                    case StartupSourceKind.ScheduledTask:
                        ok = SetScheduledTaskEnabled(entry, enable, out message);
                        break;

                    case StartupSourceKind.UwpStartupTask:
                        ok = SetUwpStartupTaskEnabled(entry, enable, out message);
                        break;
                }
            }
            catch (Exception ex)
            {
                message = ex.Message;
                ok = false;
            }

            if (ok)
            {
                entry.IsEnabled = enable;
                EvaluateRecommendation(entry);

                // P2 自启防回弹守护同步：禁用注册表自启项时加入守护名单，用户手动重新允许时移出守护名单
                if (entry.SourceKind == StartupSourceKind.RegistryRun)
                {
                    SyncGuardedStartupKey(entry, !enable);
                }
                if (recordHistory && prev != enable)
                {
                    History.Insert(0, new StartupHistoryRecord
                    {
                        UniqueKey = entry.UniqueKey,
                        Name = entry.Name,
                        CategoryText = entry.CategoryText,
                        ActionSummary = enable ? "允许开机启动" : "禁止开机启动",
                        PreviousEnabledState = prev,
                        TimeText = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                    });
                    if (History.Count > 200) History.RemoveRange(200, History.Count - 200);
                    AppConfig.SaveJson(_historyPath, History);
                }
            }

            return ok;
        }

        public bool DeleteEntry(StartupEntry entry, out string message)
        {
            message = string.Empty;
            if (entry.RequiresAdmin && !PrivilegeHelper.IsAdministrator())
            {
                message = "删除该项需要管理员权限，请以管理员身份运行程序后再试。";
                return false;
            }

            try
            {
                if (entry.SourceKind == StartupSourceKind.RegistryRun)
                {
                    RegistryKey hive = entry.IsLocalMachineHive ? Registry.LocalMachine : Registry.CurrentUser;
                    using (RegistryKey key = hive.OpenSubKey(entry.RegSubKeyPath, true))
                    {
                        if (key != null) key.DeleteValue(entry.EntryInternalName, false);
                    }
                    using (RegistryKey appKey = hive.OpenSubKey(entry.RegApprovedSubKeyPath, true))
                    {
                        if (appKey != null) appKey.DeleteValue(entry.EntryInternalName, false);
                    }
                    RemoveFallbackDisabledItem(entry.UniqueKey);
                    SyncGuardedStartupKey(entry, false);
                    message = "已删除启动项：" + entry.Name;
                    return true;
                }
                else if (entry.SourceKind == StartupSourceKind.StartupFolder)
                {
                    if (File.Exists(entry.RawCommand))
                        File.Delete(entry.RawCommand);
                    message = "已删除启动快捷方式：" + entry.Name;
                    return true;
                }
                else if (entry.SourceKind == StartupSourceKind.WindowsService)
                {
                    Tuple<int, string> res = PrivilegeHelper.RunHiddenCommand(
                        "sc.exe", string.Format("delete \"{0}\"", entry.EntryInternalName), 6000);
                    if (res.Item1 == 0)
                    {
                        message = "已删除服务项：" + entry.Name;
                        return true;
                    }
                    message = "删除服务失败：" + res.Item2;
                    return false;
                }
                else if (entry.SourceKind == StartupSourceKind.ScheduledTask)
                {
                    Tuple<int, string> res = PrivilegeHelper.RunHiddenCommand(
                        "schtasks.exe", string.Format("/Delete /F /TN \"{0}\"", entry.EntryInternalName), 6000);
                    if (res.Item1 == 0)
                    {
                        message = "已删除计划任务：" + entry.Name;
                        return true;
                    }
                    message = "删除计划任务失败：" + res.Item2;
                    return false;
                }
            }
            catch (Exception ex)
            {
                message = "删除失败：" + ex.Message;
            }
            return false;
        }

        private void LoadRegistryRunKey(
            List<StartupEntry> list, bool isLocalMachine, bool isWow64,
            string runPath, string approvedPath, string locationLabel)
        {
            RegistryKey hive = isLocalMachine ? Registry.LocalMachine : Registry.CurrentUser;
            Dictionary<string, bool> approvedMap = ReadStartupApprovedMap(hive, approvedPath);

            try
            {
                using (RegistryKey key = hive.OpenSubKey(runPath, false))
                {
                    if (key == null) return;
                    foreach (string valName in key.GetValueNames())
                    {
                        if (string.IsNullOrWhiteSpace(valName)) continue;
                        string rawCmd = Convert.ToString(key.GetValue(valName) ?? "");
                        if (string.IsNullOrWhiteSpace(rawCmd)) continue;

                        string exePath = PrivilegeHelper.ExtractExecutableFromCommand(rawCmd);
                        bool enabled = true;
                        if (approvedMap.ContainsKey(valName))
                            enabled = approvedMap[valName];

                        StartupEntry entry = BuildEntryMetadata(
                            (isLocalMachine ? "HKLM\\" : "HKCU\\") + runPath + "\\" + valName,
                            valName,
                            rawCmd,
                            exePath,
                            locationLabel,
                            StartupTabCategory.Startup,
                            StartupSourceKind.RegistryRun,
                            enabled,
                            isLocalMachine);

                        entry.IsLocalMachineHive = isLocalMachine;
                        entry.IsWow6432 = isWow64;
                        entry.RegSubKeyPath = runPath;
                        entry.RegApprovedSubKeyPath = approvedPath;
                        entry.EntryInternalName = valName;

                        list.Add(entry);
                    }
                }
            }
            catch { }
        }

        private void LoadStartupFolder(
            List<StartupEntry> list, string folderPath, bool isCommon,
            string approvedPath, string locationLabel)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
            RegistryKey hive = isCommon ? Registry.LocalMachine : Registry.CurrentUser;
            Dictionary<string, bool> approvedMap = ReadStartupApprovedMap(hive, approvedPath);

            try
            {
                foreach (string file in Directory.GetFiles(folderPath))
                {
                    string fileName = Path.GetFileName(file);
                    if (string.IsNullOrEmpty(fileName) || fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string target = file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                        ? ShortcutHelper.ResolveShortcutTarget(file)
                        : file;
                    if (string.IsNullOrWhiteSpace(target)) target = file;

                    bool enabled = true;
                    if (approvedMap.ContainsKey(fileName))
                        enabled = approvedMap[fileName];

                    StartupEntry entry = BuildEntryMetadata(
                        "FOLDER\\" + file,
                        Path.GetFileNameWithoutExtension(fileName),
                        file,
                        target,
                        locationLabel,
                        StartupTabCategory.Startup,
                        StartupSourceKind.StartupFolder,
                        enabled,
                        isCommon);

                    entry.IsLocalMachineHive = isCommon;
                    entry.RegApprovedSubKeyPath = approvedPath;
                    entry.EntryInternalName = fileName;
                    list.Add(entry);
                }
            }
            catch { }
        }

        private void LoadServices(List<StartupEntry> list, bool includeMicrosoft)
        {
            string servicesSub = @"SYSTEM\CurrentControlSet\Services";
            try
            {
                using (RegistryKey root = Registry.LocalMachine.OpenSubKey(servicesSub, false))
                {
                    if (root == null) return;
                    foreach (string svcName in root.GetSubKeyNames())
                    {
                        try
                        {
                            using (RegistryKey sk = root.OpenSubKey(svcName, false))
                            {
                                if (sk == null) continue;
                                int type = Convert.ToInt32(sk.GetValue("Type") ?? 0);
                                // 仅枚举 Win32 用户态服务 (0x10 独立进程, 0x20 共享进程, 含交互标志)
                                if ((type & 0x10) == 0 && (type & 0x20) == 0) continue;

                                int start = Convert.ToInt32(sk.GetValue("Start") ?? 3);
                                // 仅展示自动启动 (2) 与已禁用 (4) 的服务项（与火绒服务启动项逻辑一致）
                                if (start != 2 && start != 4) continue;

                                string rawImg = Convert.ToString(sk.GetValue("ImagePath") ?? "");
                                if (string.IsNullOrWhiteSpace(rawImg)) continue;

                                string exePath = NormalizeServiceImagePath(rawImg);
                                if (exePath.IndexOf(@"\Windows\System32\svchost.exe", StringComparison.OrdinalIgnoreCase) >= 0 && !includeMicrosoft)
                                    continue;

                                string dispName = Convert.ToString(sk.GetValue("DisplayName") ?? svcName);
                                if (dispName.StartsWith("@"))
                                {
                                    string resolvedSvc = NativeMethods.ResolveIndirectString(dispName);
                                    dispName = !string.IsNullOrWhiteSpace(resolvedSvc) ? resolvedSvc : svcName;
                                }

                                StartupEntry entry = BuildEntryMetadata(
                                    "SVC\\" + svcName,
                                    dispName,
                                    rawImg,
                                    exePath,
                                    "系统服务 (" + svcName + ")",
                                    StartupTabCategory.Service,
                                    StartupSourceKind.WindowsService,
                                    start == 2,
                                    true);

                                entry.EntryInternalName = svcName;
                                if (entry.IsMicrosoft && !includeMicrosoft)
                                    continue;

                                list.Add(entry);
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        private void LoadScheduledTasks(List<StartupEntry> list, bool includeMicrosoft)
        {
            try
            {
                Type serviceType = Type.GetTypeFromProgID("Schedule.Service");
                if (serviceType == null) return;
                dynamic service = Activator.CreateInstance(serviceType);
                service.Connect();
                dynamic rootFolder = service.GetFolder("\\");
                EnumerateTaskFolder(rootFolder, list, includeMicrosoft);
            }
            catch { }
        }

        private void EnumerateTaskFolder(dynamic folder, List<StartupEntry> list, bool includeMicrosoft)
        {
            try
            {
                string folderPath = Convert.ToString(folder.Path ?? "\\");
                if (!includeMicrosoft && folderPath.StartsWith(@"\Microsoft\Windows", StringComparison.OrdinalIgnoreCase))
                {
                    // 仅保留用户体验改进计划等常见可优化项，跳过系统底层维护任务防误关
                    if (folderPath.IndexOf("Customer Experience", StringComparison.OrdinalIgnoreCase) < 0 &&
                        folderPath.IndexOf("Application Experience", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        return;
                    }
                }
                if (!includeMicrosoft && folderPath.StartsWith(@"\SoftLanding", StringComparison.OrdinalIgnoreCase))
                {
                    // Windows 系统内容推送/推荐通知内部任务
                    return;
                }

                dynamic tasks = folder.GetTasks(1);
                foreach (dynamic task in tasks)
                {
                    try
                    {
                        string taskPath = Convert.ToString(task.Path);
                        string taskName = Convert.ToString(task.Name);
                        if (string.Equals(taskName, AutoStartSelfManager.TaskName, StringComparison.OrdinalIgnoreCase))
                            continue; // 本工具自身的免UAC自启任务单独由顶部开关管理

                        bool enabled = Convert.ToBoolean(task.Enabled);
                        string rawExec = string.Empty;
                        string comClassId = string.Empty;
                        string author = string.Empty;
                        string regDesc = string.Empty;

                        try
                        {
                            dynamic def = task.Definition;
                            try { author = Convert.ToString(def.RegistrationInfo.Author ?? ""); } catch { }
                            try { regDesc = Convert.ToString(def.RegistrationInfo.Description ?? ""); } catch { }
                            if (!string.IsNullOrWhiteSpace(regDesc))
                            {
                                string resolvedDesc = NativeMethods.ResolveIndirectString(regDesc);
                                if (!string.IsNullOrWhiteSpace(resolvedDesc)) regDesc = resolvedDesc;
                            }
                            if (!string.IsNullOrWhiteSpace(author))
                            {
                                string resolvedAuthor = NativeMethods.ResolveIndirectString(author);
                                if (!string.IsNullOrWhiteSpace(resolvedAuthor)) author = resolvedAuthor;
                            }

                            foreach (dynamic act in def.Actions)
                            {
                                try
                                {
                                    int actType = 0;
                                    try { actType = Convert.ToInt32(act.Type); } catch { }
                                    if (actType == 5) // TASK_ACTION_COM_HANDLER
                                    {
                                        string cid = Convert.ToString(act.ClassId ?? "");
                                        if (!string.IsNullOrWhiteSpace(cid) && string.IsNullOrWhiteSpace(comClassId))
                                            comClassId = cid;
                                    }
                                    else
                                    {
                                        string p = Convert.ToString(act.Path ?? "");
                                        string a = Convert.ToString(act.Arguments ?? "");
                                        if (!string.IsNullOrWhiteSpace(p))
                                        {
                                            rawExec = (p + " " + a).Trim();
                                            break;
                                        }
                                    }
                                }
                                catch { }
                            }
                        }
                        catch { }

                        string comPkgDisplayName = string.Empty;
                        string comPkgPublisher = string.Empty;
                        ImageSource comPkgIcon = null;
                        bool comIsMicrosoft = false;

                        if (string.IsNullOrWhiteSpace(rawExec) && !string.IsNullOrWhiteSpace(comClassId))
                        {
                            string comDll = ResolveComServerPath(comClassId);
                            if (!string.IsNullOrWhiteSpace(comDll))
                            {
                                rawExec = comDll;
                            }
                            else
                            {
                                string pkgFull = ResolvePackagedComPackage(comClassId);
                                if (!string.IsNullOrWhiteSpace(pkgFull))
                                {
                                    comIsMicrosoft = pkgFull.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
                                                     pkgFull.StartsWith("MicrosoftWindows.", StringComparison.OrdinalIgnoreCase);
                                    UwpPackageInfo pkgInfo = TryGetUwpPackageInfoByFullName(pkgFull);
                                    if (pkgInfo != null)
                                    {
                                        comPkgDisplayName = pkgInfo.DisplayName;
                                        comPkgPublisher = pkgInfo.Publisher;
                                        comPkgIcon = pkgInfo.Icon;
                                    }
                                    if (string.IsNullOrWhiteSpace(comPkgPublisher) && comIsMicrosoft)
                                        comPkgPublisher = "Microsoft Corporation";
                                }
                            }
                        }

                        if (string.IsNullOrWhiteSpace(rawExec)) rawExec = taskPath;
                        string exePath = PrivilegeHelper.ExtractExecutableFromCommand(rawExec);

                        string cleanTaskName = CleanScheduledTaskDisplayName(taskName);
                        bool isSoftLanding = taskPath.StartsWith(@"\SoftLanding", StringComparison.OrdinalIgnoreCase);

                        StartupEntry entry = BuildEntryMetadata(
                            "TASK\\" + taskPath,
                            cleanTaskName,
                            rawExec,
                            exePath,
                            "计划任务 (" + taskPath + ")",
                            StartupTabCategory.ScheduledTask,
                            StartupSourceKind.ScheduledTask,
                            enabled,
                            true);

                        entry.EntryInternalName = taskPath;

                        if (isSoftLanding)
                        {
                            entry.IsMicrosoft = true;
                            entry.Name = "Windows 系统提示与推荐 (" + cleanTaskName + ")";
                            if (string.IsNullOrWhiteSpace(entry.Publisher)) entry.Publisher = "Microsoft Corporation";
                            if (string.IsNullOrWhiteSpace(entry.Description) || entry.Description == rawExec)
                                entry.Description = "Windows 内容推送与通知刷新任务 (" + taskPath + ")";
                        }
                        else if (!string.IsNullOrWhiteSpace(comPkgDisplayName))
                        {
                            entry.Name = string.Format("{0} ({1})", comPkgDisplayName, cleanTaskName);
                            if (comPkgIcon != null) entry.AppIcon = comPkgIcon;
                        }
                        else if (!string.IsNullOrWhiteSpace(entry.Description) &&
                                 !string.Equals(entry.Description, rawExec, StringComparison.OrdinalIgnoreCase) &&
                                 !string.Equals(entry.Description, cleanTaskName, StringComparison.OrdinalIgnoreCase) &&
                                 cleanTaskName.IndexOf(entry.Description, StringComparison.OrdinalIgnoreCase) < 0 &&
                                 entry.Description.Length <= 42)
                        {
                            // 若任务名本身较晦涩（如 Autorun for xxx / StartCN），补全程序真实名称
                            entry.Name = string.Format("{0} ({1})", entry.Description, cleanTaskName);
                        }

                        if (!string.IsNullOrWhiteSpace(regDesc) &&
                            (string.IsNullOrWhiteSpace(entry.Description) || entry.Description == rawExec))
                        {
                            entry.Description = regDesc;
                        }

                        if (comIsMicrosoft) entry.IsMicrosoft = true;
                        if (!string.IsNullOrWhiteSpace(comPkgPublisher) && string.IsNullOrWhiteSpace(entry.Publisher))
                            entry.Publisher = comPkgPublisher;
                        if (!string.IsNullOrWhiteSpace(author) && string.IsNullOrWhiteSpace(entry.Publisher))
                            entry.Publisher = author;

                        if (entry.IsMicrosoft && !includeMicrosoft &&
                            (taskPath.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase) || isSoftLanding || comIsMicrosoft))
                            continue;

                        list.Add(entry);
                    }
                    catch { }
                }

                dynamic subFolders = folder.GetFolders(0);
                foreach (dynamic sub in subFolders)
                {
                    string subPath = Convert.ToString(sub.Path ?? "");
                    if (!includeMicrosoft &&
                        subPath.StartsWith(@"\Microsoft\Windows", StringComparison.OrdinalIgnoreCase))
                    {
                        // 仅深入常见遥测目录
                        if (subPath.Equals(@"\Microsoft\Windows", StringComparison.OrdinalIgnoreCase) ||
                            subPath.IndexOf("Experience", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            EnumerateTaskFolder(sub, list, includeMicrosoft);
                        }
                        continue;
                    }
                    if (!includeMicrosoft && subPath.StartsWith(@"\SoftLanding", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    EnumerateTaskFolder(sub, list, includeMicrosoft);
                }
            }
            catch { }
        }

        private StartupEntry BuildEntryMetadata(
            string uniqueKey, string name, string rawCmd, string exePath,
            string locationLabel, StartupTabCategory category, StartupSourceKind kind,
            bool isEnabled, bool requiresAdmin)
        {
            string expandedExe = Environment.ExpandEnvironmentVariables(exePath ?? "");
            bool exists = File.Exists(expandedExe);
            if (!exists && !string.IsNullOrWhiteSpace(expandedExe) && !expandedExe.Contains("\\"))
            {
                // 系统 PATH 中的命令（如 cmd.exe / rundll32.exe）
                string sysCandidate = Path.Combine(Environment.SystemDirectory, expandedExe);
                if (File.Exists(sysCandidate))
                {
                    expandedExe = sysCandidate;
                    exists = true;
                }
            }

            string desc = string.Empty;
            string company = string.Empty;
            if (exists)
            {
                try
                {
                    FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(expandedExe);
                    desc = fvi.FileDescription ?? "";
                    company = fvi.CompanyName ?? "";
                }
                catch { }
            }

            bool isMs = (company.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0) ||
                        expandedExe.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase);

            return new StartupEntry
            {
                UniqueKey = uniqueKey,
                Name = !string.IsNullOrWhiteSpace(desc) && category == StartupTabCategory.Startup ? string.Format("{0} ({1})", desc, name) : name,
                Description = !string.IsNullOrWhiteSpace(desc) ? desc : rawCmd,
                Publisher = company,
                RawCommand = rawCmd,
                ExecutablePath = expandedExe,
                LocationLabel = locationLabel,
                Category = category,
                SourceKind = kind,
                IsEnabled = isEnabled,
                IsTargetValid = exists || rawCmd.StartsWith("TASK\\"),
                IsMicrosoft = isMs,
                RequiresAdmin = requiresAdmin,
                AppIcon = IconHelper.GetFileIcon(expandedExe)
            };
        }

        private void EvaluateRecommendation(StartupEntry entry)
        {
            string selfExe = PrivilegeHelper.GetExecutablePath();
            if (!string.IsNullOrEmpty(entry.ExecutablePath) &&
                entry.ExecutablePath.Equals(selfExe, StringComparison.OrdinalIgnoreCase))
            {
                entry.Recommendation = StartupRecommendation.Keep;
                return;
            }

            if (!entry.IsTargetValid && !string.IsNullOrWhiteSpace(entry.ExecutablePath) &&
                entry.ExecutablePath.Length > 3 && entry.ExecutablePath[1] == ':')
            {
                entry.Recommendation = StartupRecommendation.RecommendDelete;
                return;
            }

            string lower = (entry.Name + " " + entry.ExecutablePath + " " + entry.Publisher).ToLowerInvariant();

            // 系统核心输入法、显卡声卡驱动、安全防护建议保持现状
            string[] keepKeywords = new string[]
            {
                "ctfmon", "windows defender", "securityhealth", "realtek", "nvidia",
                "amd ", "radeon", "intel(r)", "synaptics", "hid", "logitech", "lghub",
                "huorong", "hips", "cleanguard", "daft clean"
            };
            foreach (string kw in keepKeywords)
            {
                if (lower.Contains(kw))
                {
                    entry.Recommendation = StartupRecommendation.Keep;
                    return;
                }
            }

            // 常见云盘、影音、游戏平台、更新助手、聊天软件自启建议可禁止以提速开机
            string[] optimizeKeywords = new string[]
            {
                "update", "steam", "wegame", "epicgames", "baiduyun", "baidunetdisk",
                "qqmusic", "cloudmusic", "kugou", "kuwo", "thunder", "xunlei", "xlsp",
                "iqiyi", "youku", "qqlive", "douyin", "weixin", "wechat", "feishu",
                "dingtalk", "wps", "adobe", "onedrive", "figma", "ceip", "consolidator"
            };
            foreach (string kw in optimizeKeywords)
            {
                if (lower.Contains(kw))
                {
                    entry.Recommendation = StartupRecommendation.RecommendDisable;
                    return;
                }
            }

            entry.Recommendation = entry.IsMicrosoft ? StartupRecommendation.Keep : StartupRecommendation.RecommendDisable;
        }

        private static Dictionary<string, bool> ReadStartupApprovedMap(RegistryKey hive, string subPath)
        {
            Dictionary<string, bool> map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (RegistryKey key = hive.OpenSubKey(subPath, false))
                {
                    if (key == null) return map;
                    foreach (string name in key.GetValueNames())
                    {
                        byte[] data = key.GetValue(name) as byte[];
                        if (data != null && data.Length >= 4)
                        {
                            // Windows 标准：首字节偶数(0x02/0x06)代表启用，奇数(0x03/0x01)代表禁用
                            bool enabled = (data[0] % 2 == 0);
                            map[name] = enabled;
                        }
                    }
                }
            }
            catch { }
            return map;
        }

        private bool SetRegistryStartupApproved(StartupEntry entry, bool enable, out string message)
        {
            RegistryKey hive = entry.IsLocalMachineHive ? Registry.LocalMachine : Registry.CurrentUser;

            // 如果是之前回退存储禁用的条目，恢复时写回原 Run 键
            if (enable && RestoreFromFallbackDisabledStore(entry))
            {
                message = "已恢复启动项：" + entry.Name;
                return true;
            }

            try
            {
                using (RegistryKey appKey = hive.CreateSubKey(entry.RegApprovedSubKeyPath))
                {
                    if (appKey != null)
                    {
                        byte[] payload = BuildStartupApprovedBytes(enable);
                        appKey.SetValue(entry.EntryInternalName, payload, RegistryValueKind.Binary);
                        message = (enable ? "已允许开机启动：" : "已禁止开机启动：") + entry.Name;
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                message = "操作注册表启动状态失败：" + ex.Message;
                return false;
            }

            message = "无法打开 StartupApproved 注册表键";
            return false;
        }

        private bool SetStartupFolderApproved(StartupEntry entry, bool enable, out string message)
        {
            RegistryKey hive = entry.IsLocalMachineHive ? Registry.LocalMachine : Registry.CurrentUser;
            using (RegistryKey appKey = hive.CreateSubKey(entry.RegApprovedSubKeyPath))
            {
                if (appKey != null)
                {
                    appKey.SetValue(entry.EntryInternalName, BuildStartupApprovedBytes(enable), RegistryValueKind.Binary);
                    message = (enable ? "已允许启动：" : "已禁止启动：") + entry.Name;
                    return true;
                }
            }
            message = "无法修改启动文件夹状态";
            return false;
        }

        public static byte[] BuildStartupApprovedBytesPublic(bool enable)
        {
            return BuildStartupApprovedBytes(enable);
        }

        private static byte[] BuildStartupApprovedBytes(bool enable)
        {
            byte[] bytes = new byte[12];
            if (enable)
            {
                bytes[0] = 0x02;
            }
            else
            {
                bytes[0] = 0x03;
                byte[] ft = BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc());
                Array.Copy(ft, 0, bytes, 4, 8);
            }
            return bytes;
        }

        private static bool SetWindowsServiceEnabled(StartupEntry entry, bool enable, out string message)
        {
            string startMode = enable ? "auto" : "disabled";
            Tuple<int, string> res = PrivilegeHelper.RunHiddenCommand(
                "sc.exe",
                string.Format("config \"{0}\" start= {1}", entry.EntryInternalName, startMode),
                6000);
            if (res.Item1 == 0)
            {
                message = (enable ? "已设为自动启动服务：" : "已禁用服务自启：") + entry.Name;
                return true;
            }
            message = "修改服务失败：" + res.Item2;
            return false;
        }

        private static bool SetScheduledTaskEnabled(StartupEntry entry, bool enable, out string message)
        {
            try
            {
                Type serviceType = Type.GetTypeFromProgID("Schedule.Service");
                if (serviceType != null)
                {
                    dynamic service = Activator.CreateInstance(serviceType);
                    service.Connect();
                    string fullPath = entry.EntryInternalName;
                    int lastSlash = fullPath.LastIndexOf('\\');
                    string folderPath = lastSlash <= 0 ? "\\" : fullPath.Substring(0, lastSlash);
                    string taskName = fullPath.Substring(lastSlash + 1);
                    dynamic folder = service.GetFolder(folderPath);
                    dynamic task = folder.GetTask(taskName);
                    task.Enabled = enable;
                    message = (enable ? "已启用计划任务：" : "已禁用计划任务：") + entry.Name;
                    return true;
                }
            }
            catch { }

            string flag = enable ? "/ENABLE" : "/DISABLE";
            Tuple<int, string> res = PrivilegeHelper.RunHiddenCommand(
                "schtasks.exe",
                string.Format("/Change /TN \"{0}\" {1}", entry.EntryInternalName, flag),
                6000);
            if (res.Item1 == 0)
            {
                message = (enable ? "已启用计划任务：" : "已禁用计划任务：") + entry.Name;
                return true;
            }
            message = "修改计划任务失败：" + res.Item2;
            return false;
        }

        private static string NormalizeServiceImagePath(string raw)
        {
            string s = Environment.ExpandEnvironmentVariables(raw.Trim());
            if (s.StartsWith(@"\??\", StringComparison.Ordinal))
                s = s.Substring(4);
            if (s.StartsWith(@"SystemRoot\", StringComparison.OrdinalIgnoreCase))
                s = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), s.Substring(11));
            return PrivilegeHelper.ExtractExecutableFromCommand(s);
        }

        private class FallbackDisabledRegRecord
        {
            public string UniqueKey { get; set; }
            public bool IsLocalMachine { get; set; }
            public string RegSubKeyPath { get; set; }
            public string RegApprovedSubKeyPath { get; set; }
            public string ValueName { get; set; }
            public string RawCommand { get; set; }
            public string LocationLabel { get; set; }
        }

        private void LoadFallbackDisabledRegItems(List<StartupEntry> items)
        {
            List<FallbackDisabledRegRecord> saved = AppConfig.LoadJson<List<FallbackDisabledRegRecord>>(_disabledRegStorePath);
            if (saved == null) return;
            HashSet<string> existing = new HashSet<string>(items.Select(x => x.UniqueKey), StringComparer.OrdinalIgnoreCase);

            foreach (FallbackDisabledRegRecord r in saved)
            {
                if (existing.Contains(r.UniqueKey)) continue;
                string exe = PrivilegeHelper.ExtractExecutableFromCommand(r.RawCommand);
                StartupEntry entry = BuildEntryMetadata(
                    r.UniqueKey, r.ValueName, r.RawCommand, exe, r.LocationLabel,
                    StartupTabCategory.Startup, StartupSourceKind.RegistryRun, false, r.IsLocalMachine);
                entry.IsLocalMachineHive = r.IsLocalMachine;
                entry.RegSubKeyPath = r.RegSubKeyPath;
                entry.RegApprovedSubKeyPath = r.RegApprovedSubKeyPath;
                entry.EntryInternalName = r.ValueName;
                items.Add(entry);
            }
        }

        private bool RestoreFromFallbackDisabledStore(StartupEntry entry)
        {
            List<FallbackDisabledRegRecord> saved = AppConfig.LoadJson<List<FallbackDisabledRegRecord>>(_disabledRegStorePath);
            if (saved == null) return false;
            FallbackDisabledRegRecord found = saved.FirstOrDefault(x => string.Equals(x.UniqueKey, entry.UniqueKey, StringComparison.OrdinalIgnoreCase));
            if (found == null) return false;

            RegistryKey hive = found.IsLocalMachine ? Registry.LocalMachine : Registry.CurrentUser;
            using (RegistryKey key = hive.OpenSubKey(found.RegSubKeyPath, true))
            {
                if (key == null) return false;
                key.SetValue(found.ValueName, found.RawCommand, RegistryValueKind.String);
            }
            saved.Remove(found);
            AppConfig.SaveJson(_disabledRegStorePath, saved);
            return true;
        }

        private sealed class UwpPackageInfo
        {
            public string PackageFullName;
            public string DisplayName;
            public string Publisher;
            public string InstallLocation;
            public ImageSource Icon;
            public bool IsMainPackage;
            public Version ParsedVersion;
        }

        private static Version ParsePackageVersion(string pkgFull)
        {
            if (string.IsNullOrWhiteSpace(pkgFull)) return new Version(0, 0, 0, 0);
            string[] parts = pkgFull.Split('_');
            Version v;
            if (parts.Length >= 2 && Version.TryParse(parts[1], out v)) return v;
            return new Version(0, 0, 0, 0);
        }

        private static bool IsBetterUwpCandidate(UwpPackageInfo candidate, UwpPackageInfo existing)
        {
            if (existing == null) return true;
            if (candidate.IsMainPackage != existing.IsMainPackage) return candidate.IsMainPackage;
            bool candHasName = !string.IsNullOrWhiteSpace(candidate.DisplayName);
            bool exHasName = !string.IsNullOrWhiteSpace(existing.DisplayName);
            if (candHasName != exHasName) return candHasName;
            bool candHasIcon = candidate.Icon != null;
            bool exHasIcon = existing.Icon != null;
            if (candHasIcon != exHasIcon) return candHasIcon;
            return candidate.ParsedVersion > existing.ParsedVersion;
        }

        private static Dictionary<string, UwpPackageInfo> BuildUwpPackageFamilyMap()
        {
            Dictionary<string, UwpPackageInfo> map = new Dictionary<string, UwpPackageInfo>(StringComparer.OrdinalIgnoreCase);
            const string repoPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
            try
            {
                using (RegistryKey root = Registry.CurrentUser.OpenSubKey(repoPath, false))
                {
                    if (root == null) return map;
                    string[] allNames = root.GetSubKeyNames();
                    // 第一轮优先处理主包（含 "__" 表示 ResourceId 为空），避免 split 资源包抢占同名 Family
                    Array.Sort(allNames, delegate(string a, string b)
                    {
                        bool aMain = a.IndexOf("__", StringComparison.Ordinal) >= 0;
                        bool bMain = b.IndexOf("__", StringComparison.Ordinal) >= 0;
                        if (aMain != bMain) return aMain ? -1 : 1;
                        return ParsePackageVersion(b).CompareTo(ParsePackageVersion(a));
                    });

                    foreach (string pkgFull in allNames)
                    {
                        int firstUs = pkgFull.IndexOf('_');
                        int lastUs = pkgFull.LastIndexOf('_');
                        if (firstUs <= 0 || lastUs <= firstUs) continue;
                        string family = pkgFull.Substring(0, firstUs) + "_" + pkgFull.Substring(lastUs + 1);

                        bool isMain = pkgFull.IndexOf("__", StringComparison.Ordinal) >= 0;
                        UwpPackageInfo existing;
                        if (map.TryGetValue(family, out existing) && existing.IsMainPackage && !isMain)
                            continue;

                        UwpPackageInfo info = ReadUwpPackageInfoFromKey(root, pkgFull);
                        if (info != null && IsBetterUwpCandidate(info, existing))
                            map[family] = info;
                    }
                }
            }
            catch { }
            return map;
        }

        private static UwpPackageInfo TryGetUwpPackageInfoByFullName(string pkgFull)
        {
            if (string.IsNullOrWhiteSpace(pkgFull)) return null;
            const string repoPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
            try
            {
                using (RegistryKey root = Registry.CurrentUser.OpenSubKey(repoPath, false))
                {
                    if (root == null) return null;
                    return ReadUwpPackageInfoFromKey(root, pkgFull);
                }
            }
            catch { return null; }
        }

        private static UwpPackageInfo ReadUwpPackageInfoFromKey(RegistryKey repoRoot, string pkgFull)
        {
            try
            {
                using (RegistryKey pk = repoRoot.OpenSubKey(pkgFull, false))
                {
                    if (pk == null) return null;
                    string rawDisplay = Convert.ToString(pk.GetValue("DisplayName") ?? "");
                    string rootFolder = Convert.ToString(pk.GetValue("PackageRootFolder") ?? "");
                    string displayName = NativeMethods.ResolveAppxResourceString(pkgFull, rawDisplay);
                    string publisher = string.Empty;
                    string logoPath = string.Empty;

                    if (!string.IsNullOrWhiteSpace(rootFolder))
                    {
                        string manifest = Path.Combine(rootFolder, "AppxManifest.xml");
                        if (File.Exists(manifest))
                        {
                            try
                            {
                                string xml = File.ReadAllText(manifest, Encoding.UTF8);
                                if (string.IsNullOrWhiteSpace(displayName))
                                {
                                    Match mName = Regex.Match(xml, @"<DisplayName>([^<]+)</DisplayName>", RegexOptions.IgnoreCase);
                                    if (mName.Success)
                                    {
                                        displayName = NativeMethods.ResolveAppxResourceString(pkgFull, mName.Groups[1].Value);
                                    }
                                }
                                Match mPub = Regex.Match(xml, @"<PublisherDisplayName>([^<]+)</PublisherDisplayName>", RegexOptions.IgnoreCase);
                                if (mPub.Success)
                                {
                                    publisher = NativeMethods.ResolveAppxResourceString(pkgFull, mPub.Groups[1].Value);
                                }
                                logoPath = ResolveAppxLogoPath(rootFolder, xml);
                            }
                            catch { }
                        }
                    }

                    return new UwpPackageInfo
                    {
                        PackageFullName = pkgFull,
                        DisplayName = displayName,
                        Publisher = publisher,
                        InstallLocation = rootFolder,
                        Icon = LoadBitmapIconOrNull(logoPath),
                        IsMainPackage = pkgFull.IndexOf("__", StringComparison.Ordinal) >= 0,
                        ParsedVersion = ParsePackageVersion(pkgFull)
                    };
                }
            }
            catch { return null; }
        }

        private static string ResolveAppxLogoPath(string rootFolder, string manifestXml)
        {
            string[] patterns = new[]
            {
                @"Square44x44Logo=""([^""]+)""",
                @"<Logo>([^<]+)</Logo>"
            };
            foreach (string pat in patterns)
            {
                Match m = Regex.Match(manifestXml, pat, RegexOptions.IgnoreCase);
                if (!m.Success) continue;
                string rel = m.Groups[1].Value.Trim().Replace('/', '\\');
                string exact = Path.Combine(rootFolder, rel);
                if (File.Exists(exact)) return exact;

                string dir = Path.GetDirectoryName(exact);
                string stem = Path.GetFileNameWithoutExtension(exact);
                string ext = Path.GetExtension(exact);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    string[] candidates = Directory.GetFiles(dir, stem + "*" + ext);
                    string preferred = candidates.FirstOrDefault(f =>
                        f.IndexOf("contrast", StringComparison.OrdinalIgnoreCase) < 0 &&
                        (f.IndexOf("scale-100", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         f.IndexOf("targetsize-48", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         f.IndexOf("targetsize-32", StringComparison.OrdinalIgnoreCase) >= 0))
                        ?? candidates.FirstOrDefault(f => f.IndexOf("contrast", StringComparison.OrdinalIgnoreCase) < 0)
                        ?? candidates.FirstOrDefault();
                    if (!string.IsNullOrEmpty(preferred)) return preferred;
                }
            }
            return string.Empty;
        }

        private static ImageSource LoadBitmapIconOrNull(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            try
            {
                BitmapImage bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 36;
                bmp.UriSource = new Uri(path, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch { return null; }
        }

        private static string ResolveComServerPath(string classId)
        {
            string[] subKeys = new[]
            {
                @"CLSID\" + classId + @"\InprocServer32",
                @"CLSID\" + classId + @"\LocalServer32"
            };
            foreach (string sk in subKeys)
            {
                try
                {
                    using (RegistryKey key = Registry.ClassesRoot.OpenSubKey(sk, false))
                    {
                        if (key == null) continue;
                        string raw = Convert.ToString(key.GetValue(null) ?? "").Trim();
                        if (!string.IsNullOrWhiteSpace(raw))
                        {
                            return Environment.ExpandEnvironmentVariables(raw);
                        }
                    }
                }
                catch { }
            }
            return string.Empty;
        }

        private static string ResolvePackagedComPackage(string classId)
        {
            RegistryKey[] roots = new[] { Registry.LocalMachine, Registry.CurrentUser };
            string sub = @"SOFTWARE\Classes\PackagedCom\ClassIndex\" + classId;
            const string repoPath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

            List<string> candidates = new List<string>();
            foreach (RegistryKey root in roots)
            {
                try
                {
                    using (RegistryKey key = root.OpenSubKey(sub, false))
                    {
                        if (key == null) continue;
                        string[] names = key.GetSubKeyNames();
                        if (names != null && names.Length > 0)
                            candidates.AddRange(names);
                    }
                }
                catch { }
            }

            if (candidates.Count == 0) return string.Empty;

            // 按版本号降序排列，优先返回当前用户 Repository\Packages 中真实存在的最新版本包
            candidates.Sort(delegate(string a, string b)
            {
                return ParsePackageVersion(b).CompareTo(ParsePackageVersion(a));
            });

            try
            {
                using (RegistryKey repoRoot = Registry.CurrentUser.OpenSubKey(repoPath, false))
                {
                    if (repoRoot != null)
                    {
                        foreach (string cand in candidates)
                        {
                            using (RegistryKey probe = repoRoot.OpenSubKey(cand, false))
                            {
                                if (probe != null) return cand;
                            }
                        }
                    }
                }
            }
            catch { }

            return candidates[0];
        }

        private static string CleanScheduledTaskDisplayName(string taskName)
        {
            if (string.IsNullOrWhiteSpace(taskName)) return string.Empty;
            string s = taskName.Trim();
            // 去除末尾的 _{GUID} / -{GUID}
            s = Regex.Replace(s, @"[_-]?\{[0-9a-fA-F-]{32,36}\}$", "");
            // 去除末尾的 -S-1-5-21-... 用户 SID
            s = Regex.Replace(s, @"[_-]?S-1-5-21-[0-9-]+$", "", RegexOptions.IgnoreCase);
            // 去除末尾的 -128000000001627409-render 等随机触发 ID
            s = Regex.Replace(s, @"-\d{12,}(-[a-zA-Z]+)?$", "");
            s = s.Trim(' ', '-', '_');
            return string.IsNullOrWhiteSpace(s) ? taskName : s;
        }

        private void LoadUwpStartupTasks(List<StartupEntry> list)
        {
            string basePath = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";
            Dictionary<string, UwpPackageInfo> pkgMap = BuildUwpPackageFamilyMap();
            try
            {
                using (RegistryKey root = Registry.CurrentUser.OpenSubKey(basePath, false))
                {
                    if (root == null) return;
                    foreach (string pkgFamily in root.GetSubKeyNames())
                    {
                        try
                        {
                            using (RegistryKey pkgKey = root.OpenSubKey(pkgFamily, false))
                            {
                                if (pkgKey == null) continue;
                                UwpPackageInfo pkgInfo;
                                pkgMap.TryGetValue(pkgFamily, out pkgInfo);

                                foreach (string sub in pkgKey.GetSubKeyNames())
                                {
                                    using (RegistryKey taskKey = pkgKey.OpenSubKey(sub, false))
                                    {
                                        if (taskKey == null) continue;
                                        object stateObj = taskKey.GetValue("State");
                                        if (stateObj == null) continue;

                                        int stateVal = Convert.ToInt32(stateObj);
                                        // 2 = 已启用, 1 = 用户禁用, 0 = 默认禁用
                                        bool enabled = (stateVal == 2);
                                        string fallbackName = pkgFamily;
                                        int under = pkgFamily.IndexOf('_');
                                        if (under > 0) fallbackName = pkgFamily.Substring(0, under);

                                        string displayName = (pkgInfo != null && !string.IsNullOrWhiteSpace(pkgInfo.DisplayName))
                                            ? pkgInfo.DisplayName
                                            : fallbackName;

                                        bool isMs = fallbackName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
                                                    fallbackName.StartsWith("MicrosoftWindows.", StringComparison.OrdinalIgnoreCase) ||
                                                    (pkgInfo != null && !string.IsNullOrWhiteSpace(pkgInfo.Publisher) &&
                                                     pkgInfo.Publisher.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0);

                                        string publisher = (pkgInfo != null && !string.IsNullOrWhiteSpace(pkgInfo.Publisher))
                                            ? pkgInfo.Publisher
                                            : (isMs ? "Microsoft Corporation" : "Microsoft Store App");

                                        string fullSub = basePath + @"\" + pkgFamily + @"\" + sub;

                                        StartupEntry entry = new StartupEntry
                                        {
                                            UniqueKey = "UWP\\" + pkgFamily + "\\" + sub,
                                            Name = displayName,
                                            Description = "UWP / MSIX 商店应用自启 (" + sub + ")",
                                            Publisher = publisher,
                                            RawCommand = pkgFamily + " / " + sub,
                                            ExecutablePath = (pkgInfo != null ? (pkgInfo.InstallLocation ?? "") : ""),
                                            LocationLabel = "商店应用自启 (UWP)",
                                            Category = StartupTabCategory.Startup,
                                            SourceKind = StartupSourceKind.UwpStartupTask,
                                            IsEnabled = enabled,
                                            IsTargetValid = true,
                                            IsMicrosoft = isMs,
                                            RequiresAdmin = false,
                                            RegSubKeyPath = fullSub,
                                            EntryInternalName = sub,
                                            AppIcon = (pkgInfo != null && pkgInfo.Icon != null) ? pkgInfo.Icon : IconHelper.GetFileIcon("")
                                        };
                                        list.Add(entry);
                                    }
                                }
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        private static bool SetUwpStartupTaskEnabled(StartupEntry entry, bool enable, out string message)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(entry.RegSubKeyPath, true))
                {
                    if (key != null)
                    {
                        key.SetValue("State", enable ? 2 : 1, RegistryValueKind.DWord);
                        message = (enable ? "已允许商店应用自启：" : "已禁止商店应用自启：") + entry.Name;
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                message = "修改 UWP 自启状态失败：" + ex.Message;
                return false;
            }
            message = "无法打开 UWP 自启注册表项";
            return false;
        }

        private static Dictionary<string, long> CaptureRunningProcessMemoryMap()
        {
            Dictionary<string, long> map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (Process p in Process.GetProcesses())
                {
                    try
                    {
                        string name = p.ProcessName;
                        if (string.IsNullOrEmpty(name)) continue;
                        long ws = p.WorkingSet64;
                        long existing;
                        if (map.TryGetValue(name, out existing))
                            map[name] = existing + ws;
                        else
                            map[name] = ws;
                    }
                    catch { }
                    finally
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
            catch { }
            return map;
        }

        private static void SyncGuardedStartupKey(StartupEntry entry, bool addGuard)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.EntryInternalName)) return;
            string hiveTag = entry.IsLocalMachineHive ? "HKLM" : "HKCU";
            string prefix = string.Format("{0}|{1}|{2}|{3}|",
                hiveTag, entry.RegSubKeyPath ?? "", entry.RegApprovedSubKeyPath ?? "", entry.EntryInternalName);

            List<string> list = AppConfig.Current.GuardedDisabledStartupKeys;
            if (list == null)
            {
                list = new List<string>();
                AppConfig.Current.GuardedDisabledStartupKeys = list;
            }

            list.RemoveAll(x => x != null && x.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (addGuard)
            {
                string safeName = (entry.Name ?? entry.EntryInternalName).Replace("|", " ");
                list.Add(prefix + safeName);
            }
            AppConfig.SaveSettings();
        }

        private void RemoveFallbackDisabledItem(string uniqueKey)
        {
            List<FallbackDisabledRegRecord> saved = AppConfig.LoadJson<List<FallbackDisabledRegRecord>>(_disabledRegStorePath);
            if (saved == null) return;
            if (saved.RemoveAll(x => string.Equals(x.UniqueKey, uniqueKey, StringComparison.OrdinalIgnoreCase)) > 0)
                AppConfig.SaveJson(_disabledRegStorePath, saved);
        }
    }
}

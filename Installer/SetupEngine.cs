using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading;
using Microsoft.Win32;

namespace CleanGuardSetup
{
    public class SetupOptions
    {
        public string InstallDir { get; set; }
        public bool CreateDesktopShortcut { get; set; }
        public bool CreateStartMenuShortcut { get; set; }
        public bool EnableAutoStart { get; set; }
        public bool LaunchAfterInstall { get; set; }
    }

    public static class SetupEngine
    {
        public const string AppDisplayName = "DAFT CLEAN";
        public const string AppVersion = "2.1.0";
        public const string AppPublisher = "DAFT CLEAN Studio";
        public const string UninstallRegKeyName = "DAFT_CLEAN";
        public const string UninstallRegSubPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + UninstallRegKeyName;
        public const string AutoStartTaskName = "DAFT_CLEAN_AutoStart";
        public const string MainExeName = "DAFT CLEAN.exe";
        public const string UninstallerExeName = "Uninstall.exe";

        public static string GetDefaultInstallDir()
        {
            string existing = DetectInstalledLocation();
            if (!string.IsNullOrWhiteSpace(existing)) return existing;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DAFT CLEAN");
        }

        public static string DetectInstalledLocation()
        {
            try
            {
                using (RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey k = baseKey.OpenSubKey(UninstallRegSubPath, false))
                {
                    if (k != null)
                    {
                        string loc = Convert.ToString(k.GetValue("InstallLocation") ?? "").Trim();
                        if (!string.IsNullOrWhiteSpace(loc)) return loc.TrimEnd('\\');
                    }
                }
            }
            catch { }

            // 若是从已安装目录的 Uninstall.exe 启动，直接返回所在目录
            try
            {
                string self = Process.GetCurrentProcess().MainModule.FileName;
                string dir = Path.GetDirectoryName(self);
                if (!string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, MainExeName)))
                    return dir.TrimEnd('\\');
            }
            catch { }

            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DAFT CLEAN");
        }

        public static bool Install(SetupOptions opts, Action<string, int> onProgress, out string message)
        {
            message = string.Empty;
            if (opts == null || string.IsNullOrWhiteSpace(opts.InstallDir))
            {
                message = "安装目录不能为空。";
                return false;
            }

            string targetDir = opts.InstallDir.Trim().TrimEnd('\\');
            string mainExePath = Path.Combine(targetDir, MainExeName);
            string rulesPath = Path.Combine(targetDir, "community_rules.json");
            string uninstExePath = Path.Combine(targetDir, UninstallerExeName);

            try
            {
                Report(onProgress, "正在检查并关闭旧版运行实例...", 10);
                StopRunningMainApp();

                Report(onProgress, "正在创建安装目录...", 22);
                Directory.CreateDirectory(targetDir);

                Report(onProgress, "正在释放核心程序 DAFT CLEAN.exe...", 42);
                ExtractGzipResource("DAFT_CLEAN.exe.gz", mainExePath);

                Report(onProgress, "正在释放 76 条分类弹窗规则库...", 56);
                ExtractGzipResource("community_rules.json.gz", rulesPath);

                Report(onProgress, "正在写入独立卸载程序 Uninstall.exe...", 68);
                string selfExe = Process.GetCurrentProcess().MainModule.FileName;
                if (!string.Equals(Path.GetFullPath(selfExe), Path.GetFullPath(uninstExePath), StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(selfExe, uninstExePath, true);
                }

                Report(onProgress, "正在注册 Windows 应用卸载清单...", 78);
                long estKb = 0;
                try
                {
                    estKb = (new FileInfo(mainExePath).Length + new FileInfo(rulesPath).Length + new FileInfo(uninstExePath).Length) / 1024L;
                }
                catch { }
                WriteUninstallRegistry(targetDir, mainExePath, uninstExePath, Math.Max(512, estKb));

                Report(onProgress, "正在创建快捷方式...", 86);
                if (opts.CreateDesktopShortcut)
                {
                    string deskLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), AppDisplayName + ".lnk");
                    CreateShortcut(deskLnk, mainExePath, "", targetDir, "DAFT CLEAN 轻量系统清理与弹窗防护套件");
                }

                if (opts.CreateStartMenuShortcut)
                {
                    string smDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), AppDisplayName);
                    Directory.CreateDirectory(smDir);
                    CreateShortcut(Path.Combine(smDir, AppDisplayName + ".lnk"), mainExePath, "", targetDir, "DAFT CLEAN 轻量系统清理与弹窗防护套件");
                    CreateShortcut(Path.Combine(smDir, "卸载 " + AppDisplayName + ".lnk"), uninstExePath, "--uninstall", targetDir, "卸载 DAFT CLEAN");
                }

                Report(onProgress, "正在配置后台守护与开机自启...", 94);
                if (opts.EnableAutoStart)
                {
                    RegisterHighPrivilegeAutoStartTask(mainExePath);
                }
                else
                {
                    RemoveAutoStartEntries();
                }

                // 标记已完成初始化自启配置，避免主程序首次启动重复覆盖用户的自启选择
                try
                {
                    string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DAFT CLEAN");
                    Directory.CreateDirectory(dataDir);
                    File.WriteAllText(Path.Combine(dataDir, ".autostart_initialized"), DateTime.Now.ToString("O"));
                }
                catch { }

                Report(onProgress, "安装完成！", 100);
                message = "DAFT CLEAN v" + AppVersion + " 已成功安装至：" + targetDir;
                return true;
            }
            catch (Exception ex)
            {
                message = "安装失败：" + ex.Message;
                return false;
            }
        }

        public static bool Uninstall(string installDir, bool removeUserData, Action<string, int> onProgress, out string message)
        {
            message = string.Empty;
            string targetDir = (installDir ?? "").Trim().TrimEnd('\\');

            try
            {
                Report(onProgress, "正在停止正在运行的 DAFT CLEAN 守护进程...", 15);
                StopRunningMainApp();

                Report(onProgress, "正在移除开机自启计划任务与注册表项...", 35);
                RemoveAutoStartEntries();

                Report(onProgress, "正在删除桌面与开始菜单快捷方式...", 55);
                TryDeleteFile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), AppDisplayName + ".lnk"));
                TryDeleteFile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppDisplayName + ".lnk"));
                TryDeleteDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), AppDisplayName));
                TryDeleteDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppDisplayName));

                Report(onProgress, "正在移除 Windows 控制面板卸载清单...", 72);
                try
                {
                    using (RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                    {
                        baseKey.DeleteSubKeyTree(UninstallRegSubPath, false);
                    }
                }
                catch { }

                if (removeUserData)
                {
                    Report(onProgress, "正在清除本地用户配置、规则与快照缓存...", 84);
                    string userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DAFT CLEAN");
                    TryDeleteDir(userData);
                }

                Report(onProgress, "正在清理安装目录程序文件...", 92);
                if (!string.IsNullOrWhiteSpace(targetDir) && Directory.Exists(targetDir))
                {
                    TryDeleteFile(Path.Combine(targetDir, MainExeName));
                    TryDeleteFile(Path.Combine(targetDir, "community_rules.json"));
                    ScheduleSelfCleanupDir(targetDir);
                }

                Report(onProgress, "卸载完成！", 100);
                message = "DAFT CLEAN 已从您的计算机中干净卸载。";
                return true;
            }
            catch (Exception ex)
            {
                message = "卸载过程中出现异常：" + ex.Message;
                return false;
            }
        }

        public static void LaunchInstalledApp(string installDir)
        {
            try
            {
                string exe = Path.Combine(installDir.TrimEnd('\\'), MainExeName);
                if (File.Exists(exe))
                {
                    ProcessStartInfo psi = new ProcessStartInfo(exe);
                    psi.UseShellExecute = true;
                    psi.WorkingDirectory = installDir;
                    Process.Start(psi);
                }
            }
            catch { }
        }

        private static void Report(Action<string, int> cb, string msg, int pct)
        {
            if (cb != null) cb(msg, pct);
        }

        private static void StopRunningMainApp()
        {
            try
            {
                string[] procNames = new string[] { "DAFT CLEAN", "CleanGuard" };
                bool stoppedAny = false;
                foreach (string name in procNames)
                {
                    Process[] procs = Process.GetProcessesByName(name);
                    foreach (Process p in procs)
                    {
                        stoppedAny = true;
                        try
                        {
                            p.CloseMainWindow();
                            if (!p.WaitForExit(1500))
                            {
                                p.Kill();
                                p.WaitForExit(2000);
                            }
                        }
                        catch { }
                        finally { try { p.Dispose(); } catch { } }
                    }
                }
                if (stoppedAny) Thread.Sleep(400);
            }
            catch { }
        }

        private static void ExtractGzipResource(string logicalName, string outputPath)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream resStream = asm.GetManifestResourceStream(logicalName))
            {
                if (resStream == null)
                    throw new FileNotFoundException("安装包内部缺少资源：" + logicalName);

                using (GZipStream gz = new GZipStream(resStream, CompressionMode.Decompress))
                using (FileStream fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    gz.CopyTo(fs);
                }
            }
        }

        private static void WriteUninstallRegistry(string installDir, string mainExePath, string uninstExePath, long estimatedKb)
        {
            using (RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (RegistryKey k = baseKey.CreateSubKey(UninstallRegSubPath))
            {
                if (k == null) return;
                k.SetValue("DisplayName", AppDisplayName, RegistryValueKind.String);
                k.SetValue("DisplayVersion", AppVersion, RegistryValueKind.String);
                k.SetValue("Publisher", AppPublisher, RegistryValueKind.String);
                k.SetValue("DisplayIcon", mainExePath + ",0", RegistryValueKind.String);
                k.SetValue("InstallLocation", installDir, RegistryValueKind.String);
                k.SetValue("UninstallString", string.Format("\"{0}\" --uninstall", uninstExePath), RegistryValueKind.String);
                k.SetValue("QuietUninstallString", string.Format("\"{0}\" --uninstall --silent", uninstExePath), RegistryValueKind.String);
                k.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"), RegistryValueKind.String);
                k.SetValue("EstimatedSize", unchecked((int)estimatedKb), RegistryValueKind.DWord);
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                k.SetValue("URLInfoAbout", "https://github.com/sinholYip/CleanGuard", RegistryValueKind.String);
            }
        }

        private static void CreateShortcut(string shortcutPath, string targetPath, string arguments, string workDir, string description)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return;
                dynamic shell = Activator.CreateInstance(shellType);
                dynamic lnk = shell.CreateShortcut(shortcutPath);
                lnk.TargetPath = targetPath;
                lnk.Arguments = arguments ?? "";
                lnk.WorkingDirectory = workDir ?? "";
                lnk.Description = description ?? "";
                lnk.IconLocation = targetPath + ",0";
                lnk.Save();
            }
            catch { }
        }

        private static void RegisterHighPrivilegeAutoStartTask(string exePath)
        {
            bool ok = false;
            try
            {
                Type serviceType = Type.GetTypeFromProgID("Schedule.Service");
                if (serviceType != null)
                {
                    dynamic service = Activator.CreateInstance(serviceType);
                    service.Connect();
                    dynamic rootFolder = service.GetFolder("\\");
                    dynamic td = service.NewTask(0);
                    td.RegistrationInfo.Description = "DAFT CLEAN 开机高权限免 UAC 静默驻留守护任务";
                    td.RegistrationInfo.Author = AppDisplayName;
                    td.Principal.LogonType = 3;
                    td.Principal.RunLevel = 1;
                    td.Settings.Enabled = true;
                    td.Settings.DisallowStartIfOnBatteries = false;
                    td.Settings.StopIfGoingOnBatteries = false;
                    td.Settings.ExecutionTimeLimit = "PT0S";
                    td.Settings.StartWhenAvailable = true;
                    td.Settings.MultipleInstances = 2;

                    dynamic trigger = td.Triggers.Create(9);
                    trigger.Enabled = true;

                    dynamic action = td.Actions.Create(0);
                    action.Path = exePath;
                    action.Arguments = "--autostart";
                    action.WorkingDirectory = Path.GetDirectoryName(exePath) ?? "";

                    rootFolder.RegisterTaskDefinition(AutoStartTaskName, td, 6, null, null, 3, null);
                    ok = true;
                }
            }
            catch { }

            if (!ok)
            {
                try
                {
                    using (RegistryKey rk = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                    {
                        if (rk != null)
                            rk.SetValue(AppDisplayName, string.Format("\"{0}\" --autostart", exePath), RegistryValueKind.String);
                    }
                }
                catch { }
            }
            else
            {
                RemoveRunKeyOnly();
            }
        }

        private static void RemoveAutoStartEntries()
        {
            RemoveRunKeyOnly();
            try
            {
                Type serviceType = Type.GetTypeFromProgID("Schedule.Service");
                if (serviceType != null)
                {
                    dynamic service = Activator.CreateInstance(serviceType);
                    service.Connect();
                    dynamic root = service.GetFolder("\\");
                    try { root.DeleteTask(AutoStartTaskName, 0); } catch { }
                    try { root.DeleteTask("SS_CLEAN_AutoStart", 0); } catch { }
                    try { root.DeleteTask("CleanGuard_AutoStart", 0); } catch { }
                }
            }
            catch { }
        }

        private static void RemoveRunKeyOnly()
        {
            try
            {
                using (RegistryKey rk = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (rk != null)
                    {
                        rk.DeleteValue(AppDisplayName, false);
                        rk.DeleteValue("SS CLEAN", false);
                        rk.DeleteValue("CleanGuard", false);
                    }
                }
            }
            catch { }
        }

        private static void ScheduleSelfCleanupDir(string installDir)
        {
            try
            {
                // 安全护栏：仅允许延迟清理包含 DAFT CLEAN、SS CLEAN 或 CleanGuard 的专属目录
                string leaf = Path.GetFileName(installDir.TrimEnd('\\')) ?? "";
                if (leaf.IndexOf("DAFT CLEAN", StringComparison.OrdinalIgnoreCase) < 0 &&
                    leaf.IndexOf("SS CLEAN", StringComparison.OrdinalIgnoreCase) < 0 &&
                    leaf.IndexOf("CleanGuard", StringComparison.OrdinalIgnoreCase) < 0)
                    return;

                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe");
                psi.Arguments = string.Format("/c ping 127.0.0.1 -n 2 > nul & rd /s /q \"{0}\"", installDir);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                Process.Start(psi);
            }
            catch { }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }
            }
            catch { }
        }

        private static void TryDeleteDir(string dir)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch { }
        }
    }
}

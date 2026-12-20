using System;
using CleanGuard.Core;
using Microsoft.Win32;

namespace CleanGuard.Services
{
    /// <summary>
    /// 本软件自身的开机自启管理器：
    /// 1) 管理员权限下优先注册 Windows 计划任务（登录时以最高权限静默后台运行 --autostart，免 UAC 弹窗）
    /// 2) 普通权限或计划任务不可用时自动写入 HKCU\Software\Microsoft\Windows\CurrentVersion\Run
    /// </summary>
    public static class AutoStartSelfManager
    {
        public const string AppRegValueName = "CleanGuard";
        public const string TaskName = "CleanGuard_AutoStart";
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public static bool IsAutoStartEnabled()
        {
            if (IsScheduledTaskRegistered())
                return true;

            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (key != null)
                    {
                        object val = key.GetValue(AppRegValueName);
                        if (val != null && !string.IsNullOrWhiteSpace(val.ToString()))
                            return true;
                    }
                }
            }
            catch { }

            return false;
        }

        public static string GetAutoStartModeDescription()
        {
            if (IsScheduledTaskRegistered())
                return "已开启（计划任务·高权限免UAC静默自启）";
            if (IsRegistryRunEnabled())
                return "已开启（注册表登录静默自启）";
            return "未开启";
        }

        public static bool IsRegistryRunEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (key != null)
                    {
                        object val = key.GetValue(AppRegValueName);
                        return val != null && !string.IsNullOrWhiteSpace(val.ToString());
                    }
                }
            }
            catch { }
            return false;
        }

        public static bool IsScheduledTaskRegistered()
        {
            try
            {
                Type serviceType = Type.GetTypeFromProgID("Schedule.Service");
                if (serviceType == null) return false;
                dynamic service = Activator.CreateInstance(serviceType);
                service.Connect();
                dynamic rootFolder = service.GetFolder("\\");
                dynamic task = rootFolder.GetTask(TaskName);
                return task != null && (bool)task.Enabled;
            }
            catch
            {
                return false;
            }
        }

        public static bool SetAutoStart(bool enable, out string message)
        {
            string exePath = PrivilegeHelper.GetExecutablePath();
            string launchCmd = string.Format("\"{0}\" --autostart", exePath);

            if (enable)
            {
                // 若当前具有管理员权限，优先配置最高权限免 UAC 计划任务
                if (PrivilegeHelper.IsAdministrator())
                {
                    string args = string.Format(
                        "/Create /F /TN \"{0}\" /TR \"\\\"{1}\\\" --autostart\" /SC ONLOGON /RL HIGHEST",
                        TaskName, exePath);
                    Tuple<int, string> res = PrivilegeHelper.RunHiddenCommand("schtasks.exe", args, 8000);
                    if (res.Item1 == 0)
                    {
                        // 移除注册表重复自启项，避免登录时启动两次
                        RemoveRegistryRun();
                        message = "已开启开机自启（高权限静默驻留托盘，免 UAC 弹窗）";
                        return true;
                    }
                }

                // 回退或普通用户模式：写入当前用户注册表 Run
                try
                {
                    using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                    {
                        if (key != null)
                        {
                            key.SetValue(AppRegValueName, launchCmd, RegistryValueKind.String);
                            message = "已开启开机自启（开机自动静默驻留系统托盘）";
                            return true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    message = "设置开机自启失败：" + ex.Message;
                    return false;
                }

                message = "无法打开注册表启动项键";
                return false;
            }
            else
            {
                bool okReg = RemoveRegistryRun();
                if (PrivilegeHelper.IsAdministrator() || IsScheduledTaskRegistered())
                {
                    PrivilegeHelper.RunHiddenCommand("schtasks.exe", string.Format("/Delete /F /TN \"{0}\"", TaskName), 6000);
                }
                message = "已关闭开机自启";
                return okReg || !IsAutoStartEnabled();
            }
        }

        /// <summary>
        /// 若用户已开启自启且移动了 exe 位置，启动时自动同步最新 exe 路径
        /// </summary>
        public static void EnsurePathUpToDate()
        {
            if (!IsAutoStartEnabled()) return;
            string msg;
            SetAutoStart(true, out msg);
        }

        private static bool RemoveRegistryRun()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key != null && key.GetValue(AppRegValueName) != null)
                        key.DeleteValue(AppRegValueName, false);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}

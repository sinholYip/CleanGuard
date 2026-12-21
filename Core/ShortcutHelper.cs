using System;
using System.IO;
using System.Reflection;

namespace CleanGuard.Core
{
    public static class ShortcutHelper
    {
        [ThreadStatic]
        private static object _threadShell;
        [ThreadStatic]
        private static Type _threadShellType;

        /// <summary>
        /// 解析 .lnk 快捷方式的目标路径与工作目录（线程内复用 WScript.Shell COM 实例，提速且避免重复激活）
        /// </summary>
        public static string ResolveShortcutTarget(string lnkPath)
        {
            if (string.IsNullOrWhiteSpace(lnkPath) || !File.Exists(lnkPath))
                return string.Empty;

            try
            {
                if (_threadShell == null)
                {
                    _threadShellType = Type.GetTypeFromProgID("WScript.Shell");
                    if (_threadShellType == null) return string.Empty;
                    _threadShell = Activator.CreateInstance(_threadShellType);
                }

                object shortcut = _threadShellType.InvokeMember(
                    "CreateShortcut",
                    BindingFlags.InvokeMethod,
                    null,
                    _threadShell,
                    new object[] { lnkPath });

                if (shortcut == null) return string.Empty;
                object targetObj = shortcut.GetType().InvokeMember(
                    "TargetPath",
                    BindingFlags.GetProperty,
                    null,
                    shortcut,
                    null);

                return targetObj != null ? targetObj.ToString() : string.Empty;
            }
            catch
            {
                _threadShell = null;
                return string.Empty;
            }
        }

        public static bool CreateDesktopShortcut(string appName, string description)
        {
            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string lnkPath = Path.Combine(desktop, appName + ".lnk");
                string exePath = PrivilegeHelper.GetExecutablePath();

                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return false;
                object shell = Activator.CreateInstance(shellType);
                object shortcut = shellType.InvokeMember(
                    "CreateShortcut",
                    BindingFlags.InvokeMethod,
                    null,
                    shell,
                    new object[] { lnkPath });

                Type scType = shortcut.GetType();
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { exePath });
                scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { Path.GetDirectoryName(exePath) });
                scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { description });
                scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { exePath + ",0" });
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}

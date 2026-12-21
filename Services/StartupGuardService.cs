using System;
using System.Collections.Generic;
using System.Threading;
using CleanGuard.Core;
using CleanGuard.Modules.StartupManager;
using Microsoft.Win32;

namespace CleanGuard.Services
{
    /// <summary>
    /// P2 自启防回弹守护盾：
    /// 基于 Win32 RegNotifyChangeKeyValue（事件驱动、平时 0% CPU 占用），
    /// 实时守护用户已在 DAFT CLEAN 中禁止的启动项。一旦第三方软件偷偷重新改回允许自启，瞬间自动回滚并通知用户。
    /// </summary>
    public class StartupGuardService : IDisposable
    {
        private readonly List<Thread> _watchThreads = new List<Thread>();
        private readonly ManualResetEvent _stopEvent = new ManualResetEvent(false);
        private volatile bool _disposed;
        private long _suspendUntilTicks;
        private readonly Dictionary<string, DateTime> _notifyCooldown = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        /// <summary>拦截到流氓软件偷偷复活开机自启时触发 (displayName, locationSummary)</summary>
        public event Action<string, string> OnReboundBlocked;

        public void Start()
        {
            if (_watchThreads.Count > 0) return;

            StartWatcher(NativeMethods.HKEY_CURRENT_USER, @"Software\Microsoft\Windows\CurrentVersion\Run", "HKCU Run");
            StartWatcher(NativeMethods.HKEY_CURRENT_USER, @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "HKCU StartupApproved");

            if (PrivilegeHelper.IsAdministrator())
            {
                StartWatcher(NativeMethods.HKEY_LOCAL_MACHINE, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "HKLM Run");
                StartWatcher(NativeMethods.HKEY_LOCAL_MACHINE, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "HKLM StartupApproved");
            }
        }

        /// <summary>当用户主动在界面操作启动项开关时短暂挂起 2 秒，避免误拦本软件自身操作</summary>
        public void SuspendBriefly()
        {
            Interlocked.Exchange(ref _suspendUntilTicks, DateTime.UtcNow.AddSeconds(2).Ticks);
        }

        private void StartWatcher(UIntPtr rootHive, string subKeyPath, string label)
        {
            Thread t = new Thread(delegate()
            {
                IntPtr hKey = IntPtr.Zero;
                try
                {
                    int openRc = NativeMethods.RegOpenKeyEx(
                        rootHive, subKeyPath, 0, NativeMethods.KEY_NOTIFY | NativeMethods.KEY_READ, out hKey);
                    if (openRc != 0 || hKey == IntPtr.Zero) return;

                    using (AutoResetEvent changeEvent = new AutoResetEvent(false))
                    {
                        WaitHandle[] handles = new WaitHandle[] { _stopEvent, changeEvent };
                        while (!_disposed)
                        {
                            int rc = NativeMethods.RegNotifyChangeKeyValue(
                                hKey,
                                false,
                                NativeMethods.REG_NOTIFY_CHANGE_NAME | NativeMethods.REG_NOTIFY_CHANGE_LAST_SET,
                                changeEvent.SafeWaitHandle.DangerousGetHandle(),
                                true);

                            if (rc != 0) break;

                            int idx = WaitHandle.WaitAny(handles);
                            if (idx == 0 || _disposed) break;

                            // 留出 250ms 防抖，等待目标程序写完注册表键值
                            if (_stopEvent.WaitOne(250)) break;

                            if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _suspendUntilTicks))
                                continue;

                            if (AppConfig.Current.GuardStartupRebound)
                            {
                                EnforceGuardedStartupEntries();
                            }
                        }
                    }
                }
                catch { }
                finally
                {
                    if (hKey != IntPtr.Zero)
                    {
                        try { NativeMethods.RegCloseKey(hKey); } catch { }
                    }
                }
            });
            t.IsBackground = true;
            t.Name = "DAFT_CLEAN_RegWatch_" + label;
            _watchThreads.Add(t);
            t.Start();
        }

        private void EnforceGuardedStartupEntries()
        {
            List<string> guarded = AppConfig.Current.GuardedDisabledStartupKeys;
            if (guarded == null || guarded.Count == 0) return;

            List<string> snapshot = new List<string>(guarded);
            foreach (string spec in snapshot)
            {
                if (string.IsNullOrWhiteSpace(spec)) continue;
                string[] parts = spec.Split('|');
                if (parts.Length < 5) continue;

                string hiveTag = parts[0];
                string runPath = parts[1];
                string approvedPath = parts[2];
                string valName = parts[3];
                string displayName = parts[4];

                bool isLm = string.Equals(hiveTag, "HKLM", StringComparison.OrdinalIgnoreCase);
                if (isLm && !PrivilegeHelper.IsAdministrator()) continue;

                RegistryKey hive = isLm ? Registry.LocalMachine : Registry.CurrentUser;
                try
                {
                    // 先检查该 Run 项是否依然存在
                    bool existsInRun = false;
                    using (RegistryKey rk = hive.OpenSubKey(runPath, false))
                    {
                        if (rk != null && rk.GetValue(valName) != null)
                            existsInRun = true;
                    }
                    if (!existsInRun) continue;

                    // 检查 StartupApproved 是否已被软件篡改回“允许启动”(缺失 或 首字节为偶数)
                    bool currentlyEnabled = true;
                    using (RegistryKey ak = hive.OpenSubKey(approvedPath, false))
                    {
                        if (ak != null)
                        {
                            byte[] data = ak.GetValue(valName) as byte[];
                            if (data != null && data.Length >= 4)
                                currentlyEnabled = (data[0] % 2 == 0);
                        }
                    }

                    if (currentlyEnabled)
                    {
                        SuspendBriefly();
                        using (RegistryKey akWrite = hive.CreateSubKey(approvedPath))
                        {
                            if (akWrite != null)
                            {
                                akWrite.SetValue(valName, StartupManagerEngine.BuildStartupApprovedBytesPublic(false), RegistryValueKind.Binary);
                                NotifyReboundThrottled(displayName, hiveTag + " 启动项");
                            }
                        }
                    }
                }
                catch { }
            }
        }

        private void NotifyReboundThrottled(string displayName, string location)
        {
            DateTime last;
            if (_notifyCooldown.TryGetValue(displayName, out last) && (DateTime.UtcNow - last).TotalSeconds < 30)
                return;
            _notifyCooldown[displayName] = DateTime.UtcNow;

            if (OnReboundBlocked != null) OnReboundBlocked(displayName, location);
        }

        public void Dispose()
        {
            _disposed = true;
            try { _stopEvent.Set(); } catch { }
            try { _stopEvent.Dispose(); } catch { }
        }
    }
}

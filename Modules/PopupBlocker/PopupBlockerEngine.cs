using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using System.Windows.Threading;
using CleanGuard.Core;
using Microsoft.Win32;

namespace CleanGuard.Modules.PopupBlocker
{
    public class PopupBlockerEngine : IDisposable
    {
        private class PidCacheEntry
        {
            public string ExecutablePath;
            public string ProcessName;
            public bool IsElevated;
            public DateTime CachedAtUtc;
        }

        private class CommunityRulePackDto
        {
            public string version { get; set; }
            public List<PopupRule> rules { get; set; }
        }

        private readonly string _rulesPath;
        private readonly string _recordsPath;
        private readonly string _statsPath;
        private readonly uint _selfPid;

        private IntPtr _winEventHookShow;
        private IntPtr _winEventHookLocation;
        private IntPtr _winEventHookName;
        private IntPtr _winEventHookForeground;
        private NativeMethods.WinEventDelegate _winEventDelegate;
        private DispatcherTimer _sweepTimer;
        private DispatcherTimer _saveDebounceTimer;

        private bool _rulesDirty;
        private bool _recordsDirty;
        private bool _statsDirty;

        private IntPtr _lastLegitForegroundHwnd = IntPtr.Zero;
        private uint _lastLegitForegroundPid = 0;
        private DateTime _lastFullscreenQueryUtc = DateTime.MinValue;
        private bool _cachedFullscreenBusy = false;

        private readonly HashSet<long> _recordedWindowHandles = new HashSet<long>();
        private readonly Dictionary<long, DateTime> _recentlyBlockedHandles = new Dictionary<long, DateTime>();
        private readonly Dictionary<long, int> _handleEscalationCounts = new Dictionary<long, int>();
        private readonly Dictionary<long, DateTime> _winEventThrottle = new Dictionary<long, DateTime>();
        private readonly Dictionary<uint, PidCacheEntry> _pidCache = new Dictionary<uint, PidCacheEntry>();
        private readonly Dictionary<string, DateTime> _uipiWarnedProcs = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        public List<PopupRule> Rules { get; private set; }
        public List<PopupWindowRecord> WindowRecords { get; private set; }
        public int TotalBlockedCount { get; private set; }
        public bool IsPickerActive { get; set; }

        public event Action<PopupRule, PopupWindowRecord> OnPopupBlocked;
        public event Action<PopupWindowRecord> OnWindowRecorded;
        public event Action<PopupRule, InspectedWindowInfo> OnUipiElevationNeeded;

        private static readonly HashSet<string> ProtectedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "explorer.exe", "dwm.exe", "SearchHost.exe", "SearchApp.exe", "SearchUI.exe",
            "ShellExperienceHost.exe", "StartMenuExperienceHost.exe", "TextInputHost.exe",
            "LockApp.exe", "Taskmgr.exe", "sihost.exe", "csrss.exe", "winlogon.exe",
            "consent.exe", "SystemSettings.exe", "ctfmon.exe", "Widgets.exe",
            "svchost.exe", "lsass.exe", "services.exe", "smss.exe", "wininit.exe",
            "CleanGuard.exe"
        };

        // 禁止对系统/浏览器/IDE/通讯主程序启用强杀或 IFEO 源头禁启，防止误操作导致无法使用常用软件
        private static readonly HashSet<string> KillAndIfeoDeniedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "explorer.exe", "dwm.exe", "svchost.exe", "csrss.exe", "winlogon.exe", "lsass.exe",
            "services.exe", "smss.exe", "wininit.exe", "cmd.exe", "powershell.exe", "pwsh.exe",
            "conhost.exe", "Taskmgr.exe", "regedit.exe", "mmc.exe", "msiexec.exe", "rundll32.exe",
            "systray.exe", "CleanGuard.exe", "chrome.exe", "msedge.exe", "firefox.exe",
            "WeChat.exe", "Weixin.exe", "QQ.exe", "Feishu.exe", "DingTalk.exe", "Code.exe",
            "devenv.exe", "wps.exe", "et.exe", "wpp.exe", "WINWORD.EXE", "EXCEL.EXE", "POWERPNT.EXE"
        };

        private static readonly HashSet<string> ProtectedClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
            "NotifyIconOverflowWindow", "#32768", "tooltips_class32", "SysShadow",
            "IME", "MSCTFIME UI", "Windows.UI.Core.CoreWindow"
        };

        public PopupBlockerEngine()
        {
            _selfPid = (uint)Process.GetCurrentProcess().Id;
            _rulesPath = Path.Combine(AppConfig.DataDir, "popup_rules.json");
            _recordsPath = Path.Combine(AppConfig.DataDir, "popup_records.json");
            _statsPath = Path.Combine(AppConfig.DataDir, "popup_stats.json");

            LoadData();
            CleanupOldRecords();
        }

        public void Start()
        {
            if (_sweepTimer != null) return;

            // 1. 多事件 WinEventHook 实时监听：显示 / 滑入位移 / 延迟改标题 / 前台焦点变化
            _winEventDelegate = new NativeMethods.WinEventDelegate(OnWinEventCallback);
            uint flags = NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS;

            _winEventHookShow = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_SHOW, NativeMethods.EVENT_OBJECT_SHOW,
                IntPtr.Zero, _winEventDelegate, 0, 0, flags);

            _winEventHookLocation = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_LOCATIONCHANGE, NativeMethods.EVENT_OBJECT_LOCATIONCHANGE,
                IntPtr.Zero, _winEventDelegate, 0, 0, flags);

            _winEventHookName = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_NAMECHANGE, NativeMethods.EVENT_OBJECT_NAMECHANGE,
                IntPtr.Zero, _winEventDelegate, 0, 0, flags);

            _winEventHookForeground = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND, NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, _winEventDelegate, 0, 0, flags);

            // 2. 低耗兜底巡检（降低至 1.8 秒，结合 PID 缓存降低 90% 后台 CPU 开销）
            _sweepTimer = new DispatcherTimer();
            _sweepTimer.Interval = TimeSpan.FromMilliseconds(1800);
            _sweepTimer.Tick += delegate { SweepVisibleWindows(); };
            _sweepTimer.Start();

            // 3. 5 秒延迟防抖合并写盘，杜绝高频弹窗时反复全量序列化 JSON
            _saveDebounceTimer = new DispatcherTimer();
            _saveDebounceTimer.Interval = TimeSpan.FromSeconds(5);
            _saveDebounceTimer.Tick += delegate
            {
                _saveDebounceTimer.Stop();
                FlushPendingSaves();
            };
        }

        private void OnWinEventCallback(
            IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            if (hwnd == IntPtr.Zero || IsPickerActive) return;

            if (eventType == NativeMethods.EVENT_SYSTEM_FOREGROUND)
            {
                TrackLegitForegroundWindow(hwnd);
                return;
            }

            if (idObject != NativeMethods.OBJID_WINDOW) return;

            // 对高频 LOCATIONCHANGE / NAMECHANGE 按句柄节流（350ms 内不重复检测同一窗口）
            if (eventType == NativeMethods.EVENT_OBJECT_LOCATIONCHANGE ||
                eventType == NativeMethods.EVENT_OBJECT_NAMECHANGE)
            {
                long key = hwnd.ToInt64();
                DateTime lastAt;
                DateTime now = DateTime.UtcNow;
                if (_winEventThrottle.TryGetValue(key, out lastAt) && (now - lastAt).TotalMilliseconds < 350)
                    return;
                if (_winEventThrottle.Count > 512) _winEventThrottle.Clear();
                _winEventThrottle[key] = now;
            }

            try
            {
                InspectAndProcessSingleWindow(hwnd);
            }
            catch { }
        }

        private void TrackLegitForegroundWindow(IntPtr hwnd)
        {
            try
            {
                uint pid;
                NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
                if (pid == 0 || pid == _selfPid) return;
                NativeMethods.RECT r = NativeMethods.GetAccurateWindowRect(hwnd);
                // 仅记录尺寸较大的正常主窗口作为焦点还原目标，避免把弹窗自身当成合法前台
                if (r.Width >= 600 && r.Height >= 400)
                {
                    _lastLegitForegroundHwnd = hwnd;
                    _lastLegitForegroundPid = pid;
                }
            }
            catch { }
        }

        private bool IsFullscreenOrGameModeActive()
        {
            DateTime now = DateTime.UtcNow;
            if ((now - _lastFullscreenQueryUtc).TotalSeconds < 2.0)
                return _cachedFullscreenBusy;
            _lastFullscreenQueryUtc = now;
            _cachedFullscreenBusy = NativeMethods.IsUserInFullscreenOrBusy();
            return _cachedFullscreenBusy;
        }

        private PidCacheEntry GetCachedProcessInfo(uint pid)
        {
            DateTime now = DateTime.UtcNow;
            PidCacheEntry cached;
            if (_pidCache.TryGetValue(pid, out cached))
            {
                if ((now - cached.CachedAtUtc).TotalSeconds < 30)
                    return cached;
            }

            if (_pidCache.Count > 512)
            {
                List<uint> expiredKeys = new List<uint>();
                foreach (KeyValuePair<uint, PidCacheEntry> kv in _pidCache)
                {
                    if ((now - kv.Value.CachedAtUtc).TotalSeconds >= 30)
                        expiredKeys.Add(kv.Key);
                }
                foreach (uint k in expiredKeys) _pidCache.Remove(k);
                if (_pidCache.Count > 512) _pidCache.Clear();
            }

            string exePath = NativeMethods.GetProcessPathByPid(pid);
            string procName = !string.IsNullOrEmpty(exePath) ? Path.GetFileName(exePath) : "";
            bool elevated = !string.IsNullOrEmpty(procName) && NativeMethods.IsProcessElevatedByPid(pid);

            PidCacheEntry entry = new PidCacheEntry
            {
                ExecutablePath = exePath,
                ProcessName = procName,
                IsElevated = elevated,
                CachedAtUtc = now
            };
            _pidCache[pid] = entry;
            return entry;
        }

        public void SweepVisibleWindows()
        {
            if (IsPickerActive) return;
            if (!AppConfig.Current.AutoBlockPopups && !AppConfig.Current.RecordTransientWindows)
                return;

            try
            {
                NativeMethods.EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
                {
                    InspectAndProcessSingleWindow(hWnd);
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
        }

        private void InspectAndProcessSingleWindow(IntPtr hWnd)
        {
            if (!NativeMethods.IsWindow(hWnd) || !NativeMethods.IsWindowVisible(hWnd))
                return;
            if (NativeMethods.IsIconic(hWnd))
                return;

            long style = NativeMethods.GetWindowLongValue(hWnd, NativeMethods.GWL_STYLE);
            if ((style & NativeMethods.WS_CHILD) != 0)
                return;

            if (NativeMethods.IsWindowCloaked(hWnd))
                return;

            NativeMethods.RECT rect = NativeMethods.GetAccurateWindowRect(hWnd);
            if (rect.Width < 80 || rect.Height < 50)
                return;

            uint pid;
            NativeMethods.GetWindowThreadProcessId(hWnd, out pid);
            if (pid == 0 || pid == _selfPid)
                return;

            string className = NativeMethods.GetWindowClass(hWnd);
            if (ProtectedClasses.Contains(className) || className.IndexOf("Shadow", StringComparison.OrdinalIgnoreCase) >= 0)
                return;

            PidCacheEntry pInfo = GetCachedProcessInfo(pid);
            string exePath = pInfo.ExecutablePath;
            string procName = pInfo.ProcessName;
            if (ProtectedProcesses.Contains(procName))
                return;

            string title = NativeMethods.GetWindowTitle(hWnd);
            PopupScreenRegion region = ClassifyWindowRegion(rect);

            InspectedWindowInfo info = new InspectedWindowInfo
            {
                Hwnd = hWnd,
                ProcessId = pid,
                ProcessName = procName,
                ExecutablePath = exePath,
                Title = title,
                ClassName = className,
                Left = rect.Left,
                Top = rect.Top,
                Width = rect.Width,
                Height = rect.Height,
                Region = region,
                IsProtected = false,
                IsElevated = pInfo.IsElevated
            };

            long handleKey = hWnd.ToInt64();

            // 1. 规则匹配拦截
            if (AppConfig.Current.AutoBlockPopups)
            {
                DateTime lastBlockedTime;
                if (_recentlyBlockedHandles.TryGetValue(handleKey, out lastBlockedTime))
                {
                    if ((DateTime.UtcNow - lastBlockedTime).TotalSeconds < 2.5)
                        return;
                }

                PopupRule matched = MatchRule(info);
                if (matched != null)
                {
                    _recentlyBlockedHandles[handleKey] = DateTime.UtcNow;
                    ExecuteIntercept(hWnd, info, matched);
                    return;
                }

                // 2. 全屏/游戏免打扰防抢焦点：处于全屏 D3D 游戏或演示时，自动静默隐藏非前景进程的置顶小弹窗并还原焦点
                if (AppConfig.Current.GameModeSuppressPopups &&
                    pid != _lastLegitForegroundPid &&
                    IsFullscreenOrGameModeActive() &&
                    LooksLikePopupCandidate(hWnd, style, info))
                {
                    _recentlyBlockedHandles[handleKey] = DateTime.UtcNow;
                    SuppressFullscreenIntruder(hWnd, info);
                    return;
                }
            }

            // 3. 疑似一闪而过的小弹窗快照记录（窗口记录功能）
            if (AppConfig.Current.RecordTransientWindows)
            {
                if (!_recordedWindowHandles.Contains(handleKey))
                {
                    if (LooksLikePopupCandidate(hWnd, style, info))
                    {
                        _recordedWindowHandles.Add(handleKey);
                        RecordTransientPopup(info);
                    }
                }
            }
        }

        private void SuppressFullscreenIntruder(IntPtr hWnd, InspectedWindowInfo info)
        {
            if (!PrivilegeHelper.IsAdministrator() && info.IsElevated) return;

            NativeMethods.ShowWindow(hWnd, NativeMethods.SW_HIDE);
            NativeMethods.MoveWindow(hWnd, -32000, -32000, info.Width, info.Height, false);
            RestoreLegitFocusIfStolen(hWnd);

            if (!_recordedWindowHandles.Contains(hWnd.ToInt64()))
            {
                _recordedWindowHandles.Add(hWnd.ToInt64());
                RecordTransientPopup(info);
            }
        }

        private void RestoreLegitFocusIfStolen(IntPtr blockedHwnd)
        {
            try
            {
                IntPtr curFg = NativeMethods.GetForegroundWindow();
                if ((curFg == blockedHwnd || curFg == IntPtr.Zero) &&
                    _lastLegitForegroundHwnd != IntPtr.Zero &&
                    _lastLegitForegroundHwnd != blockedHwnd &&
                    NativeMethods.IsWindow(_lastLegitForegroundHwnd) &&
                    NativeMethods.IsWindowVisible(_lastLegitForegroundHwnd))
                {
                    NativeMethods.SetForegroundWindow(_lastLegitForegroundHwnd);
                }
            }
            catch { }
        }

        private PopupRule MatchRule(InspectedWindowInfo info)
        {
            foreach (PopupRule r in Rules)
            {
                if (!r.IsEnabled) continue;

                if (!string.IsNullOrWhiteSpace(r.ProcessName) && r.ProcessName != "*")
                {
                    if (!string.Equals(r.ProcessName, info.ProcessName, StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                if (!string.IsNullOrWhiteSpace(r.ClassName))
                {
                    if (info.ClassName == null ||
                        info.ClassName.IndexOf(r.ClassName, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                }

                if (!string.IsNullOrWhiteSpace(r.TitleKeyword))
                {
                    if (string.IsNullOrWhiteSpace(info.Title) ||
                        info.Title.IndexOf(r.TitleKeyword, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                }

                if (r.Region != PopupScreenRegion.Any && r.Region != info.Region)
                    continue;

                if (r.MaxWidth > 0 && info.Width > r.MaxWidth)
                    continue;

                if (r.MaxHeight > 0 && info.Height > r.MaxHeight)
                    continue;

                if (string.IsNullOrWhiteSpace(r.ProcessName) &&
                    string.IsNullOrWhiteSpace(r.ClassName) &&
                    string.IsNullOrWhiteSpace(r.TitleKeyword))
                    continue;

                return r;
            }
            return null;
        }

        public bool ExecuteIntercept(IntPtr hWnd, InspectedWindowInfo info, PopupRule rule)
        {
            // UIPI 权限隔离感知：普通权限无法操作管理员进程窗口，避免假拦截+1
            bool isSelfAdmin = PrivilegeHelper.IsAdministrator();
            if (!isSelfAdmin && info.IsElevated)
            {
                NotifyUipiNeededThrottled(rule, info);
                return false;
            }

            // 先抓拍弹窗快照，再执行拦截梯队
            string snapPath = CaptureWindowSnapshot(hWnd, info.Left, info.Top, info.Width, info.Height);
            if (!string.IsNullOrEmpty(snapPath) && string.IsNullOrEmpty(rule.SnapshotPath))
                rule.SnapshotPath = snapPath;

            bool intercepted = false;
            long hKey = hWnd.ToInt64();
            int prevAttempts = 0;
            _handleEscalationCounts.TryGetValue(hKey, out prevAttempts);

            if (rule.Action == PopupBlockAction.IfeoBlock)
            {
                string ifeoMsg;
                if (isSelfAdmin && !string.IsNullOrWhiteSpace(rule.ProcessName))
                    ApplyIfeoBlock(rule.ProcessName, true, out ifeoMsg);

                // 同时结束/关闭当前已弹出的实例
                intercepted = TryKillIfSafe(info.ProcessId, info.ProcessName) ||
                              TryCloseOrHideWindowEscalated(hWnd, info, prevAttempts);
            }
            else if (rule.Action == PopupBlockAction.TerminateProcess)
            {
                intercepted = TryKillIfSafe(info.ProcessId, info.ProcessName);
                if (!intercepted)
                    intercepted = TryCloseOrHideWindowEscalated(hWnd, info, prevAttempts);
            }
            else if (rule.Action == PopupBlockAction.HideWindow)
            {
                NativeMethods.ShowWindow(hWnd, NativeMethods.SW_HIDE);
                NativeMethods.MoveWindow(hWnd, -32000, -32000, info.Width, info.Height, false);
                intercepted = true;
            }
            else
            {
                intercepted = TryCloseOrHideWindowEscalated(hWnd, info, prevAttempts);
            }

            if (!intercepted)
            {
                int err = Marshal.GetLastWin32Error();
                if (!isSelfAdmin && err == NativeMethods.ERROR_ACCESS_DENIED)
                {
                    NotifyUipiNeededThrottled(rule, info);
                }
                return false;
            }

            _handleEscalationCounts[hKey] = prevAttempts + 1;
            if (_handleEscalationCounts.Count > 256) _handleEscalationCounts.Clear();

            RestoreLegitFocusIfStolen(hWnd);

            rule.BlockCount++;
            rule.LastTriggerText = DateTime.Now.ToString("MM-dd HH:mm");
            TotalBlockedCount++;

            PopupWindowRecord rec = new PopupWindowRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                TimestampTicks = DateTime.Now.Ticks,
                TimeText = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ProcessName = info.ProcessName,
                ExecutablePath = info.ExecutablePath,
                WindowTitle = info.Title,
                ClassName = info.ClassName,
                Width = info.Width,
                Height = info.Height,
                Region = info.Region,
                SnapshotPath = snapPath,
                WasBlocked = true,
                MatchedRuleName = rule.Name
            };

            WindowRecords.Insert(0, rec);
            TrimRecordsList();
            ScheduleDebouncedSave(true, true, true);

            if (OnPopupBlocked != null) OnPopupBlocked(rule, rec);
            return true;
        }

        private bool TryCloseOrHideWindowEscalated(IntPtr hWnd, InspectedWindowInfo info, int prevAttempts)
        {
            // 第 1 阶：温和 WM_CLOSE
            bool posted = NativeMethods.PostMessage(hWnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            if (!posted && Marshal.GetLastWin32Error() == NativeMethods.ERROR_ACCESS_DENIED)
                return false;

            // 第 2 阶：同步发送 SC_CLOSE（带 120ms 防卡死超时，应对忽略 WM_CLOSE 的框架弹窗）
            IntPtr dummy;
            NativeMethods.SendMessageTimeout(
                hWnd, NativeMethods.WM_SYSCOMMAND, new IntPtr(NativeMethods.SC_CLOSE), IntPtr.Zero,
                NativeMethods.SMTO_ABORTIFHUNG, 120, out dummy);

            // 第 3 阶：若同一顽固窗口句柄此前关不掉并复活，升级为彻底隐藏 + 移出屏幕外
            if (prevAttempts >= 1 && NativeMethods.IsWindow(hWnd) && NativeMethods.IsWindowVisible(hWnd))
            {
                NativeMethods.ShowWindow(hWnd, NativeMethods.SW_HIDE);
                NativeMethods.MoveWindow(hWnd, -32000, -32000, info.Width, info.Height, false);
            }

            return true;
        }

        private bool TryKillIfSafe(uint pid, string procName)
        {
            if (pid == 0 || pid == _selfPid || string.IsNullOrWhiteSpace(procName))
                return false;
            if (IsKillOrIfeoForbidden(procName))
                return false;

            try
            {
                Process p = Process.GetProcessById((int)pid);
                if (p != null && !p.HasExited)
                {
                    p.Kill();
                    return true;
                }
            }
            catch { }
            return false;
        }

        private void NotifyUipiNeededThrottled(PopupRule rule, InspectedWindowInfo info)
        {
            string key = info.ProcessName ?? rule.ProcessName ?? "unknown";
            DateTime lastWarn;
            if (_uipiWarnedProcs.TryGetValue(key, out lastWarn) && (DateTime.UtcNow - lastWarn).TotalMinutes < 5)
                return;
            _uipiWarnedProcs[key] = DateTime.UtcNow;
            if (OnUipiElevationNeeded != null) OnUipiElevationNeeded(rule, info);
        }

        // ================= P2: IFEO 源头零闪烁禁启 =================

        public static bool IsKillOrIfeoForbidden(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return true;
            string name = Path.GetFileName(processName.Trim());
            return ProtectedProcesses.Contains(name) || KillAndIfeoDeniedProcesses.Contains(name);
        }

        public static bool ApplyIfeoBlock(string processName, bool enable, out string message)
        {
            message = string.Empty;
            if (string.IsNullOrWhiteSpace(processName) || processName == "*")
            {
                message = "源头禁启 (IFEO) 必须指定具体独立的广告进程名（如 SohuNews.exe）。";
                return false;
            }

            string exeName = Path.GetFileName(processName.Trim());
            if (!exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                message = "源头禁启目标必须为 .exe 可执行文件名。";
                return false;
            }

            if (enable && IsKillOrIfeoForbidden(exeName))
            {
                message = string.Format("安全保护：禁止对系统核心或常用主程序 [{0}] 启用 IFEO 源头禁启（建议使用关闭窗口或仅隐藏模式）。", exeName);
                return false;
            }

            if (!PrivilegeHelper.IsAdministrator())
            {
                message = "启用或解除 IFEO 源头禁启需要管理员权限，请先点击右上角「提权模式」。";
                return false;
            }

            string subKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\" + exeName;
            try
            {
                if (enable)
                {
                    using (RegistryKey key = Registry.LocalMachine.CreateSubKey(subKey))
                    {
                        if (key != null)
                        {
                            // systray.exe 为 Windows 自带 0ms 静默空桩，彻底无黑框无闪烁退出
                            key.SetValue("Debugger", "systray.exe", RegistryValueKind.String);
                            message = string.Format("已对 [{0}] 启用 IFEO 源头禁启（今后启动瞬间零闪烁拦截）", exeName);
                            return true;
                        }
                    }
                }
                else
                {
                    using (RegistryKey key = Registry.LocalMachine.OpenSubKey(subKey, true))
                    {
                        if (key != null)
                        {
                            string cur = Convert.ToString(key.GetValue("Debugger") ?? "");
                            if (cur.IndexOf("systray.exe", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                key.DeleteValue("Debugger", false);
                            }
                            if (key.ValueCount == 0 && key.SubKeyCount == 0)
                            {
                                Registry.LocalMachine.DeleteSubKey(subKey, false);
                            }
                        }
                    }
                    message = string.Format("已解除 [{0}] 的 IFEO 源头禁启", exeName);
                    return true;
                }
            }
            catch (Exception ex)
            {
                message = "配置 IFEO 失败：" + ex.Message;
                return false;
            }

            message = "无法访问 IFEO 注册表项";
            return false;
        }

        public bool SyncRuleIfeoState(PopupRule rule, out string message)
        {
            message = string.Empty;
            if (rule == null || string.IsNullOrWhiteSpace(rule.ProcessName)) return true;
            if (rule.Action == PopupBlockAction.IfeoBlock)
            {
                return ApplyIfeoBlock(rule.ProcessName, rule.IsEnabled, out message);
            }
            // 若用户从 IFEO 改回其他模式，尝试清理可能残留的 IFEO
            if (PrivilegeHelper.IsAdministrator())
            {
                string ignoreMsg;
                ApplyIfeoBlock(rule.ProcessName, false, out ignoreMsg);
            }
            return true;
        }

        // ================= ③ 规则库活水化：导入 / 导出 / 社区规则在线更新 =================

        public bool ExportRulesToFile(string filePath, out string message)
        {
            try
            {
                CommunityRulePackDto pack = new CommunityRulePackDto
                {
                    version = DateTime.Now.ToString("yyyy.MM.dd"),
                    rules = Rules
                };
                JavaScriptSerializer ser = new JavaScriptSerializer();
                ser.MaxJsonLength = 32 * 1024 * 1024;
                File.WriteAllText(filePath, ser.Serialize(pack), Encoding.UTF8);
                message = string.Format("已导出 {0} 条弹窗拦截规则至：{1}", Rules.Count, filePath);
                return true;
            }
            catch (Exception ex)
            {
                message = "导出规则失败：" + ex.Message;
                return false;
            }
        }

        public bool ImportRulesFromFile(string filePath, out int added, out int updated, out string message)
        {
            added = 0;
            updated = 0;
            try
            {
                string json = File.ReadAllText(filePath, Encoding.UTF8);
                return MergeRulesFromJson(json, "导入规则", out added, out updated, out message);
            }
            catch (Exception ex)
            {
                message = "读取规则文件失败：" + ex.Message;
                return false;
            }
        }

        public bool DownloadAndMergeCommunityRules(string url, out int added, out int updated, out string message)
        {
            added = 0;
            updated = 0;
            if (string.IsNullOrWhiteSpace(url))
            {
                message = "社区规则订阅地址不能为空。";
                return false;
            }

            try
            {
                // .NET Framework 4.8 默认启用 TLS 1.2 访问 GitHub
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls12;
                using (WebClient wc = new WebClient())
                {
                    wc.Encoding = Encoding.UTF8;
                    wc.Headers.Add("User-Agent", "CleanGuard-RuleUpdater/2.0");
                    string json = wc.DownloadString(url.Trim());
                    return MergeRulesFromJson(json, "社区规则", out added, out updated, out message);
                }
            }
            catch (Exception ex)
            {
                message = "拉取社区规则失败（请检查网络连接或代理设置）：" + ex.Message;
                return false;
            }
        }

        private bool MergeRulesFromJson(string json, string defaultGroup, out int added, out int updated, out string message)
        {
            added = 0;
            updated = 0;
            if (string.IsNullOrWhiteSpace(json))
            {
                message = "规则内容为空。";
                return false;
            }

            List<PopupRule> incoming = null;
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = 32 * 1024 * 1024;

            try
            {
                string trimmed = json.TrimStart();
                if (trimmed.StartsWith("["))
                {
                    incoming = ser.Deserialize<List<PopupRule>>(trimmed);
                }
                else
                {
                    CommunityRulePackDto pack = ser.Deserialize<CommunityRulePackDto>(trimmed);
                    if (pack != null) incoming = pack.rules;
                }
            }
            catch (Exception ex)
            {
                message = "规则 JSON 格式无效：" + ex.Message;
                return false;
            }

            if (incoming == null || incoming.Count == 0)
            {
                message = "未解析到任何有效弹窗规则。";
                return false;
            }

            foreach (PopupRule inc in incoming)
            {
                if (inc == null) continue;
                if (string.IsNullOrWhiteSpace(inc.ProcessName) &&
                    string.IsNullOrWhiteSpace(inc.ClassName) &&
                    string.IsNullOrWhiteSpace(inc.TitleKeyword))
                    continue;

                // 安全兜底：在线规则不允许自动带上高危 IFEO 模式
                if (defaultGroup == "社区规则" && inc.Action == PopupBlockAction.IfeoBlock)
                    inc.Action = PopupBlockAction.CloseWindow;

                PopupRule existing = Rules.FirstOrDefault(r =>
                    string.Equals(r.ProcessName ?? "", inc.ProcessName ?? "", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(r.ClassName ?? "", inc.ClassName ?? "", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(r.TitleKeyword ?? "", inc.TitleKeyword ?? "", StringComparison.OrdinalIgnoreCase));

                if (existing == null)
                {
                    if (string.IsNullOrWhiteSpace(inc.Id)) inc.Id = Guid.NewGuid().ToString("N");
                    if (string.IsNullOrWhiteSpace(inc.GroupName)) inc.GroupName = defaultGroup;
                    if (string.IsNullOrWhiteSpace(inc.Name)) inc.Name = (inc.ProcessName ?? "弹窗") + "拦截规则";
                    inc.BlockCount = 0;
                    Rules.Add(inc);
                    added++;
                }
                else if (existing.IsBuiltIn && !string.IsNullOrWhiteSpace(inc.Name) && existing.Name != inc.Name)
                {
                    existing.Name = inc.Name;
                    if (inc.MaxWidth > 0) existing.MaxWidth = inc.MaxWidth;
                    if (inc.MaxHeight > 0) existing.MaxHeight = inc.MaxHeight;
                    updated++;
                }
            }

            if (added > 0 || updated > 0)
                SaveRulesNow();

            message = string.Format("规则合并完成：新增 {0} 条，更新 {1} 条（当前共 {2} 条规则）", added, updated, Rules.Count);
            return true;
        }

        private bool LooksLikePopupCandidate(IntPtr hWnd, long style, InspectedWindowInfo info)
        {
            if (NativeMethods.IsZoomed(hWnd)) return false;

            if (info.Width > 780 || info.Height > 620)
                return false;

            long exStyle = NativeMethods.GetWindowLongValue(hWnd, NativeMethods.GWL_EXSTYLE);
            bool isTopmost = (exStyle & NativeMethods.WS_EX_TOPMOST) != 0;
            bool isToolWin = (exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0;
            bool isPopupStyle = (style & NativeMethods.WS_POPUP) != 0;

            if (info.Region == PopupScreenRegion.RightBottom || info.Region == PopupScreenRegion.RightTop)
                return true;

            if ((isTopmost || isToolWin) && isPopupStyle && info.Width <= 650 && info.Height <= 520)
                return true;

            return false;
        }

        private void RecordTransientPopup(InspectedWindowInfo info)
        {
            string snap = CaptureWindowSnapshot(info.Hwnd, info.Left, info.Top, info.Width, info.Height);
            PopupWindowRecord rec = new PopupWindowRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                TimestampTicks = DateTime.Now.Ticks,
                TimeText = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ProcessName = info.ProcessName,
                ExecutablePath = info.ExecutablePath,
                WindowTitle = info.Title,
                ClassName = info.ClassName,
                Width = info.Width,
                Height = info.Height,
                Region = info.Region,
                SnapshotPath = snap,
                WasBlocked = false,
                MatchedRuleName = ""
            };

            WindowRecords.Insert(0, rec);
            TrimRecordsList();
            ScheduleDebouncedSave(false, true, false);

            if (OnWindowRecorded != null) OnWindowRecorded(rec);
        }

        public InspectedWindowInfo FindWindowAtScreenPoint(NativeMethods.POINT pt, IntPtr ignoreOverlayHwnd, IntPtr ignoreMainHwnd)
        {
            InspectedWindowInfo found = null;

            NativeMethods.EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (hWnd == ignoreOverlayHwnd || hWnd == ignoreMainHwnd)
                    return true;
                if (!NativeMethods.IsWindowVisible(hWnd) || NativeMethods.IsIconic(hWnd))
                    return true;
                if (NativeMethods.IsWindowCloaked(hWnd))
                    return true;

                long exStyle = NativeMethods.GetWindowLongValue(hWnd, NativeMethods.GWL_EXSTYLE);
                if ((exStyle & NativeMethods.WS_EX_TRANSPARENT) != 0)
                    return true;

                string cls = NativeMethods.GetWindowClass(hWnd);
                if (cls.IndexOf("SysShadow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    cls.IndexOf("Shadow", StringComparison.OrdinalIgnoreCase) == 0)
                    return true;

                NativeMethods.RECT r = NativeMethods.GetAccurateWindowRect(hWnd);
                if (r.Width <= 10 || r.Height <= 10)
                    return true;

                if (pt.X >= r.Left && pt.X <= r.Right && pt.Y >= r.Top && pt.Y <= r.Bottom)
                {
                    uint pid;
                    NativeMethods.GetWindowThreadProcessId(hWnd, out pid);
                    PidCacheEntry pInfo = GetCachedProcessInfo(pid);
                    string procName = !string.IsNullOrEmpty(pInfo.ProcessName) ? pInfo.ProcessName : ("PID:" + pid);

                    bool isProtected = (pid == _selfPid) ||
                                       ProtectedProcesses.Contains(procName) ||
                                       ProtectedClasses.Contains(cls);

                    found = new InspectedWindowInfo
                    {
                        Hwnd = hWnd,
                        ProcessId = pid,
                        ProcessName = procName,
                        ExecutablePath = pInfo.ExecutablePath,
                        Title = NativeMethods.GetWindowTitle(hWnd),
                        ClassName = cls,
                        Left = r.Left,
                        Top = r.Top,
                        Width = r.Width,
                        Height = r.Height,
                        Region = ClassifyWindowRegion(r),
                        IsProtected = isProtected,
                        IsElevated = pInfo.IsElevated
                    };
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            return found;
        }

        public static string CaptureWindowSnapshot(IntPtr hWnd, int left, int top, int width, int height)
        {
            if (width <= 10 || height <= 10) return string.Empty;
            int capW = Math.Min(width, 1200);
            int capH = Math.Min(height, 900);

            try
            {
                AppConfig.EnsureDirectories();
                string fileName = string.Format("snap_{0:yyyyMMdd_HHmmss_fff}.jpg", DateTime.Now);
                string fullPath = Path.Combine(AppConfig.SnapDir, fileName);

                using (Bitmap bmp = new Bitmap(capW, capH, PixelFormat.Format24bppRgb))
                {
                    bool printed = false;
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.FromArgb(245, 245, 245));
                        if (hWnd != IntPtr.Zero && NativeMethods.IsWindow(hWnd))
                        {
                            IntPtr hdc = g.GetHdc();
                            try
                            {
                                printed = NativeMethods.PrintWindow(hWnd, hdc, NativeMethods.PW_RENDERFULLCONTENT);
                            }
                            finally
                            {
                                g.ReleaseHdc(hdc);
                            }
                        }

                        if (!printed)
                        {
                            g.CopyFromScreen(left, top, 0, 0, new Size(capW, capH), CopyPixelOperation.SourceCopy);
                        }
                    }

                    bmp.Save(fullPath, ImageFormat.Jpeg);
                    return fullPath;
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        public static PopupScreenRegion ClassifyWindowRegion(NativeMethods.RECT r)
        {
            Rectangle screen = Screen.FromPoint(new Point(r.Left + r.Width / 2, r.Top + r.Height / 2)).WorkingArea;
            if (r.Width >= screen.Width - 20 && r.Height >= screen.Height - 20)
                return PopupScreenRegion.FullScreen;

            int cx = r.Left + r.Width / 2;
            int cy = r.Top + r.Height / 2;

            bool nearRight = (r.Right >= screen.Right - 90) || (cx > screen.Left + screen.Width * 2 / 3);
            bool nearLeft = (r.Left <= screen.Left + 90) || (cx < screen.Left + screen.Width / 3);
            bool nearBottom = (r.Bottom >= screen.Bottom - 110) || (cy > screen.Top + screen.Height * 2 / 3);
            bool nearTop = (r.Top <= screen.Top + 90) || (cy < screen.Top + screen.Height / 3);

            if (nearRight && nearBottom) return PopupScreenRegion.RightBottom;
            if (nearRight && nearTop) return PopupScreenRegion.RightTop;
            if (nearLeft && nearBottom) return PopupScreenRegion.LeftBottom;
            if (nearLeft && nearTop) return PopupScreenRegion.LeftTop;

            return PopupScreenRegion.Center;
        }

        public void AddOrUpdateRule(PopupRule rule)
        {
            PopupRule existing = Rules.FirstOrDefault(x => x.Id == rule.Id);
            if (existing == null)
            {
                Rules.Insert(0, rule);
            }
            SaveRulesNow();
        }

        public void DeleteRule(PopupRule rule)
        {
            if (rule == null) return;
            if (rule.Action == PopupBlockAction.IfeoBlock && PrivilegeHelper.IsAdministrator())
            {
                string ignore;
                ApplyIfeoBlock(rule.ProcessName, false, out ignore);
            }
            Rules.Remove(rule);
            SaveRulesNow();
        }

        public int CleanInvalidCustomRules()
        {
            int removed = Rules.RemoveAll(r =>
                !r.IsBuiltIn &&
                !string.IsNullOrWhiteSpace(r.ExecutablePath) &&
                r.ExecutablePath.Length > 3 &&
                !File.Exists(r.ExecutablePath));
            if (removed > 0) SaveRulesNow();
            return removed;
        }

        public void ClearAllWindowRecords()
        {
            foreach (PopupWindowRecord rec in WindowRecords)
            {
                TryDeleteSnapshotFile(rec.SnapshotPath);
            }
            WindowRecords.Clear();
            _recordedWindowHandles.Clear();
            SaveRecordsNow();
        }

        public void DeleteWindowRecord(PopupWindowRecord rec)
        {
            if (rec == null) return;
            TryDeleteSnapshotFile(rec.SnapshotPath);
            WindowRecords.Remove(rec);
            SaveRecordsNow();
        }

        private void CleanupOldRecords()
        {
            int days = Math.Max(1, AppConfig.Current.WindowRecordKeepDays);
            DateTime cutoff = DateTime.Now.AddDays(-days);
            List<PopupWindowRecord> expired = WindowRecords
                .Where(r => new DateTime(r.TimestampTicks) < cutoff)
                .ToList();

            foreach (PopupWindowRecord r in expired)
            {
                TryDeleteSnapshotFile(r.SnapshotPath);
                WindowRecords.Remove(r);
            }
            if (expired.Count > 0) SaveRecordsNow();
        }

        private void TrimRecordsList()
        {
            while (WindowRecords.Count > 250)
            {
                PopupWindowRecord last = WindowRecords[WindowRecords.Count - 1];
                TryDeleteSnapshotFile(last.SnapshotPath);
                WindowRecords.RemoveAt(WindowRecords.Count - 1);
            }
        }

        private void TryDeleteSnapshotFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (Rules.Any(r => string.Equals(r.SnapshotPath, path, StringComparison.OrdinalIgnoreCase)))
                return;
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }

        private class PopupStatsDto
        {
            public int TotalBlockedCount { get; set; }
        }

        private void LoadData()
        {
            Rules = AppConfig.LoadJson<List<PopupRule>>(_rulesPath);
            if (Rules == null || Rules.Count == 0)
            {
                Rules = BuildDefaultHuorongStyleRules();
                SaveRulesNow();
            }

            WindowRecords = AppConfig.LoadJson<List<PopupWindowRecord>>(_recordsPath) ?? new List<PopupWindowRecord>();
            PopupStatsDto stats = AppConfig.LoadJson<PopupStatsDto>(_statsPath);
            TotalBlockedCount = stats != null ? stats.TotalBlockedCount : Rules.Sum(r => r.BlockCount);
        }

        private void ScheduleDebouncedSave(bool rules, bool records, bool stats)
        {
            if (rules) _rulesDirty = true;
            if (records) _recordsDirty = true;
            if (stats) _statsDirty = true;

            if (_saveDebounceTimer != null)
            {
                _saveDebounceTimer.Stop();
                _saveDebounceTimer.Start();
            }
            else
            {
                FlushPendingSaves();
            }
        }

        public void FlushPendingSaves()
        {
            if (_rulesDirty)
            {
                _rulesDirty = false;
                AppConfig.SaveJson(_rulesPath, Rules);
            }
            if (_recordsDirty)
            {
                _recordsDirty = false;
                AppConfig.SaveJson(_recordsPath, WindowRecords);
            }
            if (_statsDirty)
            {
                _statsDirty = false;
                AppConfig.SaveJson(_statsPath, new PopupStatsDto { TotalBlockedCount = TotalBlockedCount });
            }
        }

        public void SaveRules()
        {
            SaveRulesNow();
        }

        private void SaveRulesNow()
        {
            _rulesDirty = false;
            AppConfig.SaveJson(_rulesPath, Rules);
        }

        public void SaveRecords()
        {
            SaveRecordsNow();
        }

        private void SaveRecordsNow()
        {
            _recordsDirty = false;
            AppConfig.SaveJson(_recordsPath, WindowRecords);
        }

        public void SaveAll()
        {
            _rulesDirty = true;
            _recordsDirty = true;
            _statsDirty = true;
            FlushPendingSaves();
        }

        private static List<PopupRule> BuildDefaultHuorongStyleRules()
        {
            List<PopupRule> list = new List<PopupRule>();

            list.Add(CreateBuiltIn("WPS 热点及广告资讯弹窗", "wpscenter.exe", "", "", PopupScreenRegion.RightBottom, 680, 520));
            list.Add(CreateBuiltIn("WPS 迷你推荐弹窗", "wps.exe", "", "WPS热点", PopupScreenRegion.Any, 800, 620));
            list.Add(CreateBuiltIn("WPS 稻壳特权促销弹窗", "ksolaunch.exe", "", "特权", PopupScreenRegion.RightBottom, 650, 500));
            list.Add(CreateBuiltIn("腾讯网迷你资讯弹窗", "QQMiniDL.exe", "", "", PopupScreenRegion.Any, 850, 650));
            list.Add(CreateBuiltIn("腾讯迷你版今日热点", "QQ.exe", "TXGuiFoundation", "腾讯网迷你版", PopupScreenRegion.Any, 850, 650));
            list.Add(CreateBuiltIn("搜狗输入法资讯广告弹窗", "SohuNews.exe", "", "", PopupScreenRegion.Any, 850, 650));
            list.Add(CreateBuiltIn("搜狗输入法右下角推荐弹窗", "SGTool.exe", "", "今日推荐", PopupScreenRegion.RightBottom, 600, 480));
            list.Add(CreateBuiltIn("鲁大师迷你资讯与广告窗", "LdsLite.exe", "", "迷你", PopupScreenRegion.Any, 820, 620));
            list.Add(CreateBuiltIn("鲁大师右下角勋章/热点弹窗", "ComputerZ_CN.exe", "", "", PopupScreenRegion.RightBottom, 560, 420));
            list.Add(CreateBuiltIn("2345 迷你资讯页弹窗", "2345MiniPage.exe", "", "", PopupScreenRegion.Any, 850, 650));
            list.Add(CreateBuiltIn("好压 (2345) 今日热点弹窗", "HaoZipMiniPage.exe", "", "", PopupScreenRegion.Any, 850, 650));
            list.Add(CreateBuiltIn("驱动精灵资讯推荐弹窗", "dgmini.exe", "", "", PopupScreenRegion.Any, 850, 650));
            list.Add(CreateBuiltIn("驱动人生右下角促销弹窗", "DriveTheLife.exe", "", "推荐", PopupScreenRegion.RightBottom, 600, 460));
            list.Add(CreateBuiltIn("迅雷精选资讯右下弹窗", "Thunder.exe", "", "精选", PopupScreenRegion.RightBottom, 600, 460));
            list.Add(CreateBuiltIn("百度网盘右下角促销浮窗", "BaiduNetdisk.exe", "", "特惠", PopupScreenRegion.RightBottom, 560, 450));
            list.Add(CreateBuiltIn("爱奇艺桌面今日推荐弹窗", "QyClient.exe", "", "今日推荐", PopupScreenRegion.RightBottom, 640, 480));
            list.Add(CreateBuiltIn("优酷客户端热点推荐弹窗", "YoukuDesktop.exe", "", "推荐", PopupScreenRegion.RightBottom, 640, 480));
            list.Add(CreateBuiltIn("酷狗音乐右下角推荐弹窗", "KuGou.exe", "", "今日推荐", PopupScreenRegion.RightBottom, 580, 450));
            list.Add(CreateBuiltIn("QQ音乐右下角精选弹窗", "QQMusic.exe", "", "精选推荐", PopupScreenRegion.RightBottom, 580, 450));
            list.Add(CreateBuiltIn("暴风影音迷你资讯弹窗", "StormPop.exe", "", "", PopupScreenRegion.Any, 850, 650));

            return list;
        }

        private static PopupRule CreateBuiltIn(
            string name, string proc, string cls, string titleKw,
            PopupScreenRegion region, int maxW, int maxH)
        {
            return new PopupRule
            {
                Name = name,
                GroupName = "内置规则",
                ProcessName = proc,
                ClassName = cls,
                TitleKeyword = titleKw,
                Region = region,
                MaxWidth = maxW,
                MaxHeight = maxH,
                Action = PopupBlockAction.CloseWindow,
                IsBuiltIn = true,
                IsEnabled = true
            };
        }

        public void Dispose()
        {
            if (_sweepTimer != null)
            {
                _sweepTimer.Stop();
                _sweepTimer = null;
            }
            if (_saveDebounceTimer != null)
            {
                _saveDebounceTimer.Stop();
                _saveDebounceTimer = null;
            }
            FlushPendingSaves();

            UnhookSafe(ref _winEventHookShow);
            UnhookSafe(ref _winEventHookLocation);
            UnhookSafe(ref _winEventHookName);
            UnhookSafe(ref _winEventHookForeground);
        }

        private static void UnhookSafe(ref IntPtr hook)
        {
            if (hook != IntPtr.Zero)
            {
                NativeMethods.UnhookWinEvent(hook);
                hook = IntPtr.Zero;
            }
        }
    }
}

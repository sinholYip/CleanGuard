using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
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

        public const string BuiltInRulesVersion = "2026.12.21.v2";

        private readonly string _rulesPath;
        private readonly string _recordsPath;
        private readonly string _statsPath;
        private readonly uint _selfPid;
        private readonly Dictionary<string, Regex> _patternRegexCache = new Dictionary<string, Regex>(StringComparer.Ordinal);

        private IntPtr _winEventHookShow;
        private IntPtr _winEventHookLocation;
        private IntPtr _winEventHookName;
        private IntPtr _winEventHookForeground;
        private NativeMethods.WinEventDelegate _winEventDelegate;
        private System.Threading.Timer _sweepTimer;
        private DispatcherTimer _saveDebounceTimer;
        private readonly object _inspectLock = new object();
        private readonly ConcurrentQueue<IntPtr> _pendingHwndQueue = new ConcurrentQueue<IntPtr>();
        private readonly ConcurrentDictionary<long, byte> _pendingHwndSet = new ConcurrentDictionary<long, byte>();
        private readonly AutoResetEvent _workerSignal = new AutoResetEvent(false);
        private Thread _workerThread;
        private volatile bool _disposed;
        private int _sweepingFlag;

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
            "CleanGuard.exe", "DAFT CLEAN.exe"
        };

        // 禁止对系统/浏览器/IDE/通讯主程序启用强杀或 IFEO 源头禁启，防止误操作导致无法使用常用软件
        private static readonly HashSet<string> KillAndIfeoDeniedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "explorer.exe", "dwm.exe", "svchost.exe", "csrss.exe", "winlogon.exe", "lsass.exe",
            "services.exe", "smss.exe", "wininit.exe", "cmd.exe", "powershell.exe", "pwsh.exe",
            "conhost.exe", "Taskmgr.exe", "regedit.exe", "mmc.exe", "msiexec.exe", "rundll32.exe",
            "systray.exe", "CleanGuard.exe", "DAFT CLEAN.exe", "chrome.exe", "msedge.exe", "firefox.exe",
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

            // 2. 启动后台独立巡检线程（彻底脱离 WPF UI 线程，避免 PrintWindow / 外部卡死窗口导致主界面未响应）
            _workerThread = new Thread(WorkerLoop);
            _workerThread.IsBackground = true;
            _workerThread.Name = "DAFT_CLEAN_PopupWorker";
            _workerThread.Start();

            // 3. 低耗后台兜底巡检（每 2.0 秒在后台线程池触发，零 UI 线程阻塞）
            _sweepTimer = new System.Threading.Timer(delegate { TriggerBackgroundSweep(); }, null, 2000, 2000);

            // 4. 5 秒延迟防抖合并写盘，杜绝高频弹窗时反复全量序列化 JSON
            _saveDebounceTimer = new DispatcherTimer();
            _saveDebounceTimer.Interval = TimeSpan.FromSeconds(5);
            _saveDebounceTimer.Tick += delegate
            {
                _saveDebounceTimer.Stop();
                FlushPendingSaves();
            };
        }

        private void TriggerBackgroundSweep()
        {
            if (_disposed || IsPickerActive) return;
            if (!AppConfig.Current.AutoBlockPopups && !AppConfig.Current.RecordTransientWindows) return;
            if (Interlocked.CompareExchange(ref _sweepingFlag, 1, 0) != 0) return;

            try
            {
                SweepVisibleWindows();
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _sweepingFlag, 0);
            }
        }

        private void EnqueueWindowInspection(IntPtr hwnd)
        {
            if (_disposed || hwnd == IntPtr.Zero) return;
            long key = hwnd.ToInt64();
            if (_pendingHwndSet.Count > 256) return;
            if (_pendingHwndSet.TryAdd(key, 0))
            {
                _pendingHwndQueue.Enqueue(hwnd);
                try { _workerSignal.Set(); } catch { }
            }
        }

        private void WorkerLoop()
        {
            while (!_disposed)
            {
                try
                {
                    _workerSignal.WaitOne(500);
                    if (_disposed) break;

                    IntPtr hwnd;
                    while (!_disposed && _pendingHwndQueue.TryDequeue(out hwnd))
                    {
                        byte dummy;
                        _pendingHwndSet.TryRemove(hwnd.ToInt64(), out dummy);
                        if (IsPickerActive) continue;
                        try
                        {
                            lock (_inspectLock)
                            {
                                InspectAndProcessSingleWindow(hwnd);
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }

        private void OnWinEventCallback(
            IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            if (hwnd == IntPtr.Zero || IsPickerActive || _disposed) return;

            if (eventType == NativeMethods.EVENT_SYSTEM_FOREGROUND)
            {
                TrackLegitForegroundWindow(hwnd);
                return;
            }

            if (idObject != NativeMethods.OBJID_WINDOW) return;

            // 对高频 LOCATIONCHANGE / NAMECHANGE 按句柄节流（450ms 内不重复入队）
            if (eventType == NativeMethods.EVENT_OBJECT_LOCATIONCHANGE ||
                eventType == NativeMethods.EVENT_OBJECT_NAMECHANGE)
            {
                long key = hwnd.ToInt64();
                DateTime lastAt;
                DateTime now = DateTime.UtcNow;
                if (_winEventThrottle.TryGetValue(key, out lastAt) && (now - lastAt).TotalMilliseconds < 450)
                    return;
                if (_winEventThrottle.Count > 512) _winEventThrottle.Clear();
                _winEventThrottle[key] = now;
            }

            // 仅入队并立刻返回，彻底保证 WinEventHook 回调耗时 < 0.01ms，绝不卡死 WPF UI 线程
            EnqueueWindowInspection(hwnd);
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
            if (IsPickerActive || _disposed) return;
            if (!AppConfig.Current.AutoBlockPopups && !AppConfig.Current.RecordTransientWindows)
                return;

            try
            {
                NativeMethods.EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
                {
                    if (_disposed || IsPickerActive) return false;
                    lock (_inspectLock)
                    {
                        InspectAndProcessSingleWindow(hWnd);
                    }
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
            long exStyle = NativeMethods.GetWindowLongValue(hWnd, NativeMethods.GWL_EXSTYLE);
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
                WindowStyle = style,
                WindowExStyle = exStyle,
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

        internal PopupRule MatchRule(InspectedWindowInfo info)
        {
            foreach (PopupRule r in Rules)
            {
                if (!r.IsEnabled) continue;

                bool hasProc = !string.IsNullOrWhiteSpace(r.ProcessName) && r.ProcessName.Trim() != "*";
                bool hasPath = !string.IsNullOrWhiteSpace(r.PathKeyword);
                bool hasClass = !string.IsNullOrWhiteSpace(r.ClassName);
                bool hasTitle = !string.IsNullOrWhiteSpace(r.TitleKeyword);

                // 安全保护：必须至少指定一个有效锚点特征，避免空规则误杀全局窗口
                if (!hasProc && !hasPath && !hasClass && !hasTitle)
                    continue;

                if (hasProc && !MatchFlexiblePattern(info.ProcessName, r.ProcessName, true))
                    continue;

                if (hasPath && !MatchFlexiblePattern(info.ExecutablePath, r.PathKeyword, false))
                    continue;

                if (hasClass && !MatchFlexiblePattern(info.ClassName, r.ClassName, false))
                    continue;

                if (hasTitle && !MatchFlexiblePattern(info.Title, r.TitleKeyword, false))
                    continue;

                // 防误杀标题排除词：一旦命中排除词立即放行
                if (!string.IsNullOrWhiteSpace(r.ExcludeTitleKeyword) &&
                    !string.IsNullOrWhiteSpace(info.Title) &&
                    MatchFlexiblePattern(info.Title, r.ExcludeTitleKeyword, false))
                    continue;

                if (r.Region != PopupScreenRegion.Any && r.Region != info.Region)
                    continue;

                if (r.MinWidth > 0 && info.Width < r.MinWidth)
                    continue;

                if (r.MinHeight > 0 && info.Height < r.MinHeight)
                    continue;

                if (r.MaxWidth > 0 && info.Width > r.MaxWidth)
                    continue;

                if (r.MaxHeight > 0 && info.Height > r.MaxHeight)
                    continue;

                if (r.RequirePopupStyle && !HasPopupWindowTraits(info))
                    continue;

                return r;
            }
            return null;
        }

        private static bool HasPopupWindowTraits(InspectedWindowInfo info)
        {
            if (info.Hwnd != IntPtr.Zero && NativeMethods.IsZoomed(info.Hwnd))
                return false;

            bool isPopup = (info.WindowStyle & NativeMethods.WS_POPUP) != 0;
            bool isTopmost = (info.WindowExStyle & NativeMethods.WS_EX_TOPMOST) != 0;
            bool isToolWin = (info.WindowExStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0;
            bool noMaxBox = (info.WindowStyle & NativeMethods.WS_MAXIMIZEBOX) == 0;

            return isPopup || isTopmost || isToolWin || noMaxBox;
        }

        /// <summary>
        /// 高级弹性特征匹配器：支持 | 多关键词 OR、* / ? 通配符、regex: 正则表达式与 [EMPTY] 空标题匹配
        /// </summary>
        private bool MatchFlexiblePattern(string input, string pattern, bool exactByDefault)
        {
            if (string.IsNullOrWhiteSpace(pattern)) return true;
            string p = pattern.Trim();
            string text = input ?? string.Empty;

            // 1. 正则模式：regex:<pattern>
            if (p.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
            {
                string expr = p.Substring(6).Trim();
                if (string.IsNullOrEmpty(expr)) return false;
                Regex rx = GetOrCompileCachedRegex("R:" + expr, expr);
                if (rx == null) return false;
                try { return rx.IsMatch(text); }
                catch { return false; }
            }

            // 2. 多分支 OR 匹配（使用 | 分隔）
            string[] branches = p.Split(new char[] { '|' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < branches.Length; i++)
            {
                string b = branches[i].Trim();
                if (b.Length == 0) continue;

                // 特殊标记 [EMPTY]：精准匹配无标题窗口
                if (string.Equals(b, "[EMPTY]", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(text)) return true;
                    continue;
                }

                if (b == "*")
                    return true;

                // 包含 * 或 ? 通配符
                if (b.IndexOf('*') >= 0 || b.IndexOf('?') >= 0)
                {
                    string escaped = Regex.Escape(b).Replace(@"\*", ".*").Replace(@"\?", ".");
                    string regexExpr = exactByDefault ? ("^" + escaped + "$") : escaped;
                    Regex rx = GetOrCompileCachedRegex((exactByDefault ? "WE:" : "WS:") + b, regexExpr);
                    if (rx != null)
                    {
                        try
                        {
                            if (rx.IsMatch(text)) return true;
                        }
                        catch { }
                    }
                    continue;
                }

                if (exactByDefault)
                {
                    if (string.Equals(text, b, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                else
                {
                    if (text.IndexOf(b, StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }

            return false;
        }

        private Regex GetOrCompileCachedRegex(string cacheKey, string expr)
        {
            Regex cached;
            if (_patternRegexCache.TryGetValue(cacheKey, out cached))
                return cached;

            if (_patternRegexCache.Count > 512)
                _patternRegexCache.Clear();

            try
            {
                Regex rx = new Regex(expr, RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(50));
                _patternRegexCache[cacheKey] = rx;
                return rx;
            }
            catch
            {
                _patternRegexCache[cacheKey] = null;
                return null;
            }
        }

        public static string SerializeSingleRuleJson(PopupRule rule)
        {
            if (rule == null) return string.Empty;
            Dictionary<string, object> clean = new Dictionary<string, object>();
            clean["Name"] = rule.Name ?? "";
            clean["GroupName"] = string.IsNullOrWhiteSpace(rule.GroupName) ? "社区规则" : rule.GroupName;
            clean["ProcessName"] = rule.ProcessName ?? "";
            if (!string.IsNullOrWhiteSpace(rule.PathKeyword)) clean["PathKeyword"] = rule.PathKeyword;
            clean["ClassName"] = rule.ClassName ?? "";
            clean["TitleKeyword"] = rule.TitleKeyword ?? "";
            if (!string.IsNullOrWhiteSpace(rule.ExcludeTitleKeyword)) clean["ExcludeTitleKeyword"] = rule.ExcludeTitleKeyword;
            clean["Region"] = (int)rule.Region;
            if (rule.MinWidth > 0) clean["MinWidth"] = rule.MinWidth;
            if (rule.MinHeight > 0) clean["MinHeight"] = rule.MinHeight;
            clean["MaxWidth"] = rule.MaxWidth;
            clean["MaxHeight"] = rule.MaxHeight;
            if (rule.RequirePopupStyle) clean["RequirePopupStyle"] = true;
            clean["Action"] = (int)(rule.Action == PopupBlockAction.IfeoBlock ? PopupBlockAction.CloseWindow : rule.Action);
            clean["IsBuiltIn"] = true;
            clean["IsEnabled"] = true;

            JavaScriptSerializer ser = new JavaScriptSerializer();
            return ser.Serialize(clean);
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
                MatchedRuleId = rule.Id,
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
                message = "启用或解除 IFEO 源头禁启需要管理员权限，请以管理员身份运行程序后再试。";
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
                    wc.Headers.Add("User-Agent", "DAFTCLEAN-RuleUpdater/2.0");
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

            lock (_inspectLock)
            {
                foreach (PopupRule inc in incoming)
                {
                    if (inc == null) continue;
                    bool hasProc = !string.IsNullOrWhiteSpace(inc.ProcessName) && inc.ProcessName.Trim() != "*";
                    if (!hasProc &&
                        string.IsNullOrWhiteSpace(inc.PathKeyword) &&
                        string.IsNullOrWhiteSpace(inc.ClassName) &&
                        string.IsNullOrWhiteSpace(inc.TitleKeyword))
                        continue;

                    // 安全兜底：在线规则不允许自动带上高危 IFEO 模式
                    if (defaultGroup == "社区规则" && inc.Action == PopupBlockAction.IfeoBlock)
                        inc.Action = PopupBlockAction.CloseWindow;

                    PopupRule existing = Rules.FirstOrDefault(r =>
                        string.Equals(r.ProcessName ?? "", inc.ProcessName ?? "", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(r.PathKeyword ?? "", inc.PathKeyword ?? "", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(r.ClassName ?? "", inc.ClassName ?? "", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(r.TitleKeyword ?? "", inc.TitleKeyword ?? "", StringComparison.OrdinalIgnoreCase) &&
                        r.Region == inc.Region);

                    if (existing == null)
                    {
                        if (string.IsNullOrWhiteSpace(inc.Id)) inc.Id = Guid.NewGuid().ToString("N");
                        if (string.IsNullOrWhiteSpace(inc.GroupName)) inc.GroupName = defaultGroup;
                        if (string.IsNullOrWhiteSpace(inc.Name)) inc.Name = (inc.ProcessName ?? "弹窗") + "拦截规则";
                        inc.BlockCount = 0;
                        Rules.Add(inc);
                        added++;
                    }
                    else if (existing.IsBuiltIn)
                    {
                        bool changed = false;
                        if (!string.IsNullOrWhiteSpace(inc.Name) && existing.Name != inc.Name) { existing.Name = inc.Name; changed = true; }
                        if (!string.IsNullOrWhiteSpace(inc.GroupName) && existing.GroupName != inc.GroupName) { existing.GroupName = inc.GroupName; changed = true; }
                        if (!string.IsNullOrWhiteSpace(inc.ExcludeTitleKeyword) && existing.ExcludeTitleKeyword != inc.ExcludeTitleKeyword) { existing.ExcludeTitleKeyword = inc.ExcludeTitleKeyword; changed = true; }
                        if (inc.MaxWidth > 0 && existing.MaxWidth != inc.MaxWidth) { existing.MaxWidth = inc.MaxWidth; changed = true; }
                        if (inc.MaxHeight > 0 && existing.MaxHeight != inc.MaxHeight) { existing.MaxHeight = inc.MaxHeight; changed = true; }
                        if (inc.RequirePopupStyle != existing.RequirePopupStyle) { existing.RequirePopupStyle = inc.RequirePopupStyle; changed = true; }
                        if (changed) updated++;
                    }
                }
                message = string.Format("规则合并完成：新增 {0} 条，更新 {1} 条（当前共 {2} 条规则）", added, updated, Rules.Count);
            }

            if (added > 0 || updated > 0)
                SaveRulesNow();

            return true;
        }

        private static readonly string[] HeuristicAdTitleKeywords = new string[]
        {
            "热点", "资讯", "推荐", "特惠", "福利", "抽奖", "红包", "抢购",
            "今日看点", "迷你首页", "迷你版", "限时", "会员", "促销", "精选", "画报", "热播"
        };

        private static readonly string[] HeuristicSafeTitleKeywords = new string[]
        {
            "设置", "选项", "登录", "注册", "保存", "另存为", "打开", "属性",
            "打印", "错误", "警告", "确认", "卸载", "安装", "更新进度"
        };

        private static readonly string[] HeuristicAdProcTokens = new string[]
        {
            "minipage", "adpop", "daypop", "newspop", "sohunews", "sgnews",
            "toast", "promo", "bulletin", "wpsnotify", "wpscenter", "stormpop"
        };

        private int EvaluateHeuristicScore(IntPtr hWnd, long style, long exStyle, InspectedWindowInfo info, out string tags)
        {
            tags = string.Empty;
            if (NativeMethods.IsZoomed(hWnd)) return 0;
            if (info.Width > 860 || info.Height > 660) return 0;

            int score = 0;
            List<string> tagList = new List<string>();

            bool isTopmost = (exStyle & NativeMethods.WS_EX_TOPMOST) != 0;
            bool isToolWin = (exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0;
            bool isPopupStyle = (style & NativeMethods.WS_POPUP) != 0;
            bool noMaxBox = (style & NativeMethods.WS_MAXIMIZEBOX) == 0;

            if (info.Region == PopupScreenRegion.RightBottom)
            {
                score += 30;
                tagList.Add("右下角");
            }
            else if (info.Region == PopupScreenRegion.RightTop)
            {
                score += 20;
                tagList.Add("右上角");
            }

            if (isTopmost)
            {
                score += 20;
                tagList.Add("置顶");
            }
            if (isToolWin)
            {
                score += 15;
                tagList.Add("隐藏任务栏");
            }
            if (isPopupStyle && noMaxBox)
            {
                score += 15;
                tagList.Add("弹窗样式");
            }
            if (info.Width >= 200 && info.Width <= 680 && info.Height >= 140 && info.Height <= 540)
            {
                score += 10;
            }

            string title = info.Title ?? "";
            if (!string.IsNullOrWhiteSpace(title))
            {
                bool hasSafeWord = false;
                for (int i = 0; i < HeuristicSafeTitleKeywords.Length; i++)
                {
                    if (title.IndexOf(HeuristicSafeTitleKeywords[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        hasSafeWord = true;
                        break;
                    }
                }
                if (hasSafeWord)
                {
                    score = Math.Max(0, score - 35);
                }
                else
                {
                    for (int i = 0; i < HeuristicAdTitleKeywords.Length; i++)
                    {
                        if (title.IndexOf(HeuristicAdTitleKeywords[i], StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            score += 25;
                            tagList.Add("含推广词");
                            break;
                        }
                    }
                }
            }

            string procAndPath = ((info.ProcessName ?? "") + " " + (info.ExecutablePath ?? "")).ToLowerInvariant();
            for (int i = 0; i < HeuristicAdProcTokens.Length; i++)
            {
                if (procAndPath.Contains(HeuristicAdProcTokens[i]))
                {
                    score += 20;
                    tagList.Add("疑似推送子进程");
                    break;
                }
            }

            if (score > 100) score = 100;
            tags = string.Join("·", tagList.ToArray());
            return score;
        }

        private bool LooksLikePopupCandidate(IntPtr hWnd, long style, InspectedWindowInfo info)
        {
            if (NativeMethods.IsZoomed(hWnd)) return false;

            if (info.Width > 780 || info.Height > 620)
                return false;

            long exStyle = info.WindowExStyle != 0
                ? info.WindowExStyle
                : NativeMethods.GetWindowLongValue(hWnd, NativeMethods.GWL_EXSTYLE);

            string hTags;
            int score = EvaluateHeuristicScore(hWnd, style, exStyle, info, out hTags);
            info.SuspicionScore = score;
            info.HeuristicTags = hTags;

            bool isTopmost = (exStyle & NativeMethods.WS_EX_TOPMOST) != 0;
            bool isToolWin = (exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0;
            bool isPopupStyle = (style & NativeMethods.WS_POPUP) != 0;

            if (score >= 45)
                return true;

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
                MatchedRuleName = "",
                SuspicionScore = info.SuspicionScore,
                HeuristicTags = info.HeuristicTags ?? ""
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

        public bool DisableRuleByIdOrName(string ruleId, string ruleName, out PopupRule foundRule)
        {
            foundRule = null;
            bool needIfeoClear = false;
            string procName = null;
            lock (_inspectLock)
            {
                if (!string.IsNullOrWhiteSpace(ruleId))
                    foundRule = Rules.FirstOrDefault(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
                if (foundRule == null && !string.IsNullOrWhiteSpace(ruleName))
                    foundRule = Rules.FirstOrDefault(r => string.Equals(r.Name, ruleName, StringComparison.OrdinalIgnoreCase));
                if (foundRule == null) return false;

                foundRule.IsEnabled = false;
                if (foundRule.Action == PopupBlockAction.IfeoBlock && PrivilegeHelper.IsAdministrator())
                {
                    needIfeoClear = true;
                    procName = foundRule.ProcessName;
                }
            }
            if (needIfeoClear)
            {
                string ignore;
                ApplyIfeoBlock(procName, false, out ignore);
            }
            SaveRulesNow();
            return true;
        }

        public List<PopupRule> GetRulesSnapshot()
        {
            lock (_inspectLock)
            {
                return Rules != null ? new List<PopupRule>(Rules) : new List<PopupRule>();
            }
        }

        public List<PopupWindowRecord> GetRecordsSnapshot()
        {
            lock (_inspectLock)
            {
                return WindowRecords != null ? new List<PopupWindowRecord>(WindowRecords) : new List<PopupWindowRecord>();
            }
        }

        public void AddOrUpdateRule(PopupRule rule)
        {
            lock (_inspectLock)
            {
                PopupRule existing = Rules.FirstOrDefault(x => x.Id == rule.Id);
                if (existing == null)
                {
                    Rules.Insert(0, rule);
                }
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
            lock (_inspectLock)
            {
                Rules.Remove(rule);
            }
            SaveRulesNow();
        }

        public int CleanInvalidCustomRules()
        {
            int removed;
            lock (_inspectLock)
            {
                removed = Rules.RemoveAll(r =>
                    !r.IsBuiltIn &&
                    !string.IsNullOrWhiteSpace(r.ExecutablePath) &&
                    r.ExecutablePath.Length > 3 &&
                    !File.Exists(r.ExecutablePath));
            }
            if (removed > 0) SaveRulesNow();
            return removed;
        }

        public void ClearAllWindowRecords()
        {
            List<string> paths = new List<string>();
            lock (_inspectLock)
            {
                foreach (PopupWindowRecord rec in WindowRecords)
                {
                    if (!string.IsNullOrWhiteSpace(rec.SnapshotPath))
                        paths.Add(rec.SnapshotPath);
                }
                WindowRecords.Clear();
                _recordedWindowHandles.Clear();
            }
            foreach (string p in paths)
            {
                TryDeleteSnapshotFile(p);
            }
            SaveRecordsNow();
        }

        public void DeleteWindowRecord(PopupWindowRecord rec)
        {
            if (rec == null) return;
            lock (_inspectLock)
            {
                WindowRecords.Remove(rec);
            }
            TryDeleteSnapshotFile(rec.SnapshotPath);
            SaveRecordsNow();
        }

        private void CleanupOldRecords()
        {
            int days = Math.Max(1, AppConfig.Current.WindowRecordKeepDays);
            DateTime cutoff = DateTime.Now.AddDays(-days);
            List<PopupWindowRecord> expired;
            lock (_inspectLock)
            {
                expired = WindowRecords
                    .Where(r => new DateTime(r.TimestampTicks) < cutoff)
                    .ToList();

                foreach (PopupWindowRecord r in expired)
                {
                    WindowRecords.Remove(r);
                }
            }
            foreach (PopupWindowRecord r in expired)
            {
                TryDeleteSnapshotFile(r.SnapshotPath);
            }
            if (expired.Count > 0) SaveRecordsNow();
        }

        private void TrimRecordsList()
        {
            List<string> toDelete = new List<string>();
            lock (_inspectLock)
            {
                while (WindowRecords.Count > 250)
                {
                    PopupWindowRecord last = WindowRecords[WindowRecords.Count - 1];
                    if (!string.IsNullOrWhiteSpace(last.SnapshotPath))
                        toDelete.Add(last.SnapshotPath);
                    WindowRecords.RemoveAt(WindowRecords.Count - 1);
                }
            }
            foreach (string p in toDelete)
            {
                TryDeleteSnapshotFile(p);
            }
        }

        private void TryDeleteSnapshotFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            lock (_inspectLock)
            {
                if (Rules.Any(r => string.Equals(r.SnapshotPath, path, StringComparison.OrdinalIgnoreCase)))
                    return;
            }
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
                Rules = BuildDefaultBuiltInRules();
                AppConfig.Current.AppliedBuiltInRuleVersion = BuiltInRulesVersion;
                AppConfig.SaveSettings();
                SaveRulesNow();
            }
            else if (!string.Equals(AppConfig.Current.AppliedBuiltInRuleVersion, BuiltInRulesVersion, StringComparison.OrdinalIgnoreCase))
            {
                // 增量同步新版扩充的内置规则，不覆盖用户已自定义或关闭的旧规则
                MergeBuiltInUpgrades();
                AppConfig.Current.AppliedBuiltInRuleVersion = BuiltInRulesVersion;
                AppConfig.SaveSettings();
            }

            WindowRecords = AppConfig.LoadJson<List<PopupWindowRecord>>(_recordsPath) ?? new List<PopupWindowRecord>();
            PopupStatsDto stats = AppConfig.LoadJson<PopupStatsDto>(_statsPath);
            TotalBlockedCount = stats != null ? stats.TotalBlockedCount : Rules.Sum(r => r.BlockCount);
        }

        private void MergeBuiltInUpgrades()
        {
            List<PopupRule> builtIns = BuildDefaultBuiltInRules();
            bool anyChanged = false;
            foreach (PopupRule inc in builtIns)
            {
                PopupRule existing = Rules.FirstOrDefault(r =>
                    string.Equals(r.Name ?? "", inc.Name ?? "", StringComparison.OrdinalIgnoreCase) ||
                    (string.Equals(r.ProcessName ?? "", inc.ProcessName ?? "", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(r.PathKeyword ?? "", inc.PathKeyword ?? "", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(r.ClassName ?? "", inc.ClassName ?? "", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(r.TitleKeyword ?? "", inc.TitleKeyword ?? "", StringComparison.OrdinalIgnoreCase) &&
                     r.Region == inc.Region));

                if (existing == null)
                {
                    Rules.Add(inc);
                    anyChanged = true;
                }
            }
            if (anyChanged) SaveRulesNow();
        }

        private void ScheduleDebouncedSave(bool rules, bool records, bool stats)
        {
            if (rules) _rulesDirty = true;
            if (records) _recordsDirty = true;
            if (stats) _statsDirty = true;

            if (_saveDebounceTimer != null)
            {
                try
                {
                    _saveDebounceTimer.Dispatcher.BeginInvoke(new Action(delegate()
                    {
                        if (_saveDebounceTimer != null)
                        {
                            _saveDebounceTimer.Stop();
                            _saveDebounceTimer.Start();
                        }
                    }));
                }
                catch { }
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
                AppConfig.SaveJson(_rulesPath, GetRulesSnapshot());
            }
            if (_recordsDirty)
            {
                _recordsDirty = false;
                AppConfig.SaveJson(_recordsPath, GetRecordsSnapshot());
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
            AppConfig.SaveJson(_rulesPath, GetRulesSnapshot());
        }

        public void SaveRecords()
        {
            SaveRecordsNow();
        }

        private void SaveRecordsNow()
        {
            _recordsDirty = false;
            AppConfig.SaveJson(_recordsPath, GetRecordsSnapshot());
        }

        public void SaveAll()
        {
            _rulesDirty = true;
            _recordsDirty = true;
            _statsDirty = true;
            FlushPendingSaves();
        }

        private static List<PopupRule> BuildDefaultBuiltInRules()
        {
            const string SafeExclude = "设置|登录|注册|保存|另存为|打印|退出|确认|下载管理|选项";
            List<PopupRule> list = new List<PopupRule>();

            // 1. 办公文档
            list.Add(CreateRule("办公文档", "WPS 热点及中心资讯弹窗", "wpscenter.exe", "", "", "", SafeExclude, PopupScreenRegion.RightBottom, 680, 520, true));
            list.Add(CreateRule("办公文档", "WPS 桌面通知助手广告窗", "wpsnotify.exe", "", "", "", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("办公文档", "WPS 主程序热点与会员推广", "wps.exe|et.exe|wpp.exe", "", "", "WPS热点|稻壳|特权|超级会员|限时特惠|抽奖|福利", SafeExclude, PopupScreenRegion.Any, 820, 620, true));
            list.Add(CreateRule("办公文档", "WPS 稻壳特权促销浮窗", "ksolaunch.exe", "", "", "特权|推荐|热点|会员|促销", SafeExclude, PopupScreenRegion.RightBottom, 660, 520, true));
            list.Add(CreateRule("办公文档", "福昕 PDF 促销与升级推广", "FoxitPDFReader.exe|FoxitReader.exe|FoxitPhantomPDF.exe", "", "", "特惠|促销|会员|福利|升级专业版|限时", SafeExclude, PopupScreenRegion.RightBottom, 660, 520, true));
            list.Add(CreateRule("办公文档", "CAJViewer 知网资讯推广窗", "CAJViewer*.exe", "", "", "推荐|热点|资讯|活动|特惠", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("办公文档", "XMind / 亿图脑图促销浮窗", "XMind.exe|MindMaster.exe|EdrawMax.exe", "", "", "特惠|优惠|会员|限时|活动|升级", SafeExclude, PopupScreenRegion.RightBottom, 660, 520, true));
            list.Add(CreateRule("办公文档", "网易有道词典精选与课程浮窗", "YoudaoDict.exe|DictMini*.exe", "", "", "热点|资讯|精选|推荐|会员|课程|特惠", SafeExclude, PopupScreenRegion.RightBottom, 660, 520, true));
            list.Add(CreateRule("办公文档", "金山词霸每日资讯与推广窗", "PowerWord.exe|cbmini*.exe", "", "", "热点|资讯|推荐|特惠|会员", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("办公文档", "钉钉桌面活动推广小窗", "DingTalk.exe", "", "", "福利|大促|特惠|精选推荐|活动", SafeExclude, PopupScreenRegion.RightBottom, 600, 480, true));

            // 2. 输入法
            list.Add(CreateRule("输入法", "搜狗输入法微门户资讯弹窗", "SohuNews.exe|SGNews.exe", "", "", "", "", PopupScreenRegion.Any, 860, 660, false));
            list.Add(CreateRule("输入法", "搜狗输入法右下角推荐弹窗", "SGTool.exe", "", "", "今日推荐|热点|资讯|精选|特惠", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("输入法", "搜狗壁纸与皮肤推荐浮窗", "SogouCloud.exe|SGDownload.exe", "", "", "", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("输入法", "百度输入法热点与皮肤推荐", "BaiduIME*.exe|BaiduPinyin*.exe", "", "", "热点|资讯|推荐|皮肤|精选|福利", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("输入法", "讯飞输入法资讯推广弹窗", "iFlyIME*.exe|iFlyPop*.exe|iFlyVoice*.exe", "", "", "热点|资讯|推荐|精选|活动|福利", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("输入法", "2345 王牌输入法热点弹窗", "2345Pinyin*.exe|2345IME*.exe", "", "", "热点|资讯|推荐|迷你", SafeExclude, PopupScreenRegion.Any, 820, 640, true));
            list.Add(CreateRule("输入法", "QQ 拼音/五笔推荐浮窗", "QQPY*.exe|QQWB*.exe", "", "", "热点|推荐|精选|活动", SafeExclude, PopupScreenRegion.RightBottom, 620, 480, true));

            // 3. 通讯社交
            list.Add(CreateRule("通讯社交", "腾讯网迷你资讯下载与弹窗", "QQMiniDL.exe|QQMicro*.exe", "", "", "", "", PopupScreenRegion.Any, 860, 660, false));
            list.Add(CreateRule("通讯社交", "QQ 腾讯网迷你版今日热点", "QQ.exe|QQScLauncher.exe", "", "TXGuiFoundation", "腾讯网迷你版|今日热点|QQ精选", SafeExclude, PopupScreenRegion.Any, 860, 660, true));
            list.Add(CreateRule("通讯社交", "阿里旺旺/千牛 促销资讯浮窗", "AliIM.exe|AliWorkbench.exe", "", "", "今日焦点|精选|推荐|特惠|大促|活动", SafeExclude, PopupScreenRegion.RightBottom, 660, 520, true));
            list.Add(CreateRule("通讯社交", "抖音桌面端热点直播推送", "Douyin.exe", "", "", "热点|推荐|直播|精选|福利", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));

            // 4. 影音娱乐
            list.Add(CreateRule("影音娱乐", "爱奇艺桌面今日推荐弹窗", "QyClient.exe", "", "", "今日推荐|热播|会员|特惠|福利|热点", SafeExclude, PopupScreenRegion.RightBottom, 660, 520, true));
            list.Add(CreateRule("影音娱乐", "爱奇艺迷你资讯助手", "QyFragment.exe|QyMini*.exe", "", "", "", SafeExclude, PopupScreenRegion.RightBottom, 680, 520, true));
            list.Add(CreateRule("影音娱乐", "腾讯视频热播与会员推荐", "QQLive.exe|QQLiveMini*.exe", "", "", "推荐|热播|会员|特惠|精选|福利", SafeExclude, PopupScreenRegion.RightBottom, 660, 520, true));
            list.Add(CreateRule("影音娱乐", "优酷客户端热点与推荐弹窗", "YoukuDesktop.exe|YoukuMediaCenter.exe|YoukuMini*.exe", "", "", "推荐|热播|会员|热点|特惠", SafeExclude, PopupScreenRegion.RightBottom, 660, 520, true));
            list.Add(CreateRule("影音娱乐", "芒果 TV 右下角热点推荐", "MGTV.exe|MGTVMini*.exe", "", "", "推荐|热点|会员|特惠|热播", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("影音娱乐", "哔哩哔哩桌面端推广浮窗", "bilibili.exe", "", "", "活动|大会员|特惠|推荐|热播", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("影音娱乐", "搜狐视频资讯推荐浮窗", "SHPlayer.exe|SohuVA*.exe", "", "", "热点|推荐|热播|迷你", SafeExclude, PopupScreenRegion.RightBottom, 660, 520, true));
            list.Add(CreateRule("影音娱乐", "暴风影音迷你资讯弹窗", "StormPop.exe|StormMini*.exe", "", "", "", "", PopupScreenRegion.Any, 860, 660, false));
            list.Add(CreateRule("影音娱乐", "迅雷影音推送弹窗", "XMP.exe|XMPMini*.exe", "", "", "推荐|热播|热点|会员|精选", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("影音娱乐", "酷狗音乐右下角推荐弹窗", "KuGou.exe|KGService.exe|KGMini*.exe", "", "", "今日推荐|热点|精选|会员|特惠|直播", SafeExclude, PopupScreenRegion.RightBottom, 620, 480, true));
            list.Add(CreateRule("影音娱乐", "QQ 音乐精选与绿钻推广", "QQMusic.exe", "", "", "精选推荐|绿钻|会员|特惠|热点|活动", SafeExclude, PopupScreenRegion.RightBottom, 620, 480, true));
            list.Add(CreateRule("影音娱乐", "网易云音乐黑胶推广弹窗", "cloudmusic.exe", "", "", "推荐|黑胶|会员|特惠|活动|福利", SafeExclude, PopupScreenRegion.RightBottom, 620, 480, true));
            list.Add(CreateRule("影音娱乐", "酷我音乐右下角资讯弹窗", "KwMusic.exe|KwMini*.exe", "", "", "推荐|热点|精选|会员|直播", SafeExclude, PopupScreenRegion.RightBottom, 620, 480, true));
            list.Add(CreateRule("影音娱乐", "千千/咪咕音乐精选推送", "TTPlayer.exe|MiguMusic.exe", "", "", "推荐|热点|会员|精选", SafeExclude, PopupScreenRegion.RightBottom, 620, 480, true));
            list.Add(CreateRule("影音娱乐", "YY/虎牙/斗鱼 直播推送弹窗", "YY.exe|HuyaClient.exe|DouyuLive.exe", "", "", "热门直播|推荐|热点|福利|开播", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));

            // 5. 下载网盘
            list.Add(CreateRule("下载网盘", "迅雷精选资讯与会员浮窗", "Thunder.exe|ThunderPlatform.exe|Xunlei.exe|XLGameBox*.exe", "", "", "精选|热点|会员|特惠|福利|迷你|资讯", SafeExclude, PopupScreenRegion.RightBottom, 660, 520, true));
            list.Add(CreateRule("下载网盘", "百度网盘会员与促销浮窗", "BaiduNetdisk.exe|BaiduNetdiskRender.exe", "", "", "特惠|会员|限时|福利|活动|超级会员|促销|抽奖", SafeExclude, PopupScreenRegion.RightBottom, 620, 500, true));
            list.Add(CreateRule("下载网盘", "阿里云盘/夸克网盘 促销浮窗", "aDrive.exe|QuarkCloudDrive.exe", "", "", "会员|特惠|扩容|福利|限时|活动", SafeExclude, PopupScreenRegion.RightBottom, 620, 500, true));
            list.Add(CreateRule("下载网盘", "115 客户端 VIP 推广弹窗", "115*.exe", "", "", "VIP|会员|特惠|活动|推荐", SafeExclude, PopupScreenRegion.RightBottom, 620, 500, true));

            // 6. 压缩看图
            list.Add(CreateRule("压缩看图", "2345 迷你资讯页弹窗", "2345MiniPage.exe|2345News*.exe|2345Pop*.exe", "", "", "", "", PopupScreenRegion.Any, 860, 660, false));
            list.Add(CreateRule("压缩看图", "好压 (2345) 今日热点弹窗", "HaoZipMiniPage.exe|HaoZipNews*.exe|HaoZipPop*.exe", "", "", "", "", PopupScreenRegion.Any, 860, 660, false));
            list.Add(CreateRule("压缩看图", "2345 看图王右下角热点弹窗", "2345PicViewer.exe|2345PicMini*.exe", "", "", "热点|资讯|推荐|迷你|精选", SafeExclude, PopupScreenRegion.RightBottom, 660, 520, true));
            list.Add(CreateRule("压缩看图", "2345 全家桶同目录资讯浮窗", "*", @"\2345Soft\|\2345Explorer\|\HaoZip\", "", "热点|资讯|推荐|精选|迷你|新闻", SafeExclude, PopupScreenRegion.RightBottom, 700, 560, true));
            list.Add(CreateRule("压缩看图", "快压广告资讯弹窗", "KZipMiniPage.exe|KZipPop*.exe", "", "", "", "", PopupScreenRegion.Any, 860, 660, false));
            list.Add(CreateRule("压缩看图", "360 压缩推广与热点弹窗", "360Zip*.exe", "", "", "热点|推荐|特惠|资讯|福利", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("压缩看图", "Bandizip 免费版广告浮窗", "Bandizip.exe", "", "", "专业版|升级|广告|优惠", SafeExclude, PopupScreenRegion.RightBottom, 620, 480, true));
            list.Add(CreateRule("压缩看图", "WinRAR 购买评估提示弹窗", "WinRAR.exe", "", "", "请购买|评估|WinRAR 许可证", SafeExclude, PopupScreenRegion.Any, 580, 420, true));
            list.Add(CreateRule("压缩看图", "美图看看/ACDSee 推荐弹窗", "MeituKanKan*.exe|ACDSee*.exe", "", "", "推荐|热点|特惠|升级|促销", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));

            // 7. 硬件驱动
            list.Add(CreateRule("硬件驱动", "鲁大师迷你资讯与广告窗", "LdsLite.exe|LudashiMini*.exe|ComputerZ_Mini*.exe", "", "", "", "", PopupScreenRegion.Any, 840, 640, false));
            list.Add(CreateRule("硬件驱动", "鲁大师右下角勋章与热点弹窗", "ComputerZ_CN.exe|ComputerZService.exe|LdsPop*.exe", "", "", "", "温度|监控|体检|设置|评测|硬件", PopupScreenRegion.RightBottom, 600, 460, true));
            list.Add(CreateRule("硬件驱动", "驱动精灵迷你资讯推荐弹窗", "dgmini.exe|DriverGeniusMini*.exe|DGPop*.exe", "", "", "", "", PopupScreenRegion.Any, 860, 660, false));
            list.Add(CreateRule("硬件驱动", "驱动精灵主程序会员推广", "DriverGenius.exe", "", "", "推荐|特惠|会员|VIP|热点|资讯", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("硬件驱动", "驱动人生右下角促销弹窗", "DriveTheLife.exe|DTLMini*.exe", "", "", "推荐|特惠|会员|热点|资讯|VIP", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("硬件驱动", "IObit Driver Booster 促销窗", "DriverBooster.exe|AutoUpdate.exe", "IObit", "", "PRO|特惠|优惠|升级|Discount|Offer", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("硬件驱动", "联想电脑管家资讯推广弹窗", "LenovoPcManager.exe|LPMMini*.exe|LenovoAppStore*.exe", "", "", "推荐|热点|特惠|资讯|福利|精选", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("硬件驱动", "华硕/惠普品牌软件促销浮窗", "ArmouryCrate*.exe|MyASUS*.exe|HPSupport*.exe", "", "", "优惠|特惠|促销|活动|推荐|限时", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("硬件驱动", "动态壁纸软件会员推广窗", "BirdWallpaper*.exe|YuanqiWallpaper*.exe|FlyFire*.exe", "", "", "推荐|会员|特惠|精选|热点", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));

            // 8. 安全与装机工具
            list.Add(CreateRule("系统工具", "360 画报与热点弹窗", "360DayPop.exe|360Mini*.exe|360News*.exe|360Pop*.exe", "", "", "", "", PopupScreenRegion.Any, 820, 620, false));
            list.Add(CreateRule("系统工具", "360 卫士/浏览器右下角热点", "360tray.exe|360Safe.exe|360se.exe", "", "", "今日热点|画报|特惠|福利|推荐|精选|抽奖", SafeExclude, PopupScreenRegion.RightBottom, 660, 520, true));
            list.Add(CreateRule("系统工具", "腾讯电脑管家资讯推荐弹窗", "QQPCMgr.exe|QQPCTray.exe", "", "", "今日热点|精选|福利|推荐|特惠", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("系统工具", "金山毒霸热点泡泡弹窗", "kxetray.exe|kpop*.exe|duba*.exe", "", "", "热点|资讯|推荐|特惠|精选", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("系统工具", "CCleaner 升级促销弹窗", "CCleaner*.exe", "", "", "Pro|特惠|优惠|Upgrade|Offer|促销", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("系统工具", "格式工厂推广弹窗", "FormatFactory.exe", "", "", "推荐|热点|福利|活动", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("系统工具", "剪映专业版 VIP 促销浮窗", "JianyingPro.exe", "", "", "VIP|会员|特惠|限时|活动", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("系统工具", "驱动总裁/傲梅分区推广窗", "DrvCeo*.exe|PartAssist*.exe", "", "", "特惠|专业版|推荐|优惠|热点", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));

            // 9. 游戏与加速器
            list.Add(CreateRule("游戏平台", "Steam 特惠与更新资讯弹窗", "steamwebhelper.exe|steam.exe", "", "", "特别优惠|Steam 新闻|更新新闻|Special Offers", SafeExclude, PopupScreenRegion.Any, 780, 640, true));
            list.Add(CreateRule("游戏平台", "WeGame 活动与资讯浮窗", "wegame.exe|tgp_daemon.exe", "", "", "热点|活动|推荐|特惠|福利|精选", SafeExclude, PopupScreenRegion.RightBottom, 660, 520, true));
            list.Add(CreateRule("游戏平台", "UU/雷神/迅游 加速器促销窗", "uu.exe|leigod*.exe|xunyou*.exe", "", "", "特惠|会员|福利|活动|充值|抽奖|推荐", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));
            list.Add(CreateRule("游戏平台", "游侠/方块游戏盒子资讯窗", "CubePlatform*.exe|Ali213*.exe", "", "", "热点|推荐|特惠|福利|资讯", SafeExclude, PopupScreenRegion.RightBottom, 640, 500, true));

            // 10. 远控与浏览器资讯
            list.Add(CreateRule("远控工具", "向日葵右下角促销弹窗", "SunloginClient.exe", "", "", "特惠|会员|瓜子|福利|活动|优惠|限时", SafeExclude, PopupScreenRegion.RightBottom, 600, 480, true));
            list.Add(CreateRule("远控工具", "ToDesk 活动推广弹窗", "ToDesk.exe", "", "", "优惠|特惠|专业版|活动|会员|限时", SafeExclude, PopupScreenRegion.RightBottom, 600, 480, true));
            list.Add(CreateRule("远控工具", "TeamViewer 赞助会话提示窗", "TeamViewer.exe", "", "", "赞助会话|Sponsored session|购买许可证", SafeExclude, PopupScreenRegion.Any, 580, 400, true));
            list.Add(CreateRule("浏览器资讯", "国产浏览器右下角热点浮窗", "SogouExplorer.exe|QQBrowser.exe|liebao.exe", "", "", "今日热点|迷你首页|精选资讯|头条推荐", SafeExclude, PopupScreenRegion.RightBottom, 660, 520, true));

            // 11. 通用高置信度特征（依赖升级后的通配符匹配）
            list.Add(CreateRule("通用特征", "通用迷你资讯页子进程 (*MiniPage*)", "*MiniPage*.exe", "", "", "", SafeExclude, PopupScreenRegion.Any, 860, 660, true));
            list.Add(CreateRule("通用特征", "通用广告弹窗子进程 (*AdPop*/*NewsPop*)", "*AdPop*.exe|*DayPop*.exe|*NewsPop*.exe", "", "", "", SafeExclude, PopupScreenRegion.Any, 820, 620, true));

            return list;
        }

        private static PopupRule CreateRule(
            string group, string name, string proc, string pathKw, string cls,
            string titleKw, string excludeTitleKw,
            PopupScreenRegion region, int maxW, int maxH, bool requirePopupStyle)
        {
            return new PopupRule
            {
                Name = name,
                GroupName = group,
                ProcessName = proc,
                PathKeyword = pathKw,
                ClassName = cls,
                TitleKeyword = titleKw,
                ExcludeTitleKeyword = excludeTitleKw,
                Region = region,
                MaxWidth = maxW,
                MaxHeight = maxH,
                RequirePopupStyle = requirePopupStyle,
                Action = PopupBlockAction.CloseWindow,
                IsBuiltIn = true,
                IsEnabled = true
            };
        }

        public void Dispose()
        {
            _disposed = true;
            try { _workerSignal.Set(); } catch { }

            if (_sweepTimer != null)
            {
                _sweepTimer.Dispose();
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
            try { _workerSignal.Dispose(); } catch { }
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

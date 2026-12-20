using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using System.Windows.Threading;
using CleanGuard.Core;

namespace CleanGuard.Modules.PopupBlocker
{
    public class PopupBlockerEngine : IDisposable
    {
        private readonly string _rulesPath;
        private readonly string _recordsPath;
        private readonly string _statsPath;
        private readonly uint _selfPid;

        private IntPtr _winEventHookShow;
        private NativeMethods.WinEventDelegate _winEventDelegate;
        private DispatcherTimer _sweepTimer;

        private readonly HashSet<long> _recordedWindowHandles = new HashSet<long>();
        private readonly Dictionary<long, DateTime> _recentlyBlockedHandles = new Dictionary<long, DateTime>();

        public List<PopupRule> Rules { get; private set; }
        public List<PopupWindowRecord> WindowRecords { get; private set; }
        public int TotalBlockedCount { get; private set; }
        public bool IsPickerActive { get; set; }

        public event Action<PopupRule, PopupWindowRecord> OnPopupBlocked;
        public event Action<PopupWindowRecord> OnWindowRecorded;

        private static readonly HashSet<string> ProtectedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "explorer.exe", "dwm.exe", "SearchHost.exe", "SearchApp.exe", "SearchUI.exe",
            "ShellExperienceHost.exe", "StartMenuExperienceHost.exe", "TextInputHost.exe",
            "LockApp.exe", "Taskmgr.exe", "sihost.exe", "csrss.exe", "winlogon.exe",
            "consent.exe", "SystemSettings.exe", "ctfmon.exe", "Widgets.exe"
        };

        private static readonly HashSet<string> ProtectedClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
            "NotifyIconOverflowWindow", "#32768", " tooltips_class32", "SysShadow",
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

            // 1. WinEventHook 实时监听新窗口显示 (毫秒级响应)
            _winEventDelegate = new NativeMethods.WinEventDelegate(OnWinEventCallback);
            _winEventHookShow = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_SHOW,
                NativeMethods.EVENT_OBJECT_SHOW,
                IntPtr.Zero,
                _winEventDelegate,
                0, 0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);

            // 2. 轻量周期巡检（捕获异步延迟加载标题或位置的弹窗）
            _sweepTimer = new DispatcherTimer();
            _sweepTimer.Interval = TimeSpan.FromMilliseconds(950);
            _sweepTimer.Tick += delegate { SweepVisibleWindows(); };
            _sweepTimer.Start();
        }

        private void OnWinEventCallback(
            IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            if (idObject != NativeMethods.OBJID_WINDOW || hwnd == IntPtr.Zero) return;
            if (IsPickerActive) return;

            try
            {
                InspectAndProcessSingleWindow(hwnd);
            }
            catch { }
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

            string exePath = NativeMethods.GetProcessPathByPid(pid);
            string procName = !string.IsNullOrEmpty(exePath) ? Path.GetFileName(exePath) : "";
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
                IsProtected = false
            };

            // 1. 规则匹配拦截
            if (AppConfig.Current.AutoBlockPopups)
            {
                long handleKey = hWnd.ToInt64();
                DateTime lastBlockedTime;
                if (_recentlyBlockedHandles.TryGetValue(handleKey, out lastBlockedTime))
                {
                    if ((DateTime.UtcNow - lastBlockedTime).TotalSeconds < 5)
                        return;
                }

                PopupRule matched = MatchRule(info);
                if (matched != null)
                {
                    _recentlyBlockedHandles[handleKey] = DateTime.UtcNow;
                    ExecuteIntercept(hWnd, info, matched);
                    return;
                }
            }

            // 2. 疑似一闪而过的小弹窗快照记录（窗口记录功能）
            if (AppConfig.Current.RecordTransientWindows)
            {
                long key = hWnd.ToInt64();
                if (!_recordedWindowHandles.Contains(key))
                {
                    if (LooksLikePopupCandidate(hWnd, style, info))
                    {
                        _recordedWindowHandles.Add(key);
                        RecordTransientPopup(info);
                    }
                }
            }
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

                // 防止全空通配误杀
                if (string.IsNullOrWhiteSpace(r.ProcessName) &&
                    string.IsNullOrWhiteSpace(r.ClassName) &&
                    string.IsNullOrWhiteSpace(r.TitleKeyword))
                    continue;

                return r;
            }
            return null;
        }

        public void ExecuteIntercept(IntPtr hWnd, InspectedWindowInfo info, PopupRule rule)
        {
            // 先抓拍弹窗快照，再关闭或隐藏
            string snapPath = CaptureWindowSnapshot(hWnd, info.Left, info.Top, info.Width, info.Height);
            if (!string.IsNullOrEmpty(snapPath) && string.IsNullOrEmpty(rule.SnapshotPath))
                rule.SnapshotPath = snapPath;

            if (rule.Action == PopupBlockAction.HideWindow)
            {
                NativeMethods.ShowWindow(hWnd, NativeMethods.SW_HIDE);
            }
            else
            {
                NativeMethods.PostMessage(hWnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }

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
            SaveAll();

            if (OnPopupBlocked != null) OnPopupBlocked(rule, rec);
        }

        private bool LooksLikePopupCandidate(IntPtr hWnd, long style, InspectedWindowInfo info)
        {
            if (NativeMethods.IsZoomed(hWnd)) return false;

            // 弹窗典型尺寸范围：宽度 <= 780 且高度 <= 620
            if (info.Width > 780 || info.Height > 620)
                return false;

            long exStyle = NativeMethods.GetWindowLongValue(hWnd, NativeMethods.GWL_EXSTYLE);
            bool isTopmost = (exStyle & NativeMethods.WS_EX_TOPMOST) != 0;
            bool isToolWin = (exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0;
            bool isPopupStyle = (style & NativeMethods.WS_POPUP) != 0;

            // 右下角与右上角小窗口是最典型的广告通知位
            if (info.Region == PopupScreenRegion.RightBottom || info.Region == PopupScreenRegion.RightTop)
                return true;

            // 置顶小浮窗或无边框 Popup 工具窗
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
            SaveRecords();

            if (OnWindowRecorded != null) OnWindowRecorded(rec);
        }

        /// <summary>
        /// 按 Z-Order 从顶向下精确查找鼠标坐标下方的目标顶层窗口（跳过准星遮罩自身与主窗口，彻底避免自命中问题）
        /// </summary>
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
                    string exePath = NativeMethods.GetProcessPathByPid(pid);
                    string procName = !string.IsNullOrEmpty(exePath) ? Path.GetFileName(exePath) : ("PID:" + pid);

                    bool isProtected = (pid == _selfPid) ||
                                       ProtectedProcesses.Contains(procName) ||
                                       ProtectedClasses.Contains(cls);

                    found = new InspectedWindowInfo
                    {
                        Hwnd = hWnd,
                        ProcessId = pid,
                        ProcessName = procName,
                        ExecutablePath = exePath,
                        Title = NativeMethods.GetWindowTitle(hWnd),
                        ClassName = cls,
                        Left = r.Left,
                        Top = r.Top,
                        Width = r.Width,
                        Height = r.Height,
                        Region = ClassifyWindowRegion(r),
                        IsProtected = isProtected
                    };
                    return false; // 已命中 Z 序最顶层的可见窗口，停止枚举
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
            SaveRules();
        }

        public void DeleteRule(PopupRule rule)
        {
            if (rule == null) return;
            Rules.Remove(rule);
            SaveRules();
        }

        public int CleanInvalidCustomRules()
        {
            int removed = Rules.RemoveAll(r =>
                !r.IsBuiltIn &&
                !string.IsNullOrWhiteSpace(r.ExecutablePath) &&
                r.ExecutablePath.Length > 3 &&
                !File.Exists(r.ExecutablePath));
            if (removed > 0) SaveRules();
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
            SaveRecords();
        }

        public void DeleteWindowRecord(PopupWindowRecord rec)
        {
            if (rec == null) return;
            TryDeleteSnapshotFile(rec.SnapshotPath);
            WindowRecords.Remove(rec);
            SaveRecords();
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
            if (expired.Count > 0) SaveRecords();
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
            // 若某个自定义规则正引用该快照则保留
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
                SaveRules();
            }

            WindowRecords = AppConfig.LoadJson<List<PopupWindowRecord>>(_recordsPath) ?? new List<PopupWindowRecord>();
            PopupStatsDto stats = AppConfig.LoadJson<PopupStatsDto>(_statsPath);
            TotalBlockedCount = stats != null ? stats.TotalBlockedCount : Rules.Sum(r => r.BlockCount);
        }

        public void SaveRules()
        {
            AppConfig.SaveJson(_rulesPath, Rules);
        }

        public void SaveRecords()
        {
            AppConfig.SaveJson(_recordsPath, WindowRecords);
        }

        public void SaveAll()
        {
            SaveRules();
            SaveRecords();
            AppConfig.SaveJson(_statsPath, new PopupStatsDto { TotalBlockedCount = TotalBlockedCount });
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
            if (_winEventHookShow != IntPtr.Zero)
            {
                NativeMethods.UnhookWinEvent(_winEventHookShow);
                _winEventHookShow = IntPtr.Zero;
            }
        }
    }
}

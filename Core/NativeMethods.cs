using System;
using System.Runtime.InteropServices;
using System.Text;

namespace CleanGuard.Core
{
    public static class NativeMethods
    {
        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        public delegate void WinEventDelegate(
            IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject,
            int idChild, uint dwEventThread, uint dwmsEventTime);

        public const uint EVENT_OBJECT_CREATE = 0x8000;
        public const uint EVENT_OBJECT_SHOW = 0x8002;
        public const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
        public const uint EVENT_OBJECT_NAMECHANGE = 0x800C;
        public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        public const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
        public const int OBJID_WINDOW = 0;

        public const int GWL_STYLE = -16;
        public const int GWL_EXSTYLE = -20;

        public const long WS_VISIBLE = 0x10000000L;
        public const long WS_POPUP = 0x80000000L;
        public const long WS_CHILD = 0x40000000L;
        public const long WS_MINIMIZE = 0x20000000L;
        public const long WS_MAXIMIZE = 0x01000000L;
        public const long WS_CAPTION = 0x00C00000L;
        public const long WS_SYSMENU = 0x00080000L;
        public const long WS_THICKFRAME = 0x00040000L;
        public const long WS_MAXIMIZEBOX = 0x00010000L;

        public const long WS_EX_TOPMOST = 0x00000008L;
        public const long WS_EX_TOOLWINDOW = 0x00000080L;
        public const long WS_EX_APPWINDOW = 0x00040000L;
        public const long WS_EX_NOACTIVATE = 0x08000000L;
        public const long WS_EX_TRANSPARENT = 0x00000020L;

        public const uint WM_CLOSE = 0x0010;
        public const uint WM_SETTINGCHANGE = 0x001A;
        public const uint WM_SYSCOLORCHANGE = 0x0015;
        public const uint WM_NCHITTEST = 0x0084;
        public const uint WM_NCACTIVATE = 0x0086;
        public const uint WM_NCMOUSEMOVE = 0x00A0;
        public const uint WM_NCLBUTTONDOWN = 0x00A1;
        public const uint WM_NCLBUTTONUP = 0x00A2;
        public const uint WM_NCLBUTTONDBLCLK = 0x00A3;
        public const uint WM_NCMOUSELEAVE = 0x02A2;
        public const uint WM_SYSCOMMAND = 0x0112;
        public const uint WM_THEMECHANGED = 0x031A;
        public const uint WM_DWMCOLORIZATIONCOLORCHANGED = 0x0320;
        public const int SC_CLOSE = 0xF060;
        public const int WM_HOTKEY = 0x0312;
        public const uint SMTO_ABORTIFHUNG = 0x0002;
        public const int HTCLIENT = 1;
        public const int HTCAPTION = 2;
        public const int HTMAXBUTTON = 9;

        public const int SW_HIDE = 0;
        public const int SW_SHOWNORMAL = 1;
        public const int SW_SHOW = 5;
        public const int SW_RESTORE = 9;

        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_FRAMECHANGED = 0x0020;
        public const uint SWP_SHOWWINDOW = 0x0040;

        public const uint GA_ROOT = 2;
        public const uint GW_OWNER = 4;

        public const uint PW_RENDERFULLCONTENT = 0x00000002;

        public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        public const int DWMWA_CLOAKED = 14;
        public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        public const int DWMWA_BORDER_COLOR = 34;
        public const int DWMWA_CAPTION_COLOR = 35;
        public const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
        public const int DWMWCP_ROUND = 2;
        public const int DWMSBT_NONE = 1;
        public const int DWMSBT_MAINWINDOW = 2;      // Mica
        public const int DWMSBT_TRANSIENTWINDOW = 3; // Acrylic
        public const int DWMSBT_TABBEDWINDOW = 4;    // Mica Alt
        public const uint DWMWA_COLOR_DEFAULT = 0xFFFFFFFF;

        [StructLayout(LayoutKind.Sequential)]
        public struct MARGINS
        {
            public int cxLeftWidth;
            public int cxRightWidth;
            public int cyTopHeight;
            public int cyBottomHeight;
        }
        public const uint DWMWA_COLOR_NONE = 0xFFFFFFFEu;

        public const uint MOD_ALT = 0x0001;
        public const uint MOD_CONTROL = 0x0002;
        public const uint MOD_SHIFT = 0x0004;
        public const uint MOD_WIN = 0x0008;

        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint TOKEN_QUERY = 0x0008;
        public const int TokenElevation = 20;
        public const int ERROR_ACCESS_DENIED = 5;

        public const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
        public const int INTERNET_OPTION_REFRESH = 37;

        public const uint SHERB_NOCONFIRMATION = 0x00000001;
        public const uint SHERB_NOPROGRESSUI = 0x00000002;
        public const uint SHERB_NOSOUND = 0x00000004;

        public const int QUNS_NOT_PRESENT = 1;
        public const int QUNS_BUSY = 2;
        public const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;
        public const int QUNS_PRESENTATION_MODE = 4;
        public const int QUNS_ACCEPTS_NOTIFICATIONS = 5;
        public const int QUNS_QUIET_TIME = 6;
        public const int QUNS_APP = 7;

        public const uint FIND_FIRST_EX_LARGE_FETCH = 0x00000002;
        public const int FindExInfoBasic = 1;
        public const int FindExSearchNameMatch = 0;
        public static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        public const int REG_NOTIFY_CHANGE_NAME = 0x00000001;
        public const int REG_NOTIFY_CHANGE_LAST_SET = 0x00000004;
        public const uint KEY_NOTIFY = 0x0010;
        public const uint KEY_READ = 0x20019;
        public static readonly UIntPtr HKEY_CURRENT_USER = new UIntPtr(0x80000001u);
        public static readonly UIntPtr HKEY_LOCAL_MACHINE = new UIntPtr(0x80000002u);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WIN32_FIND_DATAW
        {
            public uint dwFileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint dwReserved0;
            public uint dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
            public string cAlternateFileName;

            public long FileSize
            {
                get { return ((long)nFileSizeHigh << 32) | (long)nFileSizeLow; }
            }

            public DateTime LastWriteTimeUtc
            {
                get
                {
                    long ft = ((long)ftLastWriteTime.dwHighDateTime << 32) | (uint)ftLastWriteTime.dwLowDateTime;
                    if (ft <= 0) return DateTime.MinValue;
                    try { return DateTime.FromFileTimeUtc(ft); }
                    catch { return DateTime.MinValue; }
                }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;

            public int Width { get { return Right - Left; } }
            public int Height { get { return Bottom - Top; } }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct SHQUERYRBINFO
        {
            public int cbSize;
            public long i64Size;
            public long i64NumItems;
        }

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc enumProc, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsZoomed(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
        private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
        private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

        public static long GetWindowLongValue(IntPtr hWnd, int nIndex)
        {
            if (IntPtr.Size == 8)
                return GetWindowLongPtr64(hWnd, nIndex).ToInt64();
            return GetWindowLong32(hWnd, nIndex);
        }

        public static void SetWindowLongValue(IntPtr hWnd, int nIndex, long dwNewLong)
        {
            if (IntPtr.Size == 8)
                SetWindowLongPtr64(hWnd, nIndex, new IntPtr(dwNewLong));
            else
                SetWindowLong32(hWnd, nIndex, (int)dwNewLong);
        }

        [DllImport("user32.dll")]
        public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetParent(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll")]
        public static extern IntPtr WindowFromPoint(POINT Point);

        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr SendMessageTimeout(
            IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam,
            uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

        [DllImport("user32.dll")]
        public static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPos(
            IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

        [DllImport("user32.dll")]
        public static extern IntPtr SetWinEventHook(
            uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
            WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")]
        public static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("user32.dll")]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll")]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref uint pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll")]
        public static extern int DwmExtendFrameIntoClientArea(IntPtr hWnd, ref MARGINS pMarInset);

        private static readonly System.Collections.Generic.Dictionary<long, int> _appliedBackdropByHwnd =
            new System.Collections.Generic.Dictionary<long, int>();
        private static readonly object _backdropLock = new object();

        public static void ForgetBackdropHwnd(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return;
            lock (_backdropLock) { _appliedBackdropByHwnd.Remove(hWnd.ToInt64()); }
        }

        public static bool ApplyWin11Backdrop(IntPtr hWnd, bool isDark, int backdropType, bool allowExtendFrame, bool isCustomChrome)
        {
            if (hWnd == IntPtr.Zero) return false;
            try
            {
                if (isCustomChrome)
                {
                    // 移除 WS_SYSMENU 防止 DWM 在透明玻璃层绘制幽灵原生 — □ × 与自定义按钮重叠
                    long style = GetWindowLongValue(hWnd, GWL_STYLE);
                    if ((style & WS_SYSMENU) != 0)
                    {
                        SetWindowLongValue(hWnd, GWL_STYLE, style & ~WS_SYSMENU);
                        SetWindowPos(hWnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                    }
                }

                int darkMode = isDark ? 1 : 0;
                DwmSetWindowAttribute(hWnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));

                int cornerPref = DWMWCP_ROUND;
                DwmSetWindowAttribute(hWnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

                // 交给 DWM 原生管理激活/失活窗口细描边（DWMWA_COLOR_DEFAULT）
                uint defaultColor = DWMWA_COLOR_DEFAULT;
                DwmSetWindowAttribute(hWnd, DWMWA_BORDER_COLOR, ref defaultColor, sizeof(uint));

                long key = hWnd.ToInt64();
                int prevBt = 0;
                lock (_backdropLock) { _appliedBackdropByHwnd.TryGetValue(key, out prevBt); }

                if (allowExtendFrame && backdropType != DWMSBT_NONE)
                {
                    // 重置标题栏颜色，避免纯色模式遗留的 CaptionColor 污染 Mica
                    DwmSetWindowAttribute(hWnd, DWMWA_CAPTION_COLOR, ref defaultColor, sizeof(uint));

                    // WindowChrome(GlassFrameThickness=-1) 已负责主窗口玻璃扩展，仅对非 WindowChrome 窗口手动扩展
                    if (!isCustomChrome)
                    {
                        MARGINS margins = new MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
                        DwmExtendFrameIntoClientArea(hWnd, ref margins);
                    }

                    // Win11 DWM 直接在 2/3/4 之间切换经常静默忽略，需先重置为 DWMSBT_NONE (1)
                    if (prevBt != 0 && prevBt != backdropType)
                    {
                        int resetNone = DWMSBT_NONE;
                        DwmSetWindowAttribute(hWnd, DWMWA_SYSTEMBACKDROP_TYPE, ref resetNone, sizeof(int));
                    }

                    int bt = backdropType;
                    int hr = DwmSetWindowAttribute(hWnd, DWMWA_SYSTEMBACKDROP_TYPE, ref bt, sizeof(int));
                    if (hr < 0 && bt != DWMSBT_MAINWINDOW)
                    {
                        bt = DWMSBT_MAINWINDOW;
                        hr = DwmSetWindowAttribute(hWnd, DWMWA_SYSTEMBACKDROP_TYPE, ref bt, sizeof(int));
                    }
                    if (hr == 0)
                    {
                        lock (_backdropLock) { _appliedBackdropByHwnd[key] = bt; }
                        return true;
                    }
                }

                if (!isCustomChrome)
                {
                    MARGINS zeroMargins = new MARGINS { cxLeftWidth = 0, cxRightWidth = 0, cyTopHeight = 0, cyBottomHeight = 0 };
                    DwmExtendFrameIntoClientArea(hWnd, ref zeroMargins);
                }

                int noneBt = DWMSBT_NONE;
                DwmSetWindowAttribute(hWnd, DWMWA_SYSTEMBACKDROP_TYPE, ref noneBt, sizeof(int));
                lock (_backdropLock) { _appliedBackdropByHwnd[key] = DWMSBT_NONE; }

                uint captionColor = isDark
                    ? (backdropType == DWMSBT_TABBEDWINDOW ? 0x000A0A0Au : (backdropType == DWMSBT_TRANSIENTWINDOW ? 0x001C1C1Cu : 0x00202020u))
                    : (backdropType == DWMSBT_TABBEDWINDOW ? 0x00DADADAu : 0x00F3F3F3u);
                DwmSetWindowAttribute(hWnd, DWMWA_CAPTION_COLOR, ref captionColor, sizeof(uint));
            }
            catch { }
            return false;
        }

        public static void ApplyPopupCornerAndBorder(IntPtr hWnd, byte r, byte g, byte b)
        {
            if (hWnd == IntPtr.Zero) return;
            try
            {
                int cornerPref = DWMWCP_ROUND;
                DwmSetWindowAttribute(hWnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));
                uint colorRef = (uint)(r | (g << 8) | (b << 16));
                DwmSetWindowAttribute(hWnd, DWMWA_BORDER_COLOR, ref colorRef, sizeof(uint));
            }
            catch { }
        }

        public static System.Windows.Rect GetMonitorWorkingAreaDip(System.Windows.Window window)
        {
            try
            {
                IntPtr hwnd = window != null ? new System.Windows.Interop.WindowInteropHelper(window).Handle : IntPtr.Zero;
                System.Windows.Forms.Screen scr = hwnd != IntPtr.Zero
                    ? System.Windows.Forms.Screen.FromHandle(hwnd)
                    : System.Windows.Forms.Screen.PrimaryScreen;
                System.Drawing.Rectangle wa = scr.WorkingArea;

                double scaleX = 1.0;
                double scaleY = 1.0;
                if (window != null)
                {
                    System.Windows.PresentationSource ps = System.Windows.PresentationSource.FromVisual(window);
                    if (ps != null && ps.CompositionTarget != null)
                    {
                        scaleX = ps.CompositionTarget.TransformToDevice.M11;
                        scaleY = ps.CompositionTarget.TransformToDevice.M22;
                    }
                }
                if (scaleX <= 0.1) scaleX = 1.0;
                if (scaleY <= 0.1) scaleY = 1.0;

                return new System.Windows.Rect(
                    wa.Left / scaleX,
                    wa.Top / scaleY,
                    wa.Width / scaleX,
                    wa.Height / scaleY);
            }
            catch
            {
                return System.Windows.SystemParameters.WorkArea;
            }
        }

        public static void ApplyRoundedBorderlessFrame(IntPtr hWnd)
        {
            ApplyWin11Backdrop(hWnd, ThemeManager.IsEffectiveDark, ThemeManager.EffectiveBackdropDwmType, true, false);
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint processAccess, bool bInheritHandle, uint processId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr FindFirstFileExW(
            string lpFileName, int fInfoLevelId, out WIN32_FIND_DATAW lpFindFileData,
            int fSearchOp, IntPtr lpSearchFilter, uint dwAdditionalFlags);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool FindNextFileW(IntPtr hFindFile, out WIN32_FIND_DATAW lpFindFileData);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool FindClose(IntPtr hFindFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool MoveFileExW(string lpExistingFileName, string lpNewFileName, uint dwFlags);

        public const uint MOVEFILE_DELAY_UNTIL_REBOOT = 0x00000004;

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool GetTokenInformation(
            IntPtr TokenHandle, int TokenInformationClass, out int TokenInformation,
            int TokenInformationLength, out int ReturnLength);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        public static extern int RegOpenKeyEx(
            UIntPtr hKey, string lpSubKey, uint ulOptions, uint samDesired, out IntPtr phkResult);

        [DllImport("advapi32.dll")]
        public static extern int RegNotifyChangeKeyValue(
            IntPtr hKey, bool bWatchSubtree, int dwNotifyFilter, IntPtr hEvent, bool fAsynchronous);

        [DllImport("advapi32.dll")]
        public static extern int RegCloseKey(IntPtr hKey);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr hObject);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern int SHQueryRecycleBin(string pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern int SHEmptyRecycleBin(IntPtr hwnd, string pszRootPath, uint dwFlags);

        [DllImport("shell32.dll")]
        public static extern int SHQueryUserNotificationState(out int pquns);

        [DllImport("wininet.dll", SetLastError = true)]
        public static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

        public static string GetWindowTitle(IntPtr hWnd)
        {
            int len = GetWindowTextLength(hWnd);
            if (len <= 0) return string.Empty;
            StringBuilder sb = new StringBuilder(len + 2);
            GetWindowText(hWnd, sb, sb.Capacity);
            return sb.ToString();
        }

        public static string GetWindowClass(IntPtr hWnd)
        {
            StringBuilder sb = new StringBuilder(256);
            GetClassName(hWnd, sb, sb.Capacity);
            return sb.ToString();
        }

        public static bool IsWindowCloaked(IntPtr hWnd)
        {
            int cloaked = 0;
            int hr = DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out cloaked, sizeof(int));
            return hr == 0 && cloaked != 0;
        }

        public static RECT GetAccurateWindowRect(IntPtr hWnd)
        {
            RECT rect;
            if (DwmGetWindowAttribute(hWnd, DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf(typeof(RECT))) == 0)
            {
                if (rect.Width > 0 && rect.Height > 0)
                    return rect;
            }
            GetWindowRect(hWnd, out rect);
            return rect;
        }

        public static string GetProcessPathByPid(uint pid)
        {
            if (pid == 0) return string.Empty;
            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero) return string.Empty;
            try
            {
                int size = 1024;
                StringBuilder sb = new StringBuilder(size);
                if (QueryFullProcessImageName(hProc, 0, sb, ref size))
                    return sb.ToString();
            }
            finally
            {
                CloseHandle(hProc);
            }
            return string.Empty;
        }

        public static bool IsProcessElevatedByPid(uint pid)
        {
            if (pid == 0) return false;
            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero) return false;
            try
            {
                IntPtr hToken;
                if (!OpenProcessToken(hProc, TOKEN_QUERY, out hToken))
                    return false;
                try
                {
                    int elevated = 0;
                    int retLen = 0;
                    if (GetTokenInformation(hToken, TokenElevation, out elevated, sizeof(int), out retLen))
                        return elevated != 0;
                }
                finally
                {
                    CloseHandle(hToken);
                }
            }
            finally
            {
                CloseHandle(hProc);
            }
            return false;
        }

        public static bool IsUserInFullscreenOrBusy()
        {
            try
            {
                int state;
                if (SHQueryUserNotificationState(out state) == 0)
                {
                    return state == QUNS_BUSY ||
                           state == QUNS_RUNNING_D3D_FULL_SCREEN ||
                           state == QUNS_PRESENTATION_MODE;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// 窗口隐藏至托盘时释放 WPF 闲置工作集内存，降低常驻内存占用
        /// </summary>
        public static void TrimWorkingSetMemory()
        {
            try
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, false);
                GC.WaitForPendingFinalizers();
                SetProcessWorkingSetSize(
                    System.Diagnostics.Process.GetCurrentProcess().Handle,
                    new IntPtr(-1),
                    new IntPtr(-1));
            }
            catch { }
        }

        [DllImport("shlwapi.dll", BestFitMapping = false, CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern int SHLoadIndirectString(
            string pszSource,
            StringBuilder pszOutBuf,
            int cchOutBuf,
            IntPtr ppvReserved);

        public static string ResolveIndirectString(string source)
        {
            if (string.IsNullOrWhiteSpace(source)) return string.Empty;
            string trimmed = source.Trim();
            if (trimmed.StartsWith("$(@", StringComparison.Ordinal) && trimmed.EndsWith(")", StringComparison.Ordinal))
            {
                trimmed = trimmed.Substring(2, trimmed.Length - 3);
            }
            if (!trimmed.StartsWith("@", StringComparison.Ordinal)) return trimmed;
            try
            {
                StringBuilder sb = new StringBuilder(512);
                if (SHLoadIndirectString(trimmed, sb, sb.Capacity, IntPtr.Zero) == 0 && sb.Length > 0)
                {
                    return sb.ToString().Trim();
                }
            }
            catch { }
            return string.Empty;
        }

        public static string ResolveAppxResourceString(string packageFullName, string rawValue)
        {
            if (string.IsNullOrWhiteSpace(rawValue)) return string.Empty;
            string trimmed = rawValue.Trim();
            if (trimmed.StartsWith("@{", StringComparison.Ordinal))
            {
                return ResolveIndirectString(trimmed);
            }
            if (!trimmed.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }
            if (string.IsNullOrWhiteSpace(packageFullName)) return string.Empty;

            int us = packageFullName.IndexOf('_');
            string pkgName = us > 0 ? packageFullName.Substring(0, us) : packageFullName;
            string resKey = trimmed.Substring("ms-resource:".Length).TrimStart('/');

            string[] candidates = new[]
            {
                "@{" + packageFullName + "?" + trimmed + "}",
                "@{" + packageFullName + "?ms-resource://" + pkgName + "/Resources/" + resKey + "}",
                "@{" + packageFullName + "?ms-resource://" + pkgName + "/" + resKey + "}",
                "@{" + packageFullName + "?ms-resource:///Resources/" + resKey + "}"
            };

            foreach (string c in candidates)
            {
                string resolved = ResolveIndirectString(c);
                if (!string.IsNullOrWhiteSpace(resolved) &&
                    !resolved.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) &&
                    !resolved.StartsWith("@{", StringComparison.Ordinal))
                {
                    return resolved;
                }
            }
            return string.Empty;
        }

        public static bool ScheduleDeleteOnReboot(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return false;
            try
            {
                return MoveFileExW(filePath, null, MOVEFILE_DELAY_UNTIL_REBOOT);
            }
            catch
            {
                return false;
            }
        }
    }
}

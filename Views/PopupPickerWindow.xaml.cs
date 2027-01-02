using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CleanGuard.Core;
using CleanGuard.Modules.PopupBlocker;

namespace CleanGuard.Views
{
    public partial class PopupPickerWindow : Window
    {
        private readonly PopupBlockerEngine _engine;
        private readonly IntPtr _mainWindowHwnd;
        private readonly List<InspectedWindowInfo> _frozenWindows = new List<InspectedWindowInfo>();
        private Bitmap _frozenDesktopBitmap;

        private System.Drawing.Rectangle _virtualScreenPx;

        private InspectedWindowInfo _hoverTarget;
        private bool _isLockedForConfirm;

        public InspectedWindowInfo PickedWindow { get; private set; }
        public PopupRule QuickCreatedRule { get; private set; }
        public bool WantsAdvancedDialog { get; private set; }

        public PopupPickerWindow(PopupBlockerEngine engine, IntPtr mainWindowHwnd)
        {
            InitializeComponent();
            _engine = engine;
            _mainWindowHwnd = mainWindowHwnd;

            // 在遮罩窗口显示之前，先冻结全屏画面与所有可见顶层窗口快照列表
            CaptureDesktopAndWindowMap();

            Loaded += PopupPickerWindow_Loaded;
            Closed += PopupPickerWindow_Closed;
        }

        private void CaptureDesktopAndWindowMap()
        {
            _engine.IsPickerActive = true;
            _virtualScreenPx = System.Windows.Forms.SystemInformation.VirtualScreen;

            // 1. 抓取全屏图像（防止弹窗在失焦时自动缩回或闪烁逃逸）
            try
            {
                _frozenDesktopBitmap = new Bitmap(_virtualScreenPx.Width, _virtualScreenPx.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                using (Graphics g = Graphics.FromImage(_frozenDesktopBitmap))
                {
                    g.CopyFromScreen(
                        _virtualScreenPx.Left, _virtualScreenPx.Top,
                        0, 0,
                        new System.Drawing.Size(_virtualScreenPx.Width, _virtualScreenPx.Height),
                        CopyPixelOperation.SourceCopy);
                }

                IntPtr hBitmap = _frozenDesktopBitmap.GetHbitmap();
                try
                {
                    BitmapSource bmpSrc = Imaging.CreateBitmapSourceFromHBitmap(
                        hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    bmpSrc.Freeze();
                    ImgFrozenScreen.Source = bmpSrc;
                }
                finally
                {
                    NativeMethods.DeleteObject(hBitmap);
                }
            }
            catch { }

            // 2. 按 Z-Order 从前到后拍下所有可见窗口的位置与进程元数据
            uint selfPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            HashSet<string> protectedProcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "explorer.exe", "dwm.exe", "SearchHost.exe", "SearchApp.exe",
                "ShellExperienceHost.exe", "StartMenuExperienceHost.exe", "TextInputHost.exe",
                "LockApp.exe", "Taskmgr.exe", "sihost.exe", "csrss.exe", "winlogon.exe"
            };
            HashSet<string> protectedClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
                "NotifyIconOverflowWindow", "#32768", "SysShadow"
            };

            NativeMethods.EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (hWnd == _mainWindowHwnd) return true;
                if (!NativeMethods.IsWindowVisible(hWnd) || NativeMethods.IsIconic(hWnd)) return true;
                if (NativeMethods.IsWindowCloaked(hWnd)) return true;

                long exStyle = NativeMethods.GetWindowLongValue(hWnd, NativeMethods.GWL_EXSTYLE);
                if ((exStyle & NativeMethods.WS_EX_TRANSPARENT) != 0) return true;

                string cls = NativeMethods.GetWindowClass(hWnd);
                if (cls.IndexOf("Shadow", StringComparison.OrdinalIgnoreCase) >= 0) return true;

                NativeMethods.RECT r = NativeMethods.GetAccurateWindowRect(hWnd);
                if (r.Width <= 15 || r.Height <= 15) return true;

                uint pid;
                NativeMethods.GetWindowThreadProcessId(hWnd, out pid);
                string exePath = NativeMethods.GetProcessPathByPid(pid);
                string procName = !string.IsNullOrEmpty(exePath) ? Path.GetFileName(exePath) : ("PID:" + pid);
                bool isElevated = !string.IsNullOrEmpty(procName) && NativeMethods.IsProcessElevatedByPid(pid);

                long winStyle = NativeMethods.GetWindowLongValue(hWnd, NativeMethods.GWL_STYLE);
                bool prot = (pid == selfPid) || protectedProcs.Contains(procName) || protectedClasses.Contains(cls);
                _frozenWindows.Add(new InspectedWindowInfo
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
                    WindowStyle = winStyle,
                    WindowExStyle = exStyle,
                    Region = PopupBlockerEngine.ClassifyWindowRegion(r),
                    IsProtected = prot,
                    IsElevated = isElevated
                });
                return true;
            }, IntPtr.Zero);
        }

        private void PopupPickerWindow_Loaded(object sender, RoutedEventArgs e)
        {
            // 用 Win32 SetWindowPos 以真实物理像素严丝合缝铺满整个多屏 VirtualScreen，
            // 彻底根治“笔记本 150% + 外接显示器 100%”等混合 DPI 缩放下副屏高亮框与裁剪错位问题。
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && _virtualScreenPx.Width > 0 && _virtualScreenPx.Height > 0)
            {
                NativeMethods.SetWindowPos(
                    hwnd,
                    NativeMethods.HWND_TOPMOST,
                    _virtualScreenPx.Left,
                    _virtualScreenPx.Top,
                    _virtualScreenPx.Width,
                    _virtualScreenPx.Height,
                    NativeMethods.SWP_SHOWWINDOW);
            }

            UpdateLayout();
            double canvasW = RootCanvas.ActualWidth > 10 ? RootCanvas.ActualWidth : ActualWidth;
            System.Drawing.Rectangle primaryPx = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
            double scaleX = canvasW / Math.Max(1, _virtualScreenPx.Width);
            double primaryCenterCanvasX = ((primaryPx.Left - _virtualScreenPx.Left) + primaryPx.Width / 2.0) * scaleX;
            double bannerW = TopGuideBanner.ActualWidth > 40 ? TopGuideBanner.ActualWidth : 600;
            Canvas.SetLeft(TopGuideBanner, Math.Max(24, primaryCenterCanvasX - bannerW / 2.0));
            Focus();

            NativeMethods.POINT cur;
            if (NativeMethods.GetCursorPos(out cur))
            {
                UpdateHighlightByPhysicalPoint(cur.X, cur.Y);
            }
        }

        private void Window_MouseMove(object sender, MouseEventArgs e)
        {
            if (_isLockedForConfirm) return;
            // 直接读取 Win32 真实物理像素坐标，与 _frozenWindows 物理 RECT 1:1 对齐，零跨屏 DPI 偏移
            NativeMethods.POINT cur;
            if (NativeMethods.GetCursorPos(out cur))
            {
                UpdateHighlightByPhysicalPoint(cur.X, cur.Y);
            }
        }

        private void UpdateHighlightByPhysicalPoint(int pxX, int pxY)
        {
            InspectedWindowInfo hit = null;
            foreach (InspectedWindowInfo w in _frozenWindows)
            {
                if (pxX >= w.Left && pxX <= w.Left + w.Width &&
                    pxY >= w.Top && pxY <= w.Top + w.Height)
                {
                    hit = w;
                    break;
                }
            }

            _hoverTarget = hit;
            if (hit == null)
            {
                HighlightBox.Visibility = Visibility.Collapsed;
                return;
            }

            double canvasW = RootCanvas.ActualWidth > 10 ? RootCanvas.ActualWidth : ActualWidth;
            double canvasH = RootCanvas.ActualHeight > 10 ? RootCanvas.ActualHeight : ActualHeight;
            double scaleX = canvasW / Math.Max(1, _virtualScreenPx.Width);
            double scaleY = canvasH / Math.Max(1, _virtualScreenPx.Height);

            Canvas.SetLeft(HighlightBox, (hit.Left - _virtualScreenPx.Left) * scaleX);
            Canvas.SetTop(HighlightBox, (hit.Top - _virtualScreenPx.Top) * scaleY);
            HighlightBox.Width = Math.Max(20, hit.Width * scaleX);
            HighlightBox.Height = Math.Max(20, hit.Height * scaleY);
            HighlightBox.Visibility = Visibility.Visible;

            if (hit.IsProtected)
            {
                HighlightBox.SetResourceReference(Border.BorderBrushProperty, "BorderStrongBrush");
                StateUnsupported.Visibility = Visibility.Visible;
                StateHoverPrompt.Visibility = Visibility.Collapsed;
                TxtUnsupportedProc.Text = string.Format("{0} ({1})", hit.ProcessName, hit.ClassName);
            }
            else
            {
                HighlightBox.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
                StateUnsupported.Visibility = Visibility.Collapsed;
                StateHoverPrompt.Visibility = Visibility.Visible;
                string privTag = (hit.IsElevated && !PrivilegeHelper.IsAdministrator()) ? " · 高权限窗口(需提权)" : "";
                TxtHoverMeta.Text = string.Format("{0} · {1} ({2}×{3}){4}",
                    hit.ProcessName, hit.RegionText, hit.Width, hit.Height, privTag);
            }
        }

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_isLockedForConfirm) return;
            if (_hoverTarget == null || _hoverTarget.IsProtected) return;

            _isLockedForConfirm = true;
            Cursor = Cursors.Arrow;
            StateHoverPrompt.Visibility = Visibility.Collapsed;

            string baseName = !string.IsNullOrEmpty(_hoverTarget.ProcessName)
                ? Path.GetFileNameWithoutExtension(_hoverTarget.ProcessName)
                : "未知程序";
            TbInlineRuleName.Text = string.Format("{0}弹窗", baseName);
            string privNote = (_hoverTarget.IsElevated && !PrivilegeHelper.IsAdministrator()) ? " · 需提权" : "";
            TxtConfirmProc.Text = string.Format("程序：{0}  |  位置：{1} ({2}×{3}){4}",
                _hoverTarget.ProcessName, _hoverTarget.RegionText, _hoverTarget.Width, _hoverTarget.Height, privNote);

            double canvasW = RootCanvas.ActualWidth > 10 ? RootCanvas.ActualWidth : ActualWidth;
            double canvasH = RootCanvas.ActualHeight > 10 ? RootCanvas.ActualHeight : ActualHeight;
            double boxLeft = Canvas.GetLeft(HighlightBox);
            double boxTop = Canvas.GetTop(HighlightBox);
            double boxW = HighlightBox.Width;
            double boxH = HighlightBox.Height;

            double cardLeft = boxLeft + (boxW - 336) / 2;
            double cardTop = boxTop + (boxH - 210) / 2;
            cardLeft = Math.Max(12, Math.Min(canvasW - 348, cardLeft));
            cardTop = Math.Max(12, Math.Min(canvasH - 224, cardTop));

            Canvas.SetLeft(InlineConfirmCard, cardLeft);
            Canvas.SetTop(InlineConfirmCard, cardTop);
            InlineConfirmCard.Visibility = Visibility.Visible;
            TbInlineRuleName.Focus();
            TbInlineRuleName.SelectAll();
        }

        private string SaveCroppedPopupSnapshot(InspectedWindowInfo target)
        {
            if (_frozenDesktopBitmap == null || target == null) return string.Empty;
            try
            {
                int cropX = Math.Max(0, target.Left - _virtualScreenPx.Left);
                int cropY = Math.Max(0, target.Top - _virtualScreenPx.Top);
                int cropW = Math.Min(target.Width, _frozenDesktopBitmap.Width - cropX);
                int cropH = Math.Min(target.Height, _frozenDesktopBitmap.Height - cropY);
                if (cropW <= 8 || cropH <= 8) return string.Empty;

                AppConfig.EnsureDirectories();
                string path = Path.Combine(AppConfig.SnapDir,
                    string.Format("shot_{0:yyyyMMdd_HHmmss_fff}.jpg", DateTime.Now));

                using (Bitmap cropped = _frozenDesktopBitmap.Clone(
                    new System.Drawing.Rectangle(cropX, cropY, cropW, cropH),
                    _frozenDesktopBitmap.PixelFormat))
                {
                    cropped.Save(path, ImageFormat.Jpeg);
                }
                return path;
            }
            catch
            {
                return string.Empty;
            }
        }

        private void BtnInlineBlock_Click(object sender, RoutedEventArgs e)
        {
            if (_hoverTarget == null) return;
            string ruleName = (TbInlineRuleName.Text ?? "").Trim();
            if (string.IsNullOrEmpty(ruleName))
                ruleName = (_hoverTarget.ProcessName ?? "自定义") + "弹窗";

            _hoverTarget.SnapshotPath = SaveCroppedPopupSnapshot(_hoverTarget);

            PopupRule rule = new PopupRule
            {
                Name = ruleName,
                GroupName = "自定义规则",
                ProcessName = _hoverTarget.ProcessName,
                ExecutablePath = _hoverTarget.ExecutablePath,
                ClassName = _hoverTarget.ClassName,
                TitleKeyword = (!string.IsNullOrWhiteSpace(_hoverTarget.Title) && _hoverTarget.Title.Length <= 16) ? _hoverTarget.Title : "",
                ExcludeTitleKeyword = "设置|登录|注册|保存|另存为|打印|退出|确认",
                Region = (_hoverTarget.Region == PopupScreenRegion.RightBottom || _hoverTarget.Region == PopupScreenRegion.RightTop)
                    ? _hoverTarget.Region
                    : PopupScreenRegion.Any,
                MaxWidth = Math.Max(_hoverTarget.Width + 120, 680),
                MaxHeight = Math.Max(_hoverTarget.Height + 120, 560),
                RequirePopupStyle = true,
                Action = (RbHideMode.IsChecked == true) ? PopupBlockAction.HideWindow : PopupBlockAction.CloseWindow,
                SnapshotPath = _hoverTarget.SnapshotPath,
                IsBuiltIn = false,
                IsEnabled = true
            };

            PickedWindow = _hoverTarget;
            QuickCreatedRule = rule;
            WantsAdvancedDialog = false;
            DialogResult = true;
            Close();
        }

        private void BtnOpenAdvanced_Click(object sender, RoutedEventArgs e)
        {
            if (_hoverTarget == null) return;
            _hoverTarget.SnapshotPath = SaveCroppedPopupSnapshot(_hoverTarget);
            PickedWindow = _hoverTarget;
            QuickCreatedRule = null;
            WantsAdvancedDialog = true;
            DialogResult = true;
            Close();
        }

        private void BtnCancelConfirm_Click(object sender, RoutedEventArgs e)
        {
            _isLockedForConfirm = false;
            InlineConfirmCard.Visibility = Visibility.Collapsed;
            StateHoverPrompt.Visibility = Visibility.Visible;
            Cursor = Cursors.Cross;
        }

        private void Window_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_isLockedForConfirm)
            {
                BtnCancelConfirm_Click(sender, null);
                return;
            }
            CancelAndExit();
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                if (_isLockedForConfirm)
                {
                    BtnCancelConfirm_Click(sender, null);
                    return;
                }
                CancelAndExit();
            }
            else if (e.Key == Key.Enter && _isLockedForConfirm)
            {
                BtnInlineBlock_Click(sender, null);
            }
        }

        private void CancelAndExit()
        {
            PickedWindow = null;
            QuickCreatedRule = null;
            DialogResult = false;
            Close();
        }

        private void PopupPickerWindow_Closed(object sender, EventArgs e)
        {
            _engine.IsPickerActive = false;
            if (_frozenDesktopBitmap != null)
            {
                _frozenDesktopBitmap.Dispose();
                _frozenDesktopBitmap = null;
            }
        }
    }
}

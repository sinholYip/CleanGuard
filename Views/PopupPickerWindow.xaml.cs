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

        private Matrix _fromDevice = Matrix.Identity;
        private Matrix _toDevice = Matrix.Identity;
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
                    Region = PopupBlockerEngine.ClassifyWindowRegion(r),
                    IsProtected = prot
                });
                return true;
            }, IntPtr.Zero);
        }

        private void PopupPickerWindow_Loaded(object sender, RoutedEventArgs e)
        {
            PresentationSource src = PresentationSource.FromVisual(this);
            if (src != null && src.CompositionTarget != null)
            {
                _fromDevice = src.CompositionTarget.TransformFromDevice;
                _toDevice = src.CompositionTarget.TransformToDevice;
            }

            System.Windows.Point tl = _fromDevice.Transform(new System.Windows.Point(_virtualScreenPx.Left, _virtualScreenPx.Top));
            System.Windows.Point br = _fromDevice.Transform(new System.Windows.Point(_virtualScreenPx.Right, _virtualScreenPx.Bottom));

            Left = tl.X;
            Top = tl.Y;
            Width = Math.Max(400, br.X - tl.X);
            Height = Math.Max(300, br.Y - tl.Y);

            Canvas.SetLeft(TopGuideBanner, Math.Max(24, (Width - 650) / 2));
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
            System.Windows.Point dip = e.GetPosition(this);
            System.Windows.Point screenDip = new System.Windows.Point(Left + dip.X, Top + dip.Y);
            System.Windows.Point px = _toDevice.Transform(screenDip);
            UpdateHighlightByPhysicalPoint((int)Math.Round(px.X), (int)Math.Round(px.Y));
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

            System.Windows.Point winTl = _fromDevice.Transform(new System.Windows.Point(hit.Left, hit.Top));
            System.Windows.Point winBr = _fromDevice.Transform(new System.Windows.Point(hit.Left + hit.Width, hit.Top + hit.Height));

            Canvas.SetLeft(HighlightBox, winTl.X - Left);
            Canvas.SetTop(HighlightBox, winTl.Y - Top);
            HighlightBox.Width = Math.Max(20, winBr.X - winTl.X);
            HighlightBox.Height = Math.Max(20, winBr.Y - winTl.Y);
            HighlightBox.Visibility = Visibility.Visible;

            if (hit.IsProtected)
            {
                HighlightBox.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(239, 68, 68));
                StateUnsupported.Visibility = Visibility.Visible;
                StateHoverPrompt.Visibility = Visibility.Collapsed;
                TxtUnsupportedProc.Text = string.Format("{0} ({1})", hit.ProcessName, hit.ClassName);
            }
            else
            {
                HighlightBox.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 152, 0));
                StateUnsupported.Visibility = Visibility.Collapsed;
                StateHoverPrompt.Visibility = Visibility.Visible;
                TxtHoverMeta.Text = string.Format("{0} · {1} ({2}x{3})",
                    hit.ProcessName, hit.RegionText, hit.Width, hit.Height);
            }
        }

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_isLockedForConfirm) return;
            if (_hoverTarget == null || _hoverTarget.IsProtected) return;

            // 进入火绒 dlg_shot 状态 2：锁定目标框，弹出就地命名与「立即拦截」面板
            _isLockedForConfirm = true;
            Cursor = Cursors.Arrow;
            StateHoverPrompt.Visibility = Visibility.Collapsed;

            string baseName = !string.IsNullOrEmpty(_hoverTarget.ProcessName)
                ? Path.GetFileNameWithoutExtension(_hoverTarget.ProcessName)
                : "未知程序";
            TbInlineRuleName.Text = string.Format("{0}弹窗", baseName);
            TxtConfirmProc.Text = string.Format("程序：{0}  |  位置：{1} ({2}x{3})",
                _hoverTarget.ProcessName, _hoverTarget.RegionText, _hoverTarget.Width, _hoverTarget.Height);

            double boxLeft = Canvas.GetLeft(HighlightBox);
            double boxTop = Canvas.GetTop(HighlightBox);
            double boxW = HighlightBox.Width;
            double boxH = HighlightBox.Height;

            double cardLeft = boxLeft + (boxW - 310) / 2;
            double cardTop = boxTop + (boxH - 185) / 2;
            cardLeft = Math.Max(12, Math.Min(Width - 325, cardLeft));
            cardTop = Math.Max(12, Math.Min(Height - 205, cardTop));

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
                Region = (_hoverTarget.Region == PopupScreenRegion.RightBottom || _hoverTarget.Region == PopupScreenRegion.RightTop)
                    ? _hoverTarget.Region
                    : PopupScreenRegion.Any,
                MaxWidth = Math.Max(_hoverTarget.Width + 120, 680),
                MaxHeight = Math.Max(_hoverTarget.Height + 120, 560),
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

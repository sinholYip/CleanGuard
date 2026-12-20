using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CleanGuard.Core
{
    public static class IconHelper
    {
        private static readonly ConcurrentDictionary<string, ImageSource> Cache =
            new ConcurrentDictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);

        private static Icon _brandTrayIcon;
        private static ImageSource _brandWpfIcon;
        private static ImageSource _fallbackAppIcon;

        public static Icon GetBrandIcon()
        {
            if (_brandTrayIcon != null) return _brandTrayIcon;

            // 4x 超采样绘制极简黑白圆角盾徽，缩放至 64x64 保证任务栏与托盘边缘锐利无锯齿
            using (Bitmap hiRes = new Bitmap(256, 256, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (Bitmap finalBmp = new Bitmap(64, 64, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(hiRes))
                {
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.Clear(System.Drawing.Color.Transparent);

                    // 深黑圆角方形底座 (#0A0A0B) + 精细浅灰外描边（确保深色任务栏上也清晰可辨）
                    using (GraphicsPath bg = CreateRoundedRect(16, 16, 224, 224, 52))
                    {
                        using (SolidBrush fill = new SolidBrush(System.Drawing.Color.FromArgb(255, 10, 10, 11)))
                        {
                            g.FillPath(fill, bg);
                        }
                        using (System.Drawing.Pen ring = new System.Drawing.Pen(System.Drawing.Color.FromArgb(230, 255, 255, 255), 8f))
                        {
                            g.DrawPath(ring, bg);
                        }
                    }

                    // 中心极简白色几何盾形轮廓
                    using (GraphicsPath shield = new GraphicsPath())
                    {
                        shield.AddLine(128, 54, 186, 76);
                        shield.AddLine(186, 76, 186, 132);
                        shield.AddBezier(186, 168, 164, 194, 138, 206, 128, 210);
                        shield.AddBezier(118, 206, 92, 194, 70, 168, 70, 132);
                        shield.AddLine(70, 132, 70, 76);
                        shield.CloseFigure();

                        using (System.Drawing.Pen sp = new System.Drawing.Pen(System.Drawing.Color.White, 13f))
                        {
                            sp.LineJoin = LineJoin.Round;
                            g.DrawPath(sp, shield);
                        }
                    }

                    // 中心利落对勾
                    using (System.Drawing.Pen checkPen = new System.Drawing.Pen(System.Drawing.Color.White, 15f))
                    {
                        checkPen.StartCap = LineCap.Round;
                        checkPen.EndCap = LineCap.Round;
                        checkPen.LineJoin = LineJoin.Round;
                        g.DrawLines(checkPen, new PointF[]
                        {
                            new PointF(100, 131),
                            new PointF(120, 151),
                            new PointF(158, 108)
                        });
                    }
                }

                using (Graphics gOut = Graphics.FromImage(finalBmp))
                {
                    gOut.SmoothingMode = SmoothingMode.HighQuality;
                    gOut.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    gOut.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    gOut.Clear(System.Drawing.Color.Transparent);
                    gOut.DrawImage(hiRes, new Rectangle(0, 0, 64, 64));
                }

                IntPtr hIcon = finalBmp.GetHicon();
                try
                {
                    using (Icon temp = Icon.FromHandle(hIcon))
                    {
                        _brandTrayIcon = (Icon)temp.Clone();
                    }
                }
                finally
                {
                    NativeMethods.DeleteObject(hIcon);
                }
            }

            return _brandTrayIcon;
        }

        public static ImageSource GetBrandImageSource()
        {
            if (_brandWpfIcon != null) return _brandWpfIcon;
            Icon icon = GetBrandIcon();
            ImageSource src = Imaging.CreateBitmapSourceFromHIcon(
                icon.Handle,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            _brandWpfIcon = src;
            return _brandWpfIcon;
        }

        /// <summary>
        /// 找不到可执行文件图标时的极简单色占位图标（替代旧版直接复用盾牌图标的违和效果）
        /// </summary>
        public static ImageSource GetFallbackAppIcon()
        {
            if (_fallbackAppIcon != null) return _fallbackAppIcon;

            using (Bitmap bmp = new Bitmap(64, 64, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.Clear(System.Drawing.Color.Transparent);

                    using (GraphicsPath box = CreateRoundedRect(10, 12, 44, 40, 8))
                    using (System.Drawing.Pen pen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(255, 82, 82, 91), 3.6f))
                    {
                        g.DrawPath(pen, box);
                        g.DrawLine(pen, 10, 24, 54, 24);
                    }

                    using (SolidBrush dot = new SolidBrush(System.Drawing.Color.FromArgb(255, 82, 82, 91)))
                    {
                        g.FillEllipse(dot, 16, 16, 4, 4);
                        g.FillEllipse(dot, 23, 16, 4, 4);
                    }
                }

                _fallbackAppIcon = BitmapToFrozenImageSource(bmp);
            }

            return _fallbackAppIcon;
        }

        public static ImageSource GetFileIcon(string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return GetFallbackAppIcon();
            string exePath = PrivilegeHelper.ExtractExecutableFromCommand(rawPath);
            if (string.IsNullOrWhiteSpace(exePath)) return GetFallbackAppIcon();

            ImageSource cached;
            if (Cache.TryGetValue(exePath, out cached))
                return cached;

            try
            {
                if (File.Exists(exePath))
                {
                    string selfPath = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
                    if (!string.IsNullOrEmpty(selfPath) &&
                        string.Equals(Path.GetFullPath(exePath), Path.GetFullPath(selfPath), StringComparison.OrdinalIgnoreCase))
                    {
                        ImageSource brand = GetBrandImageSource();
                        Cache[exePath] = brand;
                        return brand;
                    }

                    using (Icon ico = Icon.ExtractAssociatedIcon(exePath))
                    {
                        if (ico != null)
                        {
                            using (Bitmap srcBmp = ico.ToBitmap())
                            {
                                ImageSource img = BitmapToFrozenImageSource(srcBmp);
                                Cache[exePath] = img;
                                return img;
                            }
                        }
                    }
                }
            }
            catch { }

            return GetFallbackAppIcon();
        }

        private static ImageSource BitmapToFrozenImageSource(Bitmap bmp)
        {
            IntPtr hBitmap = bmp.GetHbitmap();
            try
            {
                BitmapSource src = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    IntPtr.Zero,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            finally
            {
                NativeMethods.DeleteObject(hBitmap);
            }
        }

        private static GraphicsPath CreateRoundedRect(float x, float y, float w, float h, float r)
        {
            GraphicsPath path = new GraphicsPath();
            float d = r * 2f;
            path.AddArc(x, y, d, d, 180, 90);
            path.AddArc(x + w - d, y, d, d, 270, 90);
            path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            path.AddArc(x, y + h - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}

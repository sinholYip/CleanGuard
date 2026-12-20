using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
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

        public static Icon GetBrandIcon()
        {
            if (_brandTrayIcon != null) return _brandTrayIcon;

            using (Bitmap bmp = new Bitmap(64, 64))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(System.Drawing.Color.Transparent);

                    // 盾牌轮廓 (火绒暖橙渐变风格)
                    using (GraphicsPath shield = new GraphicsPath())
                    {
                        PointF[] pts = new PointF[]
                        {
                            new PointF(32, 4),
                            new PointF(56, 13),
                            new PointF(54, 35),
                            new PointF(32, 59),
                            new PointF(10, 35),
                            new PointF(8, 13)
                        };
                        shield.AddPolygon(pts);

                        using (System.Drawing.Drawing2D.LinearGradientBrush brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                            new Rectangle(0, 0, 64, 64),
                            System.Drawing.Color.FromArgb(255, 255, 167, 38),
                            System.Drawing.Color.FromArgb(255, 239, 108, 0),
                            LinearGradientMode.Vertical))
                        {
                            g.FillPath(brush, shield);
                        }

                        using (System.Drawing.Pen borderPen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(220, 255, 255, 255), 2.2f))
                        {
                            g.DrawPath(borderPen, shield);
                        }
                    }

                    // 盾心对勾闪电净卫标志
                    using (System.Drawing.Pen checkPen = new System.Drawing.Pen(System.Drawing.Color.White, 5.5f))
                    {
                        checkPen.StartCap = LineCap.Round;
                        checkPen.EndCap = LineCap.Round;
                        checkPen.LineJoin = LineJoin.Round;
                        g.DrawLines(checkPen, new PointF[]
                        {
                            new PointF(21, 32),
                            new PointF(29, 40),
                            new PointF(44, 23)
                        });
                    }
                }

                IntPtr hIcon = bmp.GetHicon();
                using (Icon temp = Icon.FromHandle(hIcon))
                {
                    _brandTrayIcon = (Icon)temp.Clone();
                }
                NativeMethods.DeleteObject(hIcon);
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

        public static ImageSource GetFileIcon(string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return GetBrandImageSource();
            string exePath = PrivilegeHelper.ExtractExecutableFromCommand(rawPath);
            if (string.IsNullOrWhiteSpace(exePath)) return GetBrandImageSource();

            ImageSource cached;
            if (Cache.TryGetValue(exePath, out cached))
                return cached;

            try
            {
                if (File.Exists(exePath))
                {
                    using (Icon ico = Icon.ExtractAssociatedIcon(exePath))
                    {
                        if (ico != null)
                        {
                            ImageSource img = Imaging.CreateBitmapSourceFromHIcon(
                                ico.Handle,
                                Int32Rect.Empty,
                                BitmapSizeOptions.FromWidthAndHeight(32, 32));
                            img.Freeze();
                            Cache[exePath] = img;
                            return img;
                        }
                    }
                }
            }
            catch { }

            return GetBrandImageSource();
        }
    }
}

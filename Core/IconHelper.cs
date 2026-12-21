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

            try
            {
                System.Windows.Resources.StreamResourceInfo sri = Application.GetResourceStream(
                    new Uri("pack://application:,,,/Assets/app_icon.ico", UriKind.Absolute));
                if (sri != null && sri.Stream != null)
                {
                    using (Stream st = sri.Stream)
                    using (Icon loaded = new Icon(st, new System.Drawing.Size(32, 32)))
                    {
                        _brandTrayIcon = (Icon)loaded.Clone();
                        return _brandTrayIcon;
                    }
                }
            }
            catch { }

            try
            {
                string selfPath = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
                if (!string.IsNullOrEmpty(selfPath) && File.Exists(selfPath))
                {
                    using (Icon assoc = Icon.ExtractAssociatedIcon(selfPath))
                    {
                        if (assoc != null)
                        {
                            _brandTrayIcon = (Icon)assoc.Clone();
                            return _brandTrayIcon;
                        }
                    }
                }
            }
            catch { }

            _brandTrayIcon = (Icon)SystemIcons.Application.Clone();
            return _brandTrayIcon;
        }

        public static ImageSource GetBrandImageSource()
        {
            if (_brandWpfIcon != null) return _brandWpfIcon;
            try
            {
                BitmapImage bi = new BitmapImage();
                bi.BeginInit();
                bi.UriSource = new Uri("pack://application:,,,/Assets/app_icon.png", UriKind.Absolute);
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.EndInit();
                bi.Freeze();
                _brandWpfIcon = bi;
                return _brandWpfIcon;
            }
            catch
            {
                Icon icon = GetBrandIcon();
                ImageSource src = Imaging.CreateBitmapSourceFromHIcon(
                    icon.Handle,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                _brandWpfIcon = src;
                return _brandWpfIcon;
            }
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

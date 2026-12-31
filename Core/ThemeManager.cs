using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace CleanGuard.Core
{
    public static class ThemeManager
    {
        private static bool _listening;
        public static bool IsEffectiveDark { get; private set; }
        public static bool IsBackdropSupported { get; private set; }
        public static bool IsBackdropActive { get; private set; }
        public static int EffectiveBackdropDwmType { get; private set; }

        public static event Action ThemeChanged;

        static ThemeManager()
        {
            IsBackdropSupported = DetectWin11BackdropSupport();
            IsEffectiveDark = true;
            EffectiveBackdropDwmType = NativeMethods.DWMSBT_MAINWINDOW;
        }

        public static void Initialize()
        {
            if (!_listening)
            {
                _listening = true;
                SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
            }
            ApplyCurrentSettings();
        }

        public static void Shutdown()
        {
            if (_listening)
            {
                _listening = false;
                try { SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged; } catch { }
            }
        }

        private static void SystemEvents_UserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            // 监听系统深浅色切换、系统强调色变更与高对比度切换
            if (e.Category != UserPreferenceCategory.General &&
                e.Category != UserPreferenceCategory.Color &&
                e.Category != UserPreferenceCategory.Accessibility)
                return;

            Application app = Application.Current;
            if (app != null && app.Dispatcher != null)
            {
                app.Dispatcher.BeginInvoke(new Action(ApplyCurrentSettings));
            }
        }

        public static bool IsSystemDarkTheme()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false))
                {
                    if (key != null)
                    {
                        object val = key.GetValue("AppsUseLightTheme");
                        if (val != null) return Convert.ToInt32(val) == 0;
                    }
                }
            }
            catch { }
            return true;
        }

        public static bool IsSystemTransparencyEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false))
                {
                    if (key != null)
                    {
                        object val = key.GetValue("EnableTransparency");
                        if (val != null) return Convert.ToInt32(val) != 0;
                    }
                }
            }
            catch { }
            return true;
        }

        private static bool DetectWin11BackdropSupport()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", false))
                {
                    if (key != null)
                    {
                        string buildStr = Convert.ToString(key.GetValue("CurrentBuildNumber") ?? "0");
                        int build;
                        if (int.TryParse(buildStr, out build))
                        {
                            return build >= 22621; // Windows 11 22H2+ 支持完整 DWMWA_SYSTEMBACKDROP_TYPE
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        public static int ParseBackdropType(string material)
        {
            if (string.IsNullOrWhiteSpace(material)) return NativeMethods.DWMSBT_MAINWINDOW;
            if (string.Equals(material, "None", StringComparison.OrdinalIgnoreCase)) return NativeMethods.DWMSBT_NONE;
            if (string.Equals(material, "Acrylic", StringComparison.OrdinalIgnoreCase)) return NativeMethods.DWMSBT_TRANSIENTWINDOW;
            if (string.Equals(material, "MicaAlt", StringComparison.OrdinalIgnoreCase)) return NativeMethods.DWMSBT_TABBEDWINDOW;
            return NativeMethods.DWMSBT_MAINWINDOW;
        }

        private static void ReadSystemAccentPalette(bool dark, out Color accent, out Color accentText)
        {
            // 默认 Win11 系统蓝回退值
            accent = dark ? Color.FromRgb(96, 205, 255) : Color.FromRgb(0, 103, 192);
            accentText = dark ? Color.FromRgb(153, 235, 255) : Color.FromRgb(0, 95, 184);

            try
            {
                // 优先读取 Windows 11 原生 7 阶 AccentPalette (Light3=0, Light2=1, Light1=2, Base=3, Dark1=4, Dark2=5, Dark3=6)
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent", false))
                {
                    if (key != null)
                    {
                        byte[] pal = key.GetValue("AccentPalette") as byte[];
                        if (pal != null && pal.Length >= 28)
                        {
                            if (dark)
                            {
                                // WinUI 3 Dark: AccentFillColorDefault = Light2 (idx 1), AccentTextFillColorPrimary = Light3 (idx 0)
                                accent = Color.FromRgb(pal[4], pal[5], pal[6]);
                                accentText = Color.FromRgb(pal[0], pal[1], pal[2]);
                                return;
                            }
                            else
                            {
                                // WinUI 3 Light: AccentFillColorDefault = Dark1 (idx 4), AccentTextFillColorPrimary = Dark2 (idx 5)
                                accent = Color.FromRgb(pal[16], pal[17], pal[18]);
                                accentText = Color.FromRgb(pal[20], pal[21], pal[22]);
                                return;
                            }
                        }
                    }
                }
            }
            catch { }

            try
            {
                // 备选读取 DWM AccentColor (ABGR)
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM", false))
                {
                    if (key != null)
                    {
                        object val = key.GetValue("AccentColor");
                        if (val != null)
                        {
                            uint abgr = unchecked((uint)Convert.ToInt32(val));
                            byte r = (byte)(abgr & 0xFF);
                            byte g = (byte)((abgr >> 8) & 0xFF);
                            byte b = (byte)((abgr >> 16) & 0xFF);
                            accent = Color.FromRgb(r, g, b);
                            accentText = accent;
                        }
                    }
                }
            }
            catch { }
        }

        private static Color ComputeTextOnAccent(Color accent)
        {
            double luma = 0.299 * accent.R + 0.587 * accent.G + 0.114 * accent.B;
            return luma > 145.0 ? Color.FromRgb(0, 0, 0) : Color.FromRgb(255, 255, 255);
        }

        public static void ApplyCurrentSettings()
        {
            string mode = (AppConfig.Current != null && !string.IsNullOrWhiteSpace(AppConfig.Current.ThemeMode))
                ? AppConfig.Current.ThemeMode
                : "System";
            string material = (AppConfig.Current != null && !string.IsNullOrWhiteSpace(AppConfig.Current.BackdropMaterial))
                ? AppConfig.Current.BackdropMaterial
                : "Mica";

            bool dark;
            if (string.Equals(mode, "Light", StringComparison.OrdinalIgnoreCase)) dark = false;
            else if (string.Equals(mode, "Dark", StringComparison.OrdinalIgnoreCase)) dark = true;
            else dark = IsSystemDarkTheme();

            int dwmType = ParseBackdropType(material);
            bool useBackdrop = IsBackdropSupported &&
                               IsSystemTransparencyEnabled() &&
                               !SystemParameters.HighContrast &&
                               dwmType != NativeMethods.DWMSBT_NONE;

            IsEffectiveDark = dark;
            EffectiveBackdropDwmType = useBackdrop ? dwmType : NativeMethods.DWMSBT_NONE;
            IsBackdropActive = useBackdrop;

            UpdateApplicationResources(dark, useBackdrop, dwmType);
            ApplyToAllOpenWindows();

            Action handler = ThemeChanged;
            if (handler != null) handler();
        }

        public static void ApplyToWindow(Window window)
        {
            if (window == null) return;
            if (window.AllowsTransparency) return;

            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            bool isCustomChrome = System.Windows.Shell.WindowChrome.GetWindowChrome(window) != null;
            bool backdropApplied = NativeMethods.ApplyWin11Backdrop(
                hwnd,
                IsEffectiveDark,
                EffectiveBackdropDwmType,
                IsBackdropActive,
                isCustomChrome);

            HwndSource src = HwndSource.FromHwnd(hwnd);
            if (src != null && src.CompositionTarget != null)
            {
                if (backdropApplied)
                {
                    src.CompositionTarget.BackgroundColor = Colors.Transparent;
                    window.Background = Brushes.Transparent;
                }
                else
                {
                    bool isMicaAlt = EffectiveBackdropDwmType == NativeMethods.DWMSBT_TABBEDWINDOW;
                    Color solid = IsEffectiveDark
                        ? (isMicaAlt ? Color.FromRgb(10, 10, 10) : Color.FromRgb(32, 32, 32))
                        : (isMicaAlt ? Color.FromRgb(218, 218, 218) : Color.FromRgb(243, 243, 243));
                    src.CompositionTarget.BackgroundColor = solid;
                    window.Background = MakeBrush(solid);
                }
            }
        }

        public static void ApplyToAllOpenWindows()
        {
            Application app = Application.Current;
            if (app == null) return;
            foreach (Window w in app.Windows)
            {
                try { ApplyToWindow(w); } catch { }
            }
        }

        private static void UpdateApplicationResources(bool dark, bool useBackdrop, int dwmType)
        {
            Application app = Application.Current;
            if (app == null || app.Resources == null) return;

            ResourceDictionary res = app.Resources;

            Color accent;
            Color accentText;
            ReadSystemAccentPalette(dark, out accent, out accentText);
            Color accentHover = Color.FromArgb(230, accent.R, accent.G, accent.B);
            Color accentPressed = Color.FromArgb(204, accent.R, accent.G, accent.B);
            Color accentTintBg = Color.FromArgb(dark ? (byte)38 : (byte)30, accent.R, accent.G, accent.B);
            Color accentTintBorder = Color.FromArgb(dark ? (byte)82 : (byte)70, accent.R, accent.G, accent.B);
            Color textOnAccent = ComputeTextOnAccent(accent);

            bool isMicaAlt = dwmType == NativeMethods.DWMSBT_TABBEDWINDOW;

            // 系统强调色动态令牌
            res["AccentBrush"] = MakeBrush(accent);
            res["AccentHoverBrush"] = MakeBrush(accentHover);
            res["AccentPressedBrush"] = MakeBrush(accentPressed);
            res["AccentTextBrush"] = MakeBrush(accentText);
            res["AccentTintBgBrush"] = MakeBrush(accentTintBg);
            res["AccentTintBorderBrush"] = MakeBrush(accentTintBorder);
            res["TextOnAccentBrush"] = MakeBrush(textOnAccent);
            res["InkBlackBrush"] = MakeBrush(accent);
            res["InkHoverBrush"] = MakeBrush(accentHover);
            res["InkPressedBrush"] = MakeBrush(accentPressed);
            res["HeroAccentLineBrush"] = MakeBrush(accent);
            res["InverseTextBrush"] = MakeBrush(textOnAccent);

            if (dark)
            {
                // WinUI 3 官方 Dark 材质分层令牌 (Common_themeresources_any.xaml)
                string solidFallback = isMicaAlt ? "#0A0A0A" : "#202020";
                SetBrush(res, "WinBgBrush", useBackdrop ? "#00000000" : solidFallback);
                SetBrush(res, "WinSolidBgBrush", solidFallback);
                SetBrush(res, "SidebarPaneBrush", useBackdrop ? "#00000000" : solidFallback);
                // LayerFillColorDefault (#4C3A3A3A) / LayerOnMicaBaseAlt (#733A3A3A)
                SetBrush(res, "ContentLayerBrush", useBackdrop ? (isMicaAlt ? "#733A3A3A" : "#4C3A3A3A") : "#272727");
                // CardBackgroundFillColorDefault (#0DFFFFFF)
                SetBrush(res, "CardBgBrush", useBackdrop ? "#0DFFFFFF" : "#2C2C2C");
                SetBrush(res, "CardSubtleBrush", useBackdrop ? "#08FFFFFF" : "#262626");
                SetBrush(res, "SurfaceSubtleBrush", useBackdrop ? "#0FFFFFFF" : "#323232");
                // ControlFillColorDefault / Secondary / Tertiary
                SetBrush(res, "ControlBgBrush", useBackdrop ? "#0FFFFFFF" : "#2D2D2D");
                SetBrush(res, "ControlHoverBrush", useBackdrop ? "#15FFFFFF" : "#373737");
                SetBrush(res, "ControlPressedBrush", useBackdrop ? "#08FFFFFF" : "#252525");
                // CardStrokeColorDefault (#19000000) & ControlStrokeColorDefault (#12FFFFFF)
                SetBrush(res, "CardStrokeBrush", "#19000000");
                SetBrush(res, "ControlBorderBrush", "#12FFFFFF");
                SetBrush(res, "BorderLightBrush", "#19000000");
                SetBrush(res, "BorderStrongBrush", "#1EFFFFFF");
                SetBrush(res, "DividerBrush", "#15FFFFFF");
                SetBrush(res, "PopupBgBrush", "#F52C2C2C");
                SetBrush(res, "ModalSurfaceBrush", "#F52C2C2C");
                SetBrush(res, "OverlayBgBrush", "#8C000000");

                // WinUI 3 ControlElevationBorderBrush & AccentControlElevationBorderBrush
                res["ControlElevationBorderBrush"] = MakeVerticalGradient(
                    Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF),
                    0.12);
                res["AccentControlElevationBorderBrush"] = MakeVerticalGradient(
                    Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0x24, 0x00, 0x00, 0x00),
                    0.88);

                SetBrush(res, "TextPrimaryBrush", "#FFFFFF");
                SetBrush(res, "TextBodyBrush", "#E6FFFFFF");
                SetBrush(res, "TextSecondaryBrush", "#C5FFFFFF");
                SetBrush(res, "TextMutedBrush", "#8AFFFFFF");
                SetBrush(res, "ToggleOffBorderBrush", "#8CFFFFFF");
                SetBrush(res, "ToggleOffThumbBrush", "#C5FFFFFF");
                SetBrush(res, "InputFocusedBgBrush", "#B31E1E1E");

                SetBrush(res, "SuccessBrush", "#6CCB5F");
                SetBrush(res, "SuccessBgBrush", "#246CCB5F");
                SetBrush(res, "WarningBrush", "#FCE100");
                SetBrush(res, "WarningBgBrush", "#33FCE100");
                SetBrush(res, "DangerBrush", "#FF99A4");
                SetBrush(res, "DangerBgBrush", "#33FF99A4");

                SetBrush(res, "NavHoverBrush", "#0FFFFFFF");
                SetBrush(res, "NavSelectedBrush", "#14FFFFFF");
                SetBrush(res, "ScrollThumbBrush", "#55FFFFFF");
                SetBrush(res, "ScrollThumbHoverBrush", "#88FFFFFF");

                SetBrush(res, "SidebarBgBrush", useBackdrop ? "#00000000" : solidFallback);
                SetBrush(res, "PageBgBrush", useBackdrop ? "#00000000" : solidFallback);
                SetBrush(res, "TacticalGridBrush", useBackdrop ? "#00000000" : solidFallback);
            }
            else
            {
                // WinUI 3 官方 Light 材质分层令牌 (Common_themeresources_any.xaml)
                string solidFallback = isMicaAlt ? "#DADADA" : "#F3F3F3";
                SetBrush(res, "WinBgBrush", useBackdrop ? "#00FFFFFF" : solidFallback);
                SetBrush(res, "WinSolidBgBrush", solidFallback);
                SetBrush(res, "SidebarPaneBrush", useBackdrop ? "#00FFFFFF" : solidFallback);
                // LayerFillColorDefault (#80FFFFFF) / LayerOnMicaBaseAlt (#B3FFFFFF)
                SetBrush(res, "ContentLayerBrush", useBackdrop ? (isMicaAlt ? "#B3FFFFFF" : "#80FFFFFF") : "#F9F9F9");
                // CardBackgroundFillColorDefault (#B3FFFFFF)
                SetBrush(res, "CardBgBrush", useBackdrop ? "#B3FFFFFF" : "#FFFFFF");
                SetBrush(res, "CardSubtleBrush", useBackdrop ? "#80FFFFFF" : "#F5F5F5");
                SetBrush(res, "SurfaceSubtleBrush", useBackdrop ? "#0A000000" : "#EFEFEF");
                // ControlFillColorDefault / Secondary / Tertiary
                SetBrush(res, "ControlBgBrush", useBackdrop ? "#B3FFFFFF" : "#FFFFFF");
                SetBrush(res, "ControlHoverBrush", useBackdrop ? "#80F9F9F9" : "#F6F6F6");
                SetBrush(res, "ControlPressedBrush", useBackdrop ? "#4DF9F9F9" : "#EAEAEA");
                // CardStrokeColorDefault (#0F000000) & ControlStrokeColorDefault (#0F000000)
                SetBrush(res, "CardStrokeBrush", "#0F000000");
                SetBrush(res, "ControlBorderBrush", "#0F000000");
                SetBrush(res, "BorderLightBrush", "#0F000000");
                SetBrush(res, "BorderStrongBrush", "#24000000");
                SetBrush(res, "DividerBrush", "#0F000000");
                SetBrush(res, "PopupBgBrush", "#F7FCFCFC");
                SetBrush(res, "ModalSurfaceBrush", "#F7FCFCFC");
                SetBrush(res, "OverlayBgBrush", "#55000000");

                // WinUI 3 ControlElevationBorderBrush & AccentControlElevationBorderBrush
                res["ControlElevationBorderBrush"] = MakeVerticalGradient(
                    Color.FromArgb(0x0F, 0x00, 0x00, 0x00),
                    Color.FromArgb(0x29, 0x00, 0x00, 0x00),
                    0.88);
                res["AccentControlElevationBorderBrush"] = MakeVerticalGradient(
                    Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0x66, 0x00, 0x00, 0x00),
                    0.88);

                SetBrush(res, "TextPrimaryBrush", "#E4000000");
                SetBrush(res, "TextBodyBrush", "#C8000000");
                SetBrush(res, "TextSecondaryBrush", "#9E000000");
                SetBrush(res, "TextMutedBrush", "#72000000");
                SetBrush(res, "ToggleOffBorderBrush", "#8A000000");
                SetBrush(res, "ToggleOffThumbBrush", "#9E000000");
                SetBrush(res, "InputFocusedBgBrush", "#FFFFFFFF");

                SetBrush(res, "SuccessBrush", "#0F7B0F");
                SetBrush(res, "SuccessBgBrush", "#DFF6DD");
                SetBrush(res, "WarningBrush", "#9D5D00");
                SetBrush(res, "WarningBgBrush", "#FFF4CE");
                SetBrush(res, "DangerBrush", "#C42B1C");
                SetBrush(res, "DangerBgBrush", "#FDE7E9");

                SetBrush(res, "NavHoverBrush", "#0A000000");
                SetBrush(res, "NavSelectedBrush", "#0F000000");
                SetBrush(res, "ScrollThumbBrush", "#44000000");
                SetBrush(res, "ScrollThumbHoverBrush", "#66000000");

                SetBrush(res, "SidebarBgBrush", useBackdrop ? "#00FFFFFF" : solidFallback);
                SetBrush(res, "PageBgBrush", useBackdrop ? "#00FFFFFF" : solidFallback);
                SetBrush(res, "TacticalGridBrush", useBackdrop ? "#00FFFFFF" : solidFallback);
            }
        }

        private static LinearGradientBrush MakeVerticalGradient(Color top, Color bottom, double stopOffset)
        {
            LinearGradientBrush lgb = new LinearGradientBrush();
            lgb.StartPoint = new Point(0, 0);
            lgb.EndPoint = new Point(0, 1);
            lgb.GradientStops.Add(new GradientStop(top, 0.0));
            lgb.GradientStops.Add(new GradientStop(top, stopOffset));
            lgb.GradientStops.Add(new GradientStop(bottom, 1.0));
            lgb.Freeze();
            return lgb;
        }

        private static void SetBrush(ResourceDictionary res, string key, string hex)
        {
            Color c = (Color)ColorConverter.ConvertFromString(hex);
            res[key] = MakeBrush(c);
        }

        private static SolidColorBrush MakeBrush(Color c)
        {
            SolidColorBrush b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
    }
}

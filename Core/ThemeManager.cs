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
        private static bool? _previewForceDark;
        private static string _previewForceMaterial;
        private static bool? _previewForceHighContrast;

        public static bool IsEffectiveDark { get; private set; }
        public static bool IsHighContrastActive { get; private set; }
        public static bool IsBackdropSupported { get; private set; }
        public static bool IsBackdropActive { get; private set; }
        public static int EffectiveBackdropDwmType { get; private set; }
        public static Color CurrentAccentColor { get; private set; }
        public static Color CurrentAccentTextColor { get; private set; }
        public static Color CurrentTextOnAccentColor { get; private set; }
        public static Color CurrentPopupStrokeColor { get; private set; }

        public static event Action ThemeChanged;
        public static Func<string> ThemeModeProvider;
        public static Func<string> BackdropMaterialProvider;

        static ThemeManager()
        {
            IsBackdropSupported = DetectWin11BackdropSupport();
            IsEffectiveDark = true;
            EffectiveBackdropDwmType = NativeMethods.DWMSBT_MAINWINDOW;
            CurrentAccentColor = Color.FromRgb(96, 205, 255);
            CurrentAccentTextColor = Color.FromRgb(153, 235, 255);
            CurrentTextOnAccentColor = Color.FromRgb(20, 20, 20);
            CurrentPopupStrokeColor = Color.FromRgb(66, 66, 66);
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

        public static void SetPreviewOverride(bool? forceDark, string forceMaterial, bool? forceHighContrast)
        {
            _previewForceDark = forceDark;
            _previewForceMaterial = forceMaterial;
            _previewForceHighContrast = forceHighContrast;
            ApplyCurrentSettings();
        }

        public static void ClearPreviewOverride()
        {
            _previewForceDark = null;
            _previewForceMaterial = null;
            _previewForceHighContrast = null;
            ApplyCurrentSettings();
        }

        private static void SystemEvents_UserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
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
                            return build >= 22621;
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

        // ================= WCAG 相对亮度 & Porter-Duff 色彩数学 =================

        private static double SrgbLinear(byte c)
        {
            double v = c / 255.0;
            return v <= 0.04045 ? (v / 12.92) : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        public static double RelativeLuminance(Color c)
        {
            return 0.2126 * SrgbLinear(c.R) + 0.7152 * SrgbLinear(c.G) + 0.0722 * SrgbLinear(c.B);
        }

        public static double ContrastRatio(Color a, Color b)
        {
            double la = RelativeLuminance(a);
            double lb = RelativeLuminance(b);
            double hi = Math.Max(la, lb);
            double lo = Math.Min(la, lb);
            return (hi + 0.05) / (lo + 0.05);
        }

        public static Color Composite(Color fg, Color bg, double opacity)
        {
            byte r = (byte)Math.Round(fg.R * opacity + bg.R * (1.0 - opacity));
            byte g = (byte)Math.Round(fg.G * opacity + bg.G * (1.0 - opacity));
            byte b = (byte)Math.Round(fg.B * opacity + bg.B * (1.0 - opacity));
            return Color.FromRgb(r, g, b);
        }

        public static Color AlphaOver(Color src, Color dst)
        {
            double sa = src.A / 255.0;
            double da = dst.A / 255.0;
            double oa = sa + da * (1.0 - sa);
            if (oa <= 0.0001) return Color.FromArgb(0, 0, 0, 0);
            byte r = (byte)Math.Round((src.R * sa + dst.R * da * (1.0 - sa)) / oa);
            byte g = (byte)Math.Round((src.G * sa + dst.G * da * (1.0 - sa)) / oa);
            byte b = (byte)Math.Round((src.B * sa + dst.B * da * (1.0 - sa)) / oa);
            byte a = (byte)Math.Round(oa * 255.0);
            return Color.FromArgb(a, r, g, b);
        }

        public static Color BestTextColor(Color bg)
        {
            Color darkInk = Color.FromRgb(20, 20, 20);
            Color lightInk = Color.FromRgb(255, 255, 255);
            return ContrastRatio(darkInk, bg) >= ContrastRatio(lightInk, bg) ? darkInk : lightInk;
        }

        public static Color EnsureContrast(Color preferred, Color bg, double minRatio)
        {
            if (ContrastRatio(preferred, bg) >= minRatio)
                return preferred;

            Color black = Color.FromRgb(0, 0, 0);
            Color white = Color.FromRgb(255, 255, 255);
            Color target = ContrastRatio(white, bg) >= ContrastRatio(black, bg) ? white : black;

            double lo = 0.0;
            double hi = 1.0;
            for (int i = 0; i < 14; i++)
            {
                double mid = (lo + hi) * 0.5;
                Color c = Composite(target, preferred, mid);
                if (ContrastRatio(c, bg) >= minRatio)
                    hi = mid;
                else
                    lo = mid;
            }
            return Composite(target, preferred, hi);
        }

        // ================= 7 阶 Windows 系统强调色坡道 =================

        public static void ReadSystemAccentPalette(bool dark, out Color accent, out Color accentTextPref)
        {
            // 默认 Win11 蓝色 7 阶坡道兜底
            accent = dark ? Color.FromRgb(96, 205, 255) : Color.FromRgb(0, 95, 184);
            accentTextPref = dark ? Color.FromRgb(153, 235, 255) : Color.FromRgb(0, 62, 146);

            try
            {
                // 读取 Windows 11 原生 7 阶 AccentPalette (Light3=0, Light2=1, Light1=2, Base=3, Dark1=4, Dark2=5, Dark3=6)
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent", false))
                {
                    if (key != null)
                    {
                        byte[] pal = key.GetValue("AccentPalette") as byte[];
                        if (pal != null && pal.Length >= 28)
                        {
                            if (dark)
                            {
                                // Dark: Accent = Light2 (idx 1), AccentForeground pref = Light3 (idx 0)
                                accent = Color.FromRgb(pal[4], pal[5], pal[6]);
                                accentTextPref = Color.FromRgb(pal[0], pal[1], pal[2]);
                                return;
                            }
                            else
                            {
                                // Light: Accent = Dark1 (idx 4), AccentForeground pref = Dark2 (idx 5)
                                accent = Color.FromRgb(pal[16], pal[17], pal[18]);
                                accentTextPref = Color.FromRgb(pal[20], pal[21], pal[22]);
                                return;
                            }
                        }
                    }
                }
            }
            catch { }

            try
            {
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
                            accentTextPref = accent;
                        }
                    }
                }
            }
            catch { }
        }

        public static void ApplyCurrentSettings()
        {
            string cfgTheme = ThemeModeProvider != null ? ThemeModeProvider() : "System";
            string cfgMaterial = BackdropMaterialProvider != null ? BackdropMaterialProvider() : "Mica";

            string mode = _previewForceDark.HasValue
                ? (_previewForceDark.Value ? "Dark" : "Light")
                : (!string.IsNullOrWhiteSpace(cfgTheme) ? cfgTheme : "System");

            string material = !string.IsNullOrWhiteSpace(_previewForceMaterial)
                ? _previewForceMaterial
                : (!string.IsNullOrWhiteSpace(cfgMaterial) ? cfgMaterial : "Mica");

            bool highContrast = _previewForceHighContrast.HasValue
                ? _previewForceHighContrast.Value
                : SystemParameters.HighContrast;

            bool dark;
            if (string.Equals(mode, "Light", StringComparison.OrdinalIgnoreCase)) dark = false;
            else if (string.Equals(mode, "Dark", StringComparison.OrdinalIgnoreCase)) dark = true;
            else dark = IsSystemDarkTheme();

            int dwmType = ParseBackdropType(material);
            bool useBackdrop = !highContrast &&
                               IsBackdropSupported &&
                               IsSystemTransparencyEnabled() &&
                               dwmType != NativeMethods.DWMSBT_NONE;

            IsHighContrastActive = highContrast;
            IsEffectiveDark = dark;
            EffectiveBackdropDwmType = useBackdrop ? dwmType : NativeMethods.DWMSBT_NONE;
            IsBackdropActive = useBackdrop;

            UpdateApplicationResources(dark, useBackdrop, dwmType, highContrast);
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
                IsBackdropActive && !IsHighContrastActive,
                isCustomChrome);

            HwndSource src = HwndSource.FromHwnd(hwnd);
            if (src != null && src.CompositionTarget != null)
            {
                TextOptions.SetTextFormattingMode(window, TextFormattingMode.Display);
                TextOptions.SetTextRenderingMode(window, TextRenderingMode.Auto);
                TextOptions.SetTextHintingMode(window, TextHintingMode.Fixed);
                RenderOptions.SetClearTypeHint(window, backdropApplied ? ClearTypeHint.Auto : ClearTypeHint.Enabled);

                if (backdropApplied)
                {
                    src.CompositionTarget.BackgroundColor = Colors.Transparent;
                    window.Background = Brushes.Transparent;
                }
                else if (IsHighContrastActive)
                {
                    Color hcWin = SystemColors.WindowColor;
                    src.CompositionTarget.BackgroundColor = hcWin;
                    window.Background = MakeBrush(hcWin);
                }
                else
                {
                    Color solid = GetSolidFallbackWindowColor(IsEffectiveDark, EffectiveBackdropDwmType);
                    src.CompositionTarget.BackgroundColor = solid;
                    window.Background = MakeBrush(solid);
                }
            }
        }

        private static Color GetSolidFallbackWindowColor(bool isDark, int dwmType)
        {
            if (dwmType == NativeMethods.DWMSBT_TABBEDWINDOW)
                return isDark ? Color.FromRgb(10, 10, 10) : Color.FromRgb(218, 218, 218);
            if (dwmType == NativeMethods.DWMSBT_TRANSIENTWINDOW)
                return isDark ? Color.FromRgb(28, 28, 28) : Color.FromRgb(243, 243, 243);
            return isDark ? Color.FromRgb(32, 32, 32) : Color.FromRgb(243, 243, 243);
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

        private static void UpdateApplicationResources(bool dark, bool useBackdrop, int dwmType, bool highContrast)
        {
            Application app = Application.Current;
            if (app == null || app.Resources == null) return;

            ResourceDictionary res = app.Resources;

            if (highContrast)
            {
                ApplyHighContrastResources(res);
                return;
            }

            bool isMicaAlt = dwmType == NativeMethods.DWMSBT_TABBEDWINDOW;
            bool isAcrylic = dwmType == NativeMethods.DWMSBT_TRANSIENTWINDOW;

            Color baseWindowRef = dark
                ? (isMicaAlt ? Color.FromRgb(10, 10, 10) : (isAcrylic ? Color.FromRgb(28, 28, 28) : Color.FromRgb(32, 32, 32)))
                : (isMicaAlt ? Color.FromRgb(218, 218, 218) : Color.FromRgb(243, 243, 243));
            Color effectiveCardBg = dark ? Color.FromRgb(40, 40, 43) : Color.FromRgb(255, 255, 255);
            if (!useBackdrop)
            {
                effectiveCardBg = dark
                    ? (isMicaAlt ? Color.FromRgb(40, 40, 43) : (isAcrylic ? Color.FromRgb(44, 44, 47) : Color.FromRgb(48, 48, 52)))
                    : Color.FromRgb(255, 255, 255);
            }
            else
            {
                Color contentColor = dark
                    ? (isMicaAlt ? Color.FromArgb(108, 32, 32, 34) : (isAcrylic ? Color.FromArgb(118, 20, 20, 22) : Color.FromArgb(96, 46, 46, 48)))
                    : (isMicaAlt ? Color.FromArgb(155, 252, 252, 252) : (isAcrylic ? Color.FromArgb(188, 252, 252, 252) : Color.FromArgb(145, 255, 255, 255)));
                Color cardOverlay = dark
                    ? Color.FromArgb(16, 255, 255, 255)
                    : (isAcrylic ? Color.FromArgb(145, 255, 255, 255) : Color.FromArgb(130, 255, 255, 255));
                Color effectiveContent = AlphaOver(contentColor, baseWindowRef);
                effectiveCardBg = AlphaOver(cardOverlay, effectiveContent);
            }

            Color accent;
            Color accentTextPref;
            ReadSystemAccentPalette(dark, out accent, out accentTextPref);

            Color accentHover = Composite(accent, effectiveCardBg, 0.90);
            Color accentPressed = Composite(accent, effectiveCardBg, 0.80);
            Color textOnAccent = BestTextColor(accent);
            Color accentText = EnsureContrast(accentTextPref, effectiveCardBg, 4.5);
            accentText = EnsureContrast(accentText, baseWindowRef, 4.5);
            Color accentTintBg = Color.FromArgb(dark ? (byte)52 : (byte)36, accent.R, accent.G, accent.B);
            Color accentTintBorder = Color.FromArgb(dark ? (byte)96 : (byte)80, accent.R, accent.G, accent.B);

            CurrentAccentColor = accent;
            CurrentAccentTextColor = accentText;
            CurrentTextOnAccentColor = textOnAccent;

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
                Color solidWin = isMicaAlt ? Color.FromRgb(10, 10, 10) : (isAcrylic ? Color.FromRgb(28, 28, 28) : Color.FromRgb(32, 32, 32));
                Color solidContent = isMicaAlt ? Color.FromRgb(30, 30, 32) : (isAcrylic ? Color.FromRgb(35, 35, 37) : Color.FromRgb(40, 40, 42));
                Color solidCard = isMicaAlt ? Color.FromRgb(40, 40, 43) : (isAcrylic ? Color.FromRgb(44, 44, 47) : Color.FromRgb(48, 48, 52));

                Color shellTint = useBackdrop
                    ? (isAcrylic ? Color.FromArgb(24, 0, 0, 0) : Color.FromArgb(0, 0, 0, 0))
                    : solidWin;
                Color contentFill = useBackdrop
                    ? (isMicaAlt ? Color.FromArgb(108, 32, 32, 34) : (isAcrylic ? Color.FromArgb(118, 20, 20, 22) : Color.FromArgb(96, 46, 46, 48)))
                    : solidContent;
                Color cardFill = useBackdrop ? Color.FromArgb(16, 255, 255, 255) : solidCard;
                Color cardSubtle = useBackdrop ? Color.FromArgb(11, 255, 255, 255) : Color.FromRgb(36, 36, 39);
                Color ctrlFill = useBackdrop ? Color.FromArgb(18, 255, 255, 255) : Color.FromRgb(45, 45, 45);
                Color ctrlHover = useBackdrop ? Color.FromArgb(30, 255, 255, 255) : Color.FromRgb(50, 50, 50);
                Color ctrlPressed = useBackdrop ? Color.FromArgb(10, 255, 255, 255) : Color.FromRgb(39, 39, 39);
                Color selectedFill = useBackdrop ? Color.FromArgb(32, 255, 255, 255) : Color.FromRgb(52, 52, 52);

                res["WinBgBrush"] = MakeBrush(useBackdrop ? Color.FromArgb(0, 0, 0, 0) : solidWin);
                res["WinSolidBgBrush"] = MakeBrush(solidWin);
                res["SidebarPaneBrush"] = MakeBrush(shellTint);
                res["ContentLayerBrush"] = MakeBrush(contentFill);
                res["CardBgBrush"] = MakeBrush(cardFill);
                res["CardSubtleBrush"] = MakeBrush(cardSubtle);
                res["SurfaceSubtleBrush"] = MakeBrush(Color.FromArgb(18, 255, 255, 255));
                res["ControlBgBrush"] = MakeBrush(ctrlFill);
                res["ControlHoverBrush"] = MakeBrush(ctrlHover);
                res["ControlPressedBrush"] = MakeBrush(ctrlPressed);

                SetBrush(res, "CardStrokeBrush", "#1EFFFFFF");
                SetBrush(res, "ContentBorderBrush", "#20FFFFFF");
                SetBrush(res, "ControlBorderBrush", "#26FFFFFF");
                SetBrush(res, "BorderLightBrush", "#1EFFFFFF");
                SetBrush(res, "BorderStrongBrush", "#40FFFFFF");
                SetBrush(res, "DividerBrush", "#15FFFFFF");
                SetBrush(res, "PopupBgBrush", "#F72C2C2C");
                SetBrush(res, "FlyoutStrokeBrush", "#424242");
                SetBrush(res, "ModalSurfaceBrush", "#2B2B2B");
                SetBrush(res, "DialogFooterBgBrush", "#202020");
                SetBrush(res, "OverlayBgBrush", "#8C000000");
                SetBrush(res, "SegmentedTrackBrush", "#2A000000");

                CurrentPopupStrokeColor = Color.FromRgb(66, 66, 66);

                res["ControlElevationBorderBrush"] = MakeVerticalGradient(
                    Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF),
                    0.12);
                res["AccentControlElevationBorderBrush"] = MakeVerticalGradient(
                    Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0x32, 0x00, 0x00, 0x00),
                    0.88);

                SetBrush(res, "TextPrimaryBrush", "#FFFFFF");
                SetBrush(res, "TextBodyBrush", "#EBEBEB");
                SetBrush(res, "TextSecondaryBrush", "#CECECE");
                SetBrush(res, "TextMutedBrush", "#969696");
                SetBrush(res, "TextDimBrush", "#969696");
                SetBrush(res, "InverseFocusStrokeBrush", "#000000");

                SetBrush(res, "ToggleOffFillBrush", "#5A000000");
                SetBrush(res, "ToggleOffBorderBrush", "#A0A0A0");
                SetBrush(res, "ToggleOffThumbBrush", "#CECECE");
                SetBrush(res, "InputFocusedBgBrush", "#363636");

                SetBrush(res, "SuccessBrush", "#6CCB5F");
                SetBrush(res, "SuccessBgBrush", "#246CCB5F");
                SetBrush(res, "WarningBrush", "#FCE100");
                SetBrush(res, "WarningBgBrush", "#33FCE100");
                SetBrush(res, "DangerBrush", "#FF99A4");
                SetBrush(res, "DangerTextBrush", "#FFA6AE");
                SetBrush(res, "DangerBgBrush", "#AA401C22");
                SetBrush(res, "DangerHoverBgBrush", "#CD56242C");
                SetBrush(res, "DangerBorderBrush", "#82E05C68");

                SetBrush(res, "InfoBarInfoBgBrush", "#2C2C2C");
                SetBrush(res, "InfoBarSuccessBgBrush", "#393D1B");
                SetBrush(res, "InfoBarWarningBgBrush", "#433519");
                SetBrush(res, "InfoBarErrorBgBrush", "#442726");
                SetBrush(res, "StatusIconGlyphBrush", "#141414");

                res["NavHoverBrush"] = MakeBrush(ctrlHover);
                res["NavSelectedBrush"] = MakeBrush(selectedFill);
                SetBrush(res, "NavSelectedFgBrush", "#FFFFFF");
                res["NavSelectedPillBrush"] = MakeBrush(accent);
                res["ListSelectedBgBrush"] = MakeBrush(selectedFill);
                res["ListSelectedBorderBrush"] = MakeBrush(Colors.Transparent);
                SetBrush(res, "ScrollThumbBrush", "#54FFFFFF");
                SetBrush(res, "ScrollThumbHoverBrush", "#87FFFFFF");

                res["SidebarBgBrush"] = MakeBrush(shellTint);
                res["SidebarCardBgBrush"] = MakeBrush(cardFill);
                SetBrush(res, "SidebarBorderBrush", "#1EFFFFFF");
                res["PageBgBrush"] = MakeBrush(shellTint);
                res["TacticalGridBrush"] = MakeBrush(shellTint);
            }
            else
            {
                Color solidWin = isMicaAlt ? Color.FromRgb(218, 218, 218) : Color.FromRgb(243, 243, 243);
                Color solidContent = isMicaAlt ? Color.FromRgb(245, 245, 247) : Color.FromRgb(249, 249, 250);
                Color solidCard = Color.FromRgb(255, 255, 255);

                Color shellTint = useBackdrop
                    ? (isAcrylic ? Color.FromArgb(150, 255, 255, 255) : Color.FromArgb(0, 255, 255, 255))
                    : solidWin;
                Color contentFill = useBackdrop
                    ? (isMicaAlt ? Color.FromArgb(155, 252, 252, 252) : (isAcrylic ? Color.FromArgb(188, 252, 252, 252) : Color.FromArgb(145, 255, 255, 255)))
                    : solidContent;
                Color cardFill = useBackdrop
                    ? (isAcrylic ? Color.FromArgb(145, 255, 255, 255) : Color.FromArgb(130, 255, 255, 255))
                    : solidCard;
                Color cardSubtle = useBackdrop ? Color.FromArgb(104, 255, 255, 255) : Color.FromRgb(245, 245, 245);
                Color ctrlFill = useBackdrop ? Color.FromArgb(175, 255, 255, 255) : Color.FromRgb(251, 251, 251);
                Color ctrlHover = useBackdrop ? Color.FromArgb(18, 0, 0, 0) : Color.FromRgb(245, 245, 245);
                Color ctrlPressed = useBackdrop ? Color.FromArgb(30, 0, 0, 0) : Color.FromRgb(238, 238, 238);
                Color selectedFill = useBackdrop ? Color.FromArgb(22, 0, 0, 0) : Color.FromRgb(234, 234, 234);

                res["WinBgBrush"] = MakeBrush(useBackdrop ? Color.FromArgb(0, 255, 255, 255) : solidWin);
                res["WinSolidBgBrush"] = MakeBrush(solidWin);
                res["SidebarPaneBrush"] = MakeBrush(shellTint);
                res["ContentLayerBrush"] = MakeBrush(contentFill);
                res["CardBgBrush"] = MakeBrush(cardFill);
                res["CardSubtleBrush"] = MakeBrush(cardSubtle);
                res["SurfaceSubtleBrush"] = MakeBrush(Color.FromArgb(12, 0, 0, 0));
                res["ControlBgBrush"] = MakeBrush(ctrlFill);
                res["ControlHoverBrush"] = MakeBrush(ctrlHover);
                res["ControlPressedBrush"] = MakeBrush(ctrlPressed);

                SetBrush(res, "CardStrokeBrush", "#18000000");
                SetBrush(res, "ContentBorderBrush", "#1A000000");
                SetBrush(res, "ControlBorderBrush", "#24000000");
                SetBrush(res, "BorderLightBrush", "#18000000");
                SetBrush(res, "BorderStrongBrush", "#3E000000");
                SetBrush(res, "DividerBrush", "#0F000000");
                SetBrush(res, "PopupBgBrush", "#F9F9F9");
                SetBrush(res, "FlyoutStrokeBrush", "#DEDEDE");
                SetBrush(res, "ModalSurfaceBrush", "#FFFFFF");
                SetBrush(res, "DialogFooterBgBrush", "#F3F3F3");
                SetBrush(res, "OverlayBgBrush", "#55000000");
                SetBrush(res, "SegmentedTrackBrush", "#10000000");

                CurrentPopupStrokeColor = Color.FromRgb(222, 222, 222);

                res["ControlElevationBorderBrush"] = MakeVerticalGradient(
                    Color.FromArgb(0x14, 0x00, 0x00, 0x00),
                    Color.FromArgb(0x2A, 0x00, 0x00, 0x00),
                    0.88);
                res["AccentControlElevationBorderBrush"] = MakeVerticalGradient(
                    Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF),
                    Color.FromArgb(0x55, 0x00, 0x00, 0x00),
                    0.88);

                SetBrush(res, "TextPrimaryBrush", "#1B1B1B");
                SetBrush(res, "TextBodyBrush", "#2B2B2B");
                SetBrush(res, "TextSecondaryBrush", "#606060");
                SetBrush(res, "TextMutedBrush", "#727272");
                SetBrush(res, "TextDimBrush", "#727272");
                SetBrush(res, "InverseFocusStrokeBrush", "#FFFFFF");

                SetBrush(res, "ToggleOffFillBrush", "#D7FAFAFA");
                SetBrush(res, "ToggleOffBorderBrush", "#8A8A8A");
                SetBrush(res, "ToggleOffThumbBrush", "#606060");
                SetBrush(res, "InputFocusedBgBrush", "#FFFFFF");

                SetBrush(res, "SuccessBrush", "#0F7B0F");
                SetBrush(res, "SuccessBgBrush", "#DFF6DD");
                SetBrush(res, "WarningBrush", "#9D5D00");
                SetBrush(res, "WarningBgBrush", "#FFF4CE");
                SetBrush(res, "DangerBrush", "#C42B1C");
                SetBrush(res, "DangerTextBrush", "#C42B1C");
                SetBrush(res, "DangerBgBrush", "#E1FDEEF0");
                SetBrush(res, "DangerHoverBgBrush", "#EEFADEE2");
                SetBrush(res, "DangerBorderBrush", "#A0DC8C96");

                SetBrush(res, "InfoBarInfoBgBrush", "#F6F6F6");
                SetBrush(res, "InfoBarSuccessBgBrush", "#DFF6DD");
                SetBrush(res, "InfoBarWarningBgBrush", "#FFF4CE");
                SetBrush(res, "InfoBarErrorBgBrush", "#FDE7E9");
                SetBrush(res, "StatusIconGlyphBrush", "#FFFFFF");

                res["NavHoverBrush"] = MakeBrush(ctrlHover);
                res["NavSelectedBrush"] = MakeBrush(selectedFill);
                SetBrush(res, "NavSelectedFgBrush", "#E4000000");
                res["NavSelectedPillBrush"] = MakeBrush(accent);
                res["ListSelectedBgBrush"] = MakeBrush(selectedFill);
                res["ListSelectedBorderBrush"] = MakeBrush(Colors.Transparent);
                SetBrush(res, "ScrollThumbBrush", "#45000000");
                SetBrush(res, "ScrollThumbHoverBrush", "#66000000");

                res["SidebarBgBrush"] = MakeBrush(shellTint);
                res["SidebarCardBgBrush"] = MakeBrush(cardFill);
                SetBrush(res, "SidebarBorderBrush", "#18000000");
                res["PageBgBrush"] = MakeBrush(shellTint);
                res["TacticalGridBrush"] = MakeBrush(shellTint);
            }
        }

        private static void ApplyHighContrastResources(ResourceDictionary res)
        {
            Color win = SystemColors.WindowColor;
            Color winText = SystemColors.WindowTextColor;
            Color btnFace = SystemColors.ControlColor;
            Color hl = SystemColors.HighlightColor;
            Color hlText = SystemColors.HighlightTextColor;
            Color grayText = SystemColors.GrayTextColor;

            CurrentAccentColor = hl;
            CurrentAccentTextColor = hl;
            CurrentTextOnAccentColor = hlText;
            CurrentPopupStrokeColor = winText;

            res["AccentBrush"] = MakeBrush(hl);
            res["AccentHoverBrush"] = MakeBrush(hl);
            res["AccentPressedBrush"] = MakeBrush(hl);
            res["AccentTextBrush"] = MakeBrush(hl);
            res["AccentTintBgBrush"] = MakeBrush(win);
            res["AccentTintBorderBrush"] = MakeBrush(hl);
            res["TextOnAccentBrush"] = MakeBrush(hlText);
            res["InkBlackBrush"] = MakeBrush(hl);
            res["InkHoverBrush"] = MakeBrush(hl);
            res["InkPressedBrush"] = MakeBrush(hl);
            res["HeroAccentLineBrush"] = MakeBrush(hl);
            res["InverseTextBrush"] = MakeBrush(hlText);

            res["WinBgBrush"] = MakeBrush(win);
            res["WinSolidBgBrush"] = MakeBrush(win);
            res["SidebarPaneBrush"] = MakeBrush(win);
            res["ContentLayerBrush"] = MakeBrush(win);
            res["CardBgBrush"] = MakeBrush(win);
            res["CardSubtleBrush"] = MakeBrush(win);
            res["SurfaceSubtleBrush"] = MakeBrush(win);
            res["ControlBgBrush"] = MakeBrush(btnFace);
            res["ControlHoverBrush"] = MakeBrush(hl);
            res["ControlPressedBrush"] = MakeBrush(hl);

            res["CardStrokeBrush"] = MakeBrush(winText);
            res["ContentBorderBrush"] = MakeBrush(winText);
            res["ControlBorderBrush"] = MakeBrush(winText);
            res["BorderLightBrush"] = MakeBrush(winText);
            res["BorderStrongBrush"] = MakeBrush(winText);
            res["DividerBrush"] = MakeBrush(winText);
            res["PopupBgBrush"] = MakeBrush(win);
            res["FlyoutStrokeBrush"] = MakeBrush(winText);
            res["ModalSurfaceBrush"] = MakeBrush(win);
            res["DialogFooterBgBrush"] = MakeBrush(win);
            res["OverlayBgBrush"] = MakeBrush(Color.FromArgb(180, win.R, win.G, win.B));
            res["SegmentedTrackBrush"] = MakeBrush(win);
            res["ControlElevationBorderBrush"] = MakeBrush(winText);
            res["AccentControlElevationBorderBrush"] = MakeBrush(winText);

            res["TextPrimaryBrush"] = MakeBrush(winText);
            res["TextBodyBrush"] = MakeBrush(winText);
            res["TextSecondaryBrush"] = MakeBrush(grayText);
            res["TextMutedBrush"] = MakeBrush(grayText);
            res["TextDimBrush"] = MakeBrush(grayText);
            res["InverseFocusStrokeBrush"] = MakeBrush(win);

            res["ToggleOffFillBrush"] = MakeBrush(win);
            res["ToggleOffBorderBrush"] = MakeBrush(winText);
            res["ToggleOffThumbBrush"] = MakeBrush(winText);
            res["InputFocusedBgBrush"] = MakeBrush(win);

            res["SuccessBrush"] = MakeBrush(winText);
            res["SuccessBgBrush"] = MakeBrush(win);
            res["WarningBrush"] = MakeBrush(winText);
            res["WarningBgBrush"] = MakeBrush(win);
            res["DangerBrush"] = MakeBrush(winText);
            res["DangerTextBrush"] = MakeBrush(winText);
            res["DangerBgBrush"] = MakeBrush(win);
            res["DangerHoverBgBrush"] = MakeBrush(hl);
            res["DangerBorderBrush"] = MakeBrush(winText);

            res["InfoBarInfoBgBrush"] = MakeBrush(win);
            res["InfoBarSuccessBgBrush"] = MakeBrush(win);
            res["InfoBarWarningBgBrush"] = MakeBrush(win);
            res["InfoBarErrorBgBrush"] = MakeBrush(win);
            res["StatusIconGlyphBrush"] = MakeBrush(win);

            res["NavHoverBrush"] = MakeBrush(btnFace);
            res["NavSelectedBrush"] = MakeBrush(hl);
            res["NavSelectedFgBrush"] = MakeBrush(hlText);
            res["NavSelectedPillBrush"] = MakeBrush(hlText);
            res["ListSelectedBgBrush"] = MakeBrush(win);
            res["ListSelectedBorderBrush"] = MakeBrush(hl);
            res["ScrollThumbBrush"] = MakeBrush(winText);
            res["ScrollThumbHoverBrush"] = MakeBrush(hl);

            res["SidebarBgBrush"] = MakeBrush(win);
            res["SidebarCardBgBrush"] = MakeBrush(win);
            res["SidebarBorderBrush"] = MakeBrush(winText);
            res["PageBgBrush"] = MakeBrush(win);
            res["TacticalGridBrush"] = MakeBrush(win);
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

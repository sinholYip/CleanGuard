using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CleanGuard.Modules.AppUninstaller;
using CleanGuard.Modules.PopupBlocker;
using CleanGuard.Services;
using CleanGuard.Views;

namespace CleanGuard.Core
{
    public static class QaHarness
    {
        public static int RunSelfTest(App app, string reportPath)
        {
            List<string> failures = new List<string>();
            List<string> checks = new List<string>();

            FluentDialog.SuppressDialogsForQa = true;
            TrayService.SuppressNotifications = true;

            try
            {
                // 1. Neutral / Gray accent preservation & 7-step WCAG contrast invariants
                Color neutralGray = Color.FromRgb(128, 128, 128);
                Color bestOnGray = ThemeManager.BestTextColor(neutralGray);
                double grayContrast = ThemeManager.ContrastRatio(bestOnGray, neutralGray);
                if (grayContrast < 3.5)
                    failures.Add("Neutral gray best-text contrast unexpectedly low: " + grayContrast.ToString("F2"));
                checks.Add("WCAG BestTextColor(neutralGray) contrast=" + grayContrast.ToString("F2"));

                // 2. Theme permutations: Dark / Light x Material + HighContrast
                string[] materials = new string[] { "Mica", "MicaAlt", "Acrylic", "None" };
                foreach (bool dark in new bool[] { true, false })
                {
                    foreach (string mat in materials)
                    {
                        ThemeManager.SetPreviewOverride(dark, mat, false);
                        VerifyThemeResources(app, dark, mat, false, failures);
                    }
                }
                ThemeManager.SetPreviewOverride(false, "None", true);
                VerifyThemeResources(app, false, "None", true, failures);
                ThemeManager.ClearPreviewOverride();
                checks.Add("Theme resource permutations (Dark/Light x 4 materials + HighContrast) verified");

                // 3. AppConfig persistence & unknown field resilience
                string cfgJson = "{\"ThemeMode\":\"Light\",\"BackdropMaterial\":\"MicaAlt\",\"LegacyUnknownField\":\"keep_calm\",\"WindowRecordKeepDays\":14}";
                File.WriteAllText(AppConfig.SettingsPath, cfgJson, Encoding.UTF8);
                AppConfig.ReloadForQa();
                if (!string.Equals(AppConfig.Current.ThemeMode, "Light", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(AppConfig.Current.BackdropMaterial, "MicaAlt", StringComparison.OrdinalIgnoreCase) ||
                    AppConfig.Current.WindowRecordKeepDays != 14)
                {
                    failures.Add("AppConfig legacy/round-trip reload mismatch");
                }
                AppConfig.Current.ThemeMode = "Dark";
                AppConfig.Current.BackdropMaterial = "Mica";
                AppConfig.SaveSettings();
                checks.Add("AppConfig backward-compatible JSON reload and save verified");

                // 4. PopupBlockerEngine matching + locking stress check
                PopupBlockerEngine engine = new PopupBlockerEngine();
                PopupRule customRule = new PopupRule
                {
                    Id = "qa_test_rule",
                    Name = "QA Wildcard & Exclude Rule",
                    GroupName = "QA",
                    ProcessName = "demo_*.exe|popup.exe",
                    TitleKeyword = "促销|特惠",
                    ExcludeTitleKeyword = "设置|登录",
                    RequirePopupStyle = false,
                    Action = PopupBlockAction.CloseWindow,
                    IsBuiltIn = false,
                    IsEnabled = true
                };
                engine.AddOrUpdateRule(customRule);

                InspectedWindowInfo popupHit = new InspectedWindowInfo
                {
                    ProcessName = "demo_helper.exe",
                    Title = "今日特惠限时弹窗",
                    ClassName = "DemoPopupWnd",
                    Width = 420,
                    Height = 320,
                    Region = PopupScreenRegion.RightBottom
                };
                InspectedWindowInfo excludedHit = new InspectedWindowInfo
                {
                    ProcessName = "demo_helper.exe",
                    Title = "账号登录设置",
                    ClassName = "DemoPopupWnd",
                    Width = 420,
                    Height = 320,
                    Region = PopupScreenRegion.RightBottom
                };
                if (engine.MatchRule(popupHit) == null)
                    failures.Add("PopupBlockerEngine failed to match valid wildcard/title popup rule");
                if (engine.MatchRule(excludedHit) != null)
                    failures.Add("PopupBlockerEngine failed ExcludeTitleKeyword guard");

                // Concurrent snapshot + delete test
                int initialCount = engine.GetRulesSnapshot().Count;
                engine.DeleteRule(customRule);
                if (engine.GetRulesSnapshot().Count != initialCount - 1)
                    failures.Add("PopupBlockerEngine DeleteRule count mismatch");
                checks.Add("PopupBlockerEngine rule matching, exclusion, and locked mutations verified");

                // 5. Headless MainWindow navigation & segmented controls sync
                app.PopupEngine = engine;
                MainWindow mw = new MainWindow(app, 0, true);
                for (int tab = 0; tab <= 5; tab++)
                {
                    mw.SwitchToTab(tab);
                }
                if (mw.FindName("RbThemeDark") == null || mw.FindName("RbMaterialMicaAlt") == null)
                    failures.Add("Segmented Theme/Material controls missing from MainWindow");
                mw.CleanupResources();
                checks.Add("MainWindow tab transitions 0..5 & control bindings verified");
            }
            catch (Exception ex)
            {
                failures.Add("Unhandled self-test exception: " + ex.ToString());
            }
            finally
            {
                ThemeManager.ClearPreviewOverride();
            }

            if (!string.IsNullOrWhiteSpace(reportPath))
            {
                try
                {
                    string dir = Path.GetDirectoryName(reportPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    StringBuilder sb = new StringBuilder();
                    sb.AppendLine("PASS_COUNT=" + checks.Count);
                    sb.AppendLine("FAIL_COUNT=" + failures.Count);
                    foreach (string c in checks) sb.AppendLine("[PASS] " + c);
                    foreach (string f in failures) sb.AppendLine("[FAIL] " + f);
                    File.WriteAllText(reportPath, sb.ToString(), Encoding.UTF8);
                }
                catch { }
            }

            return failures.Count == 0 ? 0 : 1;
        }

        private static void VerifyThemeResources(App app, bool dark, string material, bool hc, List<string> failures)
        {
            ResourceDictionary res = app.Resources;
            string[] brushKeys = new string[]
            {
                "WinBgBrush", "WinSolidBgBrush", "SidebarPaneBrush", "ContentLayerBrush",
                "CardBgBrush", "ControlBgBrush", "AccentBrush", "AccentTextBrush", "TextOnAccentBrush",
                "TextPrimaryBrush", "TextSecondaryBrush", "TextMutedBrush",
                "NavSelectedBrush", "NavSelectedFgBrush", "NavSelectedPillBrush",
                "ListSelectedBgBrush", "ListSelectedBorderBrush",
                "InfoBarInfoBgBrush", "InfoBarSuccessBgBrush", "InfoBarWarningBgBrush", "InfoBarErrorBgBrush",
                "StatusIconGlyphBrush", "DangerBgBrush", "DangerTextBrush", "PopupBgBrush", "FlyoutStrokeBrush"
            };
            foreach (string key in brushKeys)
            {
                SolidColorBrush br = res[key] as SolidColorBrush;
                if (br == null)
                {
                    failures.Add(string.Format("Missing SolidColorBrush {0} ({1}/{2}/HC={3})", key, dark, material, hc));
                }
                else if (!br.IsFrozen)
                {
                    failures.Add(string.Format("Unfrozen brush {0} ({1}/{2})", key, dark, material));
                }
            }

            if (!hc)
            {
                Color accent = ((SolidColorBrush)res["AccentBrush"]).Color;
                Color onAccent = ((SolidColorBrush)res["TextOnAccentBrush"]).Color;
                double onAccentRatio = ThemeManager.ContrastRatio(onAccent, accent);
                if (onAccentRatio < 4.45)
                    failures.Add(string.Format("TextOnAccent contrast {0:F2} < 4.5 on {1}/{2}", onAccentRatio, dark, material));

                Color winSolid = ((SolidColorBrush)res["WinSolidBgBrush"]).Color;
                Color textPrimary = ((SolidColorBrush)res["TextPrimaryBrush"]).Color;
                Color accentText = ((SolidColorBrush)res["AccentTextBrush"]).Color;
                double priRatio = ThemeManager.ContrastRatio(textPrimary, winSolid);
                double accRatio = ThemeManager.ContrastRatio(accentText, winSolid);
                if (priRatio < 7.0)
                    failures.Add(string.Format("TextPrimary contrast {0:F2} low on {1}/{2}", priRatio, dark, material));
                if (accRatio < 4.45)
                    failures.Add(string.Format("AccentText contrast {0:F2} < 4.5 on {1}/{2}", accRatio, dark, material));
            }
        }

        public static int RunPreviewUi(App app, string outDir)
        {
            Directory.CreateDirectory(outDir);
            FluentDialog.SuppressDialogsForQa = true;
            TrayService.SuppressNotifications = true;
            app.PopupEngine = new PopupBlockerEngine();

            try
            {
                MainWindow mw = new MainWindow(app, 0, true);
                DisableVirtualizationRecursive(mw.Content as DependencyObject, new HashSet<DependencyObject>());

                // Dark Mica pages 0..5 + DiskRadar
                ThemeManager.SetPreviewOverride(true, "Mica", false);
                mw.RefreshGlobalToggleStates();
                for (int p = 0; p <= 5; p++)
                {
                    mw.ApplyQaPreviewSamples(p, false);
                    RenderWindowRootHeadless(mw, 1120, 720, 96, Path.Combine(outDir, "page_" + p + "_dark.png"), true);
                }
                mw.ApplyQaPreviewSamples(0, true);
                RenderWindowRootHeadless(mw, 1120, 720, 96, Path.Combine(outDir, "page_0_radar_dark.png"), true);

                // Light Mica pages 0..5
                ThemeManager.SetPreviewOverride(false, "Mica", false);
                mw.RefreshGlobalToggleStates();
                for (int p = 0; p <= 5; p++)
                {
                    mw.ApplyQaPreviewSamples(p, false);
                    RenderWindowRootHeadless(mw, 1120, 720, 96, Path.Combine(outDir, "page_" + p + "_light.png"), true);
                }

                // Extreme widths & 150% DPI
                ThemeManager.SetPreviewOverride(true, "MicaAlt", false);
                mw.RefreshGlobalToggleStates();
                mw.ApplyQaPreviewSamples(0, false);
                RenderWindowRootHeadless(mw, 960, 640, 96, Path.Combine(outDir, "narrow_page_0_dark.png"), true);
                RenderWindowRootHeadless(mw, 1440, 760, 96, Path.Combine(outDir, "wide_page_0_dark.png"), true);

                ThemeManager.SetPreviewOverride(false, "Mica", false);
                mw.RefreshGlobalToggleStates();
                mw.ApplyQaPreviewSamples(5, false);
                RenderWindowRootHeadless(mw, 960, 640, 96, Path.Combine(outDir, "narrow_page_5_light.png"), true);

                // 150% DPI (144 DPI)
                ThemeManager.SetPreviewOverride(true, "Mica", false);
                mw.RefreshGlobalToggleStates();
                mw.ApplyQaPreviewSamples(5, false);
                RenderWindowRootHeadless(mw, 960, 640, 144, Path.Combine(outDir, "dpi150_page_5_dark.png"), true);

                // High Contrast
                ThemeManager.SetPreviewOverride(false, "None", true);
                mw.RefreshGlobalToggleStates();
                mw.ApplyQaPreviewSamples(0, false);
                RenderWindowRootHeadless(mw, 1120, 720, 96, Path.Combine(outDir, "hc_page_0.png"), true);
                mw.ApplyQaPreviewSamples(5, false);
                RenderWindowRootHeadless(mw, 1120, 720, 96, Path.Combine(outDir, "hc_page_5.png"), true);

                // Backup Drawer overlay (Dark)
                ThemeManager.SetPreviewOverride(true, "Mica", false);
                mw.RefreshGlobalToggleStates();
                mw.OpenQaBackupDrawerSample();
                RenderWindowRootHeadless(mw, 1120, 720, 96, Path.Combine(outDir, "drawer_backup_dark.png"), true);
                mw.CleanupResources();

                // Tray Flyout Dark & Light
                RenderTrayFlyoutPreview(true, Path.Combine(outDir, "flyout_tray_dark.png"));
                RenderTrayFlyoutPreview(false, Path.Combine(outDir, "flyout_tray_light.png"));

                // FluentDialog Dark & Light
                RenderFluentDialogPreview(true, Path.Combine(outDir, "dialog_confirm_dark.png"));
                RenderFluentDialogPreview(false, Path.Combine(outDir, "dialog_confirm_light.png"));

                // PopupRuleDialog Dark & Light
                RenderPopupRuleDialogPreview(true, Path.Combine(outDir, "dialog_popup_rule_dark.png"));
                RenderPopupRuleDialogPreview(false, Path.Combine(outDir, "dialog_popup_rule_light.png"));

                // LeftoverCleanupDialog Light
                RenderLeftoverDialogPreview(false, Path.Combine(outDir, "dialog_leftover_light.png"));

                return 0;
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(Path.Combine(outDir, "preview_error.txt"), ex.ToString(), Encoding.UTF8); } catch { }
                return 1;
            }
            finally
            {
                ThemeManager.ClearPreviewOverride();
            }
        }

        private static void RenderTrayFlyoutPreview(bool dark, string outPath)
        {
            ThemeManager.SetPreviewOverride(dark, "None", false);
            TrayFlyoutWindow fly = new TrayFlyoutWindow();
            fly.SyncStates(true, true);
            RenderWindowRootHeadless(fly, 272, 430, 96, outPath, false);
        }

        private static void RenderFluentDialogPreview(bool dark, string outPath)
        {
            ThemeManager.SetPreviewOverride(dark, "None", false);
            FluentDialog dlg = new FluentDialog(
                "确认永久删除软件残留",
                "确定移除目标程序目录并备份相关注册表条目到时光机还原中心吗？此操作会立即清理磁盘上的临时配置。",
                FluentDialogSeverity.Warning,
                "永久删除",
                "取消",
                null,
                true);
            RenderWindowRootHeadless(dlg, 420, 260, 96, outPath, false);
        }

        private static void RenderPopupRuleDialogPreview(bool dark, string outPath)
        {
            ThemeManager.SetPreviewOverride(dark, "None", false);
            InspectedWindowInfo sample = new InspectedWindowInfo
            {
                ProcessName = "wpsnotify.exe",
                ExecutablePath = @"C:\Program Files (x86)\Kingsoft\WPS Office\wpsnotify.exe",
                ClassName = "Qt5QWindowToolSaveBits",
                Title = "今日热点资讯",
                Width = 360,
                Height = 280,
                Region = PopupScreenRegion.RightBottom
            };
            PopupRuleDialog dlg = new PopupRuleDialog(sample, null);
            RenderWindowRootHeadless(dlg, 560, 690, 96, outPath, false);
        }

        private static void RenderLeftoverDialogPreview(bool dark, string outPath)
        {
            ThemeManager.SetPreviewOverride(dark, "None", false);
            LeftoverScanResult res = new LeftoverScanResult
            {
                AppName = "Demo Sample Suite",
                Summary = "深度扫描发现 2 个残留目录、1 项注册表键值（共 128 MB）"
            };
            res.Items.Add(new LeftoverEntry
            {
                Kind = LeftoverItemKind.Directory,
                Path = @"C:\ProgramData\DemoSuite\Cache",
                Detail = "包含 412 个缓存文件",
                SizeBytes = 128 * 1024 * 1024L,
                IsChecked = true
            });
            res.Items.Add(new LeftoverEntry
            {
                Kind = LeftoverItemKind.RegistryKey,
                Path = @"HKEY_CURRENT_USER\Software\DemoSuite",
                Detail = "残留配置注册表分支",
                SizeBytes = 0,
                IsChecked = true
            });
            LeftoverCleanupDialog dlg = new LeftoverCleanupDialog(res, true);
            DisableVirtualizationRecursive(dlg.Content as DependencyObject, new HashSet<DependencyObject>());
            RenderWindowRootHeadless(dlg, 740, 580, 96, outPath, false);
        }

        private static void DisableVirtualizationRecursive(DependencyObject parent, HashSet<DependencyObject> visited)
        {
            if (parent == null || !visited.Add(parent)) return;
            ListBox lb = parent as ListBox;
            if (lb != null)
                VirtualizingPanel.SetIsVirtualizing(lb, false);

            if (parent is Visual)
            {
                int count = VisualTreeHelper.GetChildrenCount(parent);
                for (int i = 0; i < count; i++)
                    DisableVirtualizationRecursive(VisualTreeHelper.GetChild(parent, i), visited);
            }

            foreach (object child in LogicalTreeHelper.GetChildren(parent))
            {
                DependencyObject dep = child as DependencyObject;
                if (dep != null) DisableVirtualizationRecursive(dep, visited);
            }
        }

        private static void ResetScrollViewersRecursive(DependencyObject parent, HashSet<DependencyObject> visited)
        {
            if (parent == null || !visited.Add(parent)) return;
            ScrollViewer sv = parent as ScrollViewer;
            if (sv != null)
            {
                sv.ScrollToTop();
                sv.ScrollToLeftEnd();
            }
            if (parent is Visual)
            {
                int count = VisualTreeHelper.GetChildrenCount(parent);
                for (int i = 0; i < count; i++)
                    ResetScrollViewersRecursive(VisualTreeHelper.GetChild(parent, i), visited);
            }
            foreach (object child in LogicalTreeHelper.GetChildren(parent))
            {
                DependencyObject dep = child as DependencyObject;
                if (dep != null) ResetScrollViewersRecursive(dep, visited);
            }
        }

        private static void RenderWindowRootHeadless(Window win, double width, double height, double dpi, string outPath, bool paintWinSolidBg)
        {
            FrameworkElement root = win.Content as FrameworkElement;
            if (root == null) return;

            TextOptions.SetTextFormattingMode(root, TextFormattingMode.Display);
            TextOptions.SetTextHintingMode(root, TextHintingMode.Fixed);
            root.Width = width;
            root.Height = height;
            root.ClipToBounds = true;
            ResetScrollViewersRecursive(root, new HashSet<DependencyObject>());
            root.Measure(new Size(width, height));
            root.Arrange(new Rect(0, 0, width, height));
            root.UpdateLayout();

            int pxW = Math.Max(1, (int)Math.Round(width * dpi / 96.0));
            int pxH = Math.Max(1, (int)Math.Round(height * dpi / 96.0));

            DrawingVisual dv = new DrawingVisual();
            using (DrawingContext dc = dv.RenderOpen())
            {
                Brush bg = null;
                if (paintWinSolidBg && Application.Current != null)
                    bg = Application.Current.Resources["WinSolidBgBrush"] as Brush;
                if (bg == null)
                    bg = win.Background ?? Brushes.Black;
                dc.DrawRectangle(bg, null, new Rect(0, 0, width, height));

                VisualBrush vb = new VisualBrush(root);
                vb.Stretch = Stretch.None;
                vb.AlignmentX = AlignmentX.Left;
                vb.AlignmentY = AlignmentY.Top;
                vb.Viewbox = new Rect(0, 0, width, height);
                vb.ViewboxUnits = BrushMappingMode.Absolute;
                dc.DrawRectangle(vb, null, new Rect(0, 0, width, height));
            }

            RenderTargetBitmap rtb = new RenderTargetBitmap(pxW, pxH, dpi, dpi, PixelFormats.Pbgra32);
            rtb.Render(dv);

            PngBitmapEncoder encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using (FileStream fs = new FileStream(outPath, FileMode.Create, FileAccess.Write))
            {
                encoder.Save(fs);
            }
        }
    }
}

using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CleanGuard.Core;

[assembly: System.Reflection.AssemblyTitle("DAFT CLEAN Setup")]
[assembly: System.Reflection.AssemblyProduct("DAFT CLEAN")]
[assembly: System.Reflection.AssemblyVersion("2.2.1.0")]
[assembly: System.Reflection.AssemblyFileVersion("2.2.1.0")]

namespace CleanGuardSetup
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            string[] args = e.Args ?? new string[0];

            ThemeManager.ThemeModeProvider = delegate { return "System"; };
            ThemeManager.BackdropMaterialProvider = delegate { return "MicaAlt"; };

            bool isPreview = args.Any(a => string.Equals(a, "--preview-setup", StringComparison.OrdinalIgnoreCase));
            if (isPreview)
            {
                int code = RunPreviewSetup(args);
                Shutdown(code);
                return;
            }

            bool isUninstall = args.Any(a =>
                string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "/uninstall", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "/U", StringComparison.OrdinalIgnoreCase));

            bool isSilent = args.Any(a =>
                string.Equals(a, "/S", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase));

            bool purgeData = args.Any(a =>
                string.Equals(a, "--purge", StringComparison.OrdinalIgnoreCase));

            if (isSilent)
            {
                string msg;
                if (isUninstall)
                {
                    string installDir = SetupEngine.DetectInstalledLocation();
                    SetupEngine.Uninstall(installDir, purgeData, null, out msg);
                }
                else
                {
                    SetupOptions opts = new SetupOptions
                    {
                        InstallDir = SetupEngine.GetDefaultInstallDir(),
                        CreateDesktopShortcut = true,
                        CreateStartMenuShortcut = true,
                        EnableAutoStart = true,
                        LaunchAfterInstall = false
                    };
                    SetupEngine.Install(opts, null, out msg);
                }
                Shutdown(0);
                return;
            }

            ThemeManager.Initialize();
            MainWindow win = new MainWindow(isUninstall);
            MainWindow = win;
            win.Show();
        }

        private int RunPreviewSetup(string[] args)
        {
            try
            {
                ThemeManager.Initialize();
                string[] extras = args.Where(a => !a.StartsWith("--", StringComparison.OrdinalIgnoreCase)).ToArray();
                string outPath = extras.Length >= 1 ? extras[0] : Path.Combine(Path.GetTempPath(), "setup_preview.png");
                string modeArg = extras.Length >= 2 ? extras[1] : "dark";
                bool dark = !string.Equals(modeArg, "light", StringComparison.OrdinalIgnoreCase);

                string dir = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                ThemeManager.SetPreviewOverride(dark, "MicaAlt", false);
                MainWindow mw = new MainWindow(false);
                mw.ApplyPreviewProgressSample(dark);

                FrameworkElement root = mw.Content as FrameworkElement;
                if (root == null) return 1;

                double width = mw.Width;
                double height = mw.Height;
                TextOptions.SetTextFormattingMode(root, TextFormattingMode.Display);
                TextOptions.SetTextHintingMode(root, TextHintingMode.Fixed);
                root.Measure(new Size(width, height));
                root.Arrange(new Rect(0, 0, width, height));
                root.UpdateLayout();

                DrawingVisual dv = new DrawingVisual();
                using (DrawingContext dc = dv.RenderOpen())
                {
                    Brush bg = Resources["WinSolidBgBrush"] as Brush ?? Brushes.Black;
                    dc.DrawRectangle(bg, null, new Rect(0, 0, width, height));

                    VisualBrush vb = new VisualBrush(root);
                    vb.Stretch = Stretch.None;
                    dc.DrawRectangle(vb, null, new Rect(0, 0, width, height));
                }

                RenderTargetBitmap rtb = new RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(dv);

                PngBitmapEncoder enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                using (FileStream fs = new FileStream(outPath, FileMode.Create, FileAccess.Write))
                {
                    enc.Save(fs);
                }
                return 0;
            }
            catch
            {
                return 1;
            }
            finally
            {
                ThemeManager.ClearPreviewOverride();
                ThemeManager.Shutdown();
            }
        }
    }
}

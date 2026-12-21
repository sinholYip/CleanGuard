using System;
using System.Linq;
using System.Windows;

[assembly: System.Reflection.AssemblyTitle("DAFT CLEAN Setup")]
[assembly: System.Reflection.AssemblyProduct("DAFT CLEAN")]
[assembly: System.Reflection.AssemblyVersion("2.1.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("2.1.0.0")]

namespace CleanGuardSetup
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            bool isUninstall = e.Args != null && e.Args.Any(a =>
                string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "/uninstall", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "/U", StringComparison.OrdinalIgnoreCase));

            bool isSilent = e.Args != null && e.Args.Any(a =>
                string.Equals(a, "/S", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase));

            bool purgeData = e.Args != null && e.Args.Any(a =>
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

            MainWindow win = new MainWindow(isUninstall);
            MainWindow = win;
            win.Show();
        }
    }
}

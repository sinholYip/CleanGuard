using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Principal;

namespace CleanGuard.Core
{
    public static class PrivilegeHelper
    {
        private static bool? _isAdmin;

        public static bool IsAdministrator()
        {
            if (_isAdmin.HasValue) return _isAdmin.Value;
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    WindowsPrincipal principal = new WindowsPrincipal(identity);
                    _isAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);
                    return _isAdmin.Value;
                }
            }
            catch
            {
                return false;
            }
        }

        public static string GetExecutablePath()
        {
            try
            {
                string path = Process.GetCurrentProcess().MainModule.FileName;
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    return path;
            }
            catch { }
            return Assembly.GetExecutingAssembly().Location;
        }

        public static bool RestartAsAdministrator(string extraArgs)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = GetExecutablePath();
                psi.Arguments = extraArgs ?? string.Empty;
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                psi.WorkingDirectory = Path.GetDirectoryName(psi.FileName) ?? Environment.CurrentDirectory;
                Process.Start(psi);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void OpenFileLocation(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                string cleaned = ExtractExecutableFromCommand(path);
                if (File.Exists(cleaned))
                {
                    Process.Start("explorer.exe", string.Format("/select,\"{0}\"", cleaned));
                }
                else if (Directory.Exists(cleaned))
                {
                    Process.Start("explorer.exe", string.Format("\"{0}\"", cleaned));
                }
                else
                {
                    string dir = Path.GetDirectoryName(cleaned);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                        Process.Start("explorer.exe", string.Format("\"{0}\"", dir));
                }
            }
            catch { }
        }

        public static string ExtractExecutableFromCommand(string rawCmd)
        {
            if (string.IsNullOrWhiteSpace(rawCmd)) return string.Empty;
            string cmd = Environment.ExpandEnvironmentVariables(rawCmd.Trim());

            if (cmd.StartsWith("\""))
            {
                int endQuote = cmd.IndexOf('"', 1);
                if (endQuote > 1)
                    return cmd.Substring(1, endQuote - 1);
            }

            if (File.Exists(cmd) || Directory.Exists(cmd))
                return cmd;

            int exeIdx = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIdx > 0)
            {
                string candidate = cmd.Substring(0, exeIdx + 4).Trim('"', ' ');
                if (candidate.StartsWith("@")) candidate = candidate.Substring(1);
                return candidate;
            }

            int dllIdx = cmd.IndexOf(".dll", StringComparison.OrdinalIgnoreCase);
            if (dllIdx > 0)
            {
                string candidate = cmd.Substring(0, dllIdx + 4).Trim('"', ' ');
                return candidate;
            }

            int spaceIdx = cmd.IndexOf(' ');
            if (spaceIdx > 0)
            {
                string firstToken = cmd.Substring(0, spaceIdx).Trim('"');
                if (File.Exists(firstToken)) return firstToken;
            }

            return cmd.Trim('"');
        }

        public static Tuple<int, string> RunHiddenCommand(string fileName, string arguments, int timeoutMs)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = fileName;
                psi.Arguments = arguments;
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    if (p == null) return Tuple.Create(-1, "无法启动进程");
                    string stdout = p.StandardOutput.ReadToEnd();
                    string stderr = p.StandardError.ReadToEnd();
                    p.WaitForExit(timeoutMs);
                    return Tuple.Create(p.ExitCode, (stdout + "\n" + stderr).Trim());
                }
            }
            catch (Exception ex)
            {
                return Tuple.Create(-1, ex.Message);
            }
        }
    }
}

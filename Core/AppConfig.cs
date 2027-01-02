using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace CleanGuard.Core
{
    public class UserSettings
    {
        public bool AutoBlockPopups { get; set; }
        public bool RecordTransientWindows { get; set; }
        public bool ShowTrayBalloonOnBlock { get; set; }
        public bool MinimizeToTrayOnClose { get; set; }
        public int WindowRecordKeepDays { get; set; }

        // P0/P2 主动哨兵与高级防护配置
        public bool AutoGuardBrokenProxy { get; set; }
        public bool AutoFixBrokenProxySilent { get; set; }
        public bool GuardStartupRebound { get; set; }
        public bool GameModeSuppressPopups { get; set; }
        public string PopupRuleSubscribeUrl { get; set; }
        public string AppliedBuiltInRuleVersion { get; set; }

        // Win11 外观与 WinUI 3 材质配置 ("System" / "Dark" / "Light", "Mica" / "MicaAlt" / "Acrylic" / "None")
        public string ThemeMode { get; set; }
        public string BackdropMaterial { get; set; }

        public List<string> JunkIgnoredIds { get; set; }
        public List<string> StartupIgnoredKeys { get; set; }
        public List<string> NetworkIgnoredIds { get; set; }
        public List<string> GuardedDisabledStartupKeys { get; set; }

        public UserSettings()
        {
            AutoBlockPopups = true;
            RecordTransientWindows = true;
            ShowTrayBalloonOnBlock = false;
            MinimizeToTrayOnClose = true;
            WindowRecordKeepDays = 7;

            AutoGuardBrokenProxy = true;
            AutoFixBrokenProxySilent = true;
            GuardStartupRebound = true;
            GameModeSuppressPopups = true;
            PopupRuleSubscribeUrl = "https://raw.githubusercontent.com/sinholYip/CleanGuard/main/community_rules.json";
            ThemeMode = "System";
            BackdropMaterial = "Mica";

            JunkIgnoredIds = new List<string>();
            StartupIgnoredKeys = new List<string>();
            NetworkIgnoredIds = new List<string>();
            GuardedDisabledStartupKeys = new List<string>();
        }
    }

    public static class AppConfig
    {
        private static readonly object SyncLock = new object();
        public const string PortableFlagFileName = "portable.flag";
        public static readonly bool IsPortableMode;
        public static readonly string PortableFlagPath;
        public static readonly string DataDir;
        public static readonly string SnapDir;
        public static readonly string BackupDir;
        public static readonly string SettingsPath;

        public static UserSettings Current { get; private set; }

        static AppConfig()
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory ?? Environment.CurrentDirectory;
            string overrideDir = Environment.GetEnvironmentVariable("DAFT_CLEAN_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(overrideDir))
            {
                PortableFlagPath = Path.Combine(overrideDir, PortableFlagFileName);
                IsPortableMode = false;
                DataDir = overrideDir;
            }
            else
            {
                PortableFlagPath = Path.Combine(exeDir, PortableFlagFileName);
                IsPortableMode = File.Exists(PortableFlagPath);

                if (IsPortableMode)
                {
                    DataDir = Path.Combine(exeDir, "DAFT CLEAN Data");
                }
                else
                {
                    DataDir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "DAFT CLEAN");
                }
            }

            SnapDir = Path.Combine(DataDir, "PopupSnaps");
            BackupDir = Path.Combine(DataDir, "Backups");
            SettingsPath = Path.Combine(DataDir, "settings.json");

            EnsureDirectories();
            LoadSettings();
        }

        public static void ReloadForQa()
        {
            LoadSettings();
        }

        public static bool TogglePortableMode(bool enable, out string message)
        {
            try
            {
                if (enable)
                {
                    File.WriteAllText(PortableFlagPath, "DAFT CLEAN Portable Mode Enabled at " + DateTime.Now.ToString("O"), Encoding.UTF8);
                    string portableData = Path.Combine(Path.GetDirectoryName(PortableFlagPath) ?? "", "DAFT CLEAN Data");
                    if (!Directory.Exists(portableData)) Directory.CreateDirectory(portableData);
                    // 迁移当前配置和规则到便携目录，避免切换后丢失
                    CopyFileIfExists(Path.Combine(DataDir, "settings.json"), Path.Combine(portableData, "settings.json"));
                    CopyFileIfExists(Path.Combine(DataDir, "popup_rules.json"), Path.Combine(portableData, "popup_rules.json"));
                    CopyFileIfExists(Path.Combine(DataDir, "popup_stats.json"), Path.Combine(portableData, "popup_stats.json"));
                    message = "已开启绿色便携模式（已生成 portable.flag 并同步配置至同目录 DAFT CLEAN Data），重启软件后生效。";
                    return true;
                }
                else
                {
                    if (File.Exists(PortableFlagPath)) File.Delete(PortableFlagPath);
                    message = "已关闭绿色便携模式（已移除 portable.flag），重启软件后恢复使用系统本地数据目录。";
                    return true;
                }
            }
            catch (Exception ex)
            {
                message = "切换便携模式失败（请检查程序所在目录是否有写入权限）：" + ex.Message;
                return false;
            }
        }

        private static void CopyFileIfExists(string src, string dst)
        {
            try
            {
                if (File.Exists(src) && !string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
                    File.Copy(src, dst, true);
            }
            catch { }
        }

        public static void EnsureDirectories()
        {
            try
            {
                if (!Directory.Exists(DataDir)) Directory.CreateDirectory(DataDir);
                if (!Directory.Exists(SnapDir)) Directory.CreateDirectory(SnapDir);
                if (!Directory.Exists(BackupDir)) Directory.CreateDirectory(BackupDir);
            }
            catch { }
        }

        public static void LoadSettings()
        {
            lock (SyncLock)
            {
                Current = LoadJson<UserSettings>(SettingsPath) ?? new UserSettings();
                if (Current.JunkIgnoredIds == null) Current.JunkIgnoredIds = new List<string>();
                if (Current.StartupIgnoredKeys == null) Current.StartupIgnoredKeys = new List<string>();
                if (Current.NetworkIgnoredIds == null) Current.NetworkIgnoredIds = new List<string>();
                if (Current.GuardedDisabledStartupKeys == null) Current.GuardedDisabledStartupKeys = new List<string>();
                if (Current.WindowRecordKeepDays <= 0) Current.WindowRecordKeepDays = 7;
                if (string.IsNullOrWhiteSpace(Current.PopupRuleSubscribeUrl))
                    Current.PopupRuleSubscribeUrl = "https://raw.githubusercontent.com/sinholYip/CleanGuard/main/community_rules.json";
            }
        }

        public static void SaveSettings()
        {
            lock (SyncLock)
            {
                SaveJson(SettingsPath, Current);
            }
        }

        public static T LoadJson<T>(string path) where T : class
        {
            try
            {
                if (!File.Exists(path)) return null;
                string json = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json)) return null;
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                serializer.MaxJsonLength = 32 * 1024 * 1024;
                return serializer.Deserialize<T>(json);
            }
            catch
            {
                return null;
            }
        }

        public static void SaveJson(string path, object data)
        {
            try
            {
                EnsureDirectories();
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                serializer.MaxJsonLength = 32 * 1024 * 1024;
                string json = serializer.Serialize(data);
                File.WriteAllText(path, json, Encoding.UTF8);
            }
            catch { }
        }

        public static string FormatSize(long bytes)
        {
            if (bytes <= 0) return "0 B";
            string[] units = new string[] { "B", "KB", "MB", "GB", "TB" };
            double val = bytes;
            int idx = 0;
            while (val >= 1024.0 && idx < units.Length - 1)
            {
                val /= 1024.0;
                idx++;
            }
            return idx == 0 ? string.Format("{0} B", bytes) : string.Format("{0:F2} {1}", val, units[idx]);
        }
    }
}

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
        public List<string> JunkIgnoredIds { get; set; }
        public List<string> StartupIgnoredKeys { get; set; }
        public List<string> NetworkIgnoredIds { get; set; }

        public UserSettings()
        {
            AutoBlockPopups = true;
            RecordTransientWindows = true;
            ShowTrayBalloonOnBlock = false;
            MinimizeToTrayOnClose = true;
            WindowRecordKeepDays = 7;
            JunkIgnoredIds = new List<string>();
            StartupIgnoredKeys = new List<string>();
            NetworkIgnoredIds = new List<string>();
        }
    }

    public static class AppConfig
    {
        private static readonly object SyncLock = new object();
        public static readonly string DataDir;
        public static readonly string SnapDir;
        public static readonly string BackupDir;
        private static readonly string SettingsPath;

        public static UserSettings Current { get; private set; }

        static AppConfig()
        {
            DataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CleanGuard");
            SnapDir = Path.Combine(DataDir, "PopupSnaps");
            BackupDir = Path.Combine(DataDir, "Backups");
            SettingsPath = Path.Combine(DataDir, "settings.json");

            EnsureDirectories();
            LoadSettings();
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
                if (Current.WindowRecordKeepDays <= 0) Current.WindowRecordKeepDays = 7;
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

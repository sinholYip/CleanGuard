using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows.Media;
using CleanGuard.Core;

namespace CleanGuard.Modules.AppUninstaller
{
    public enum AppEntryKind
    {
        Desktop = 0,
        StoreUwp = 1
    }

    public enum LeftoverItemKind
    {
        Directory = 0,
        File = 1,
        Shortcut = 2,
        RegistryKey = 3,
        RegistryValue = 4
    }

    public class InstalledAppEntry : INotifyPropertyChanged
    {
        private long _estimatedSizeBytes;

        public string Id { get; set; }
        public string DisplayName { get; set; }
        public string DisplayVersion { get; set; }
        public string Publisher { get; set; }
        public string InstallDateRaw { get; set; }
        public string InstallDateText { get; set; }
        public int InstallDateSortKey { get; set; }
        public string InstallLocation { get; set; }
        public string UninstallString { get; set; }
        public string QuietUninstallString { get; set; }
        public string ModifyPath { get; set; }
        public string DisplayIconPath { get; set; }
        public string UrlInfoAbout { get; set; }

        public string RegistryHiveTag { get; set; } // HKLM64 / HKLM32 / HKCU64 / HKCU32
        public string RegistrySubKeyPath { get; set; }
        public string RegistrySubKeyName { get; set; }
        public string RegistryFullPath { get; set; } // HKEY_LOCAL_MACHINE\...

        public string PackageFullName { get; set; }
        public string PackageFamilyName { get; set; }

        public long EstimatedSizeBytes
        {
            get { return _estimatedSizeBytes; }
            set
            {
                if (_estimatedSizeBytes != value)
                {
                    _estimatedSizeBytes = value;
                    OnPropertyChanged("EstimatedSizeBytes");
                    OnPropertyChanged("SizeText");
                }
            }
        }

        public AppEntryKind Kind { get; set; }
        public bool IsSystemComponent { get; set; }
        public bool IsNonRemovable { get; set; }
        public bool IsProtectedCore { get; set; }
        public bool IsEntryBroken { get; set; }
        public ImageSource AppIcon { get; set; }

        public string VersionBadgeText
        {
            get { return string.IsNullOrWhiteSpace(DisplayVersion) ? "" : ("v" + DisplayVersion.TrimStart('v', 'V')); }
        }

        public bool HasVersion
        {
            get { return !string.IsNullOrWhiteSpace(DisplayVersion); }
        }

        public string SizeText
        {
            get { return EstimatedSizeBytes > 0 ? AppConfig.FormatSize(EstimatedSizeBytes) : "-"; }
        }

        public string KindBadgeText
        {
            get
            {
                if (Kind == AppEntryKind.StoreUwp) return "商店应用";
                if (IsEntryBroken) return "疑似残留";
                if (RegistryHiveTag == "HKLM32" || RegistryHiveTag == "HKCU32") return "32位桌面";
                return "桌面软件";
            }
        }

        public string SubtitleText
        {
            get
            {
                string pub = string.IsNullOrWhiteSpace(Publisher) ? "未知发布者" : Publisher;
                if (!string.IsNullOrWhiteSpace(InstallLocation))
                    return pub + "  ·  " + InstallLocation;
                if (Kind == AppEntryKind.StoreUwp && !string.IsNullOrWhiteSpace(PackageFamilyName))
                    return pub + "  ·  " + PackageFamilyName;
                return pub;
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string name)
        {
            PropertyChangedEventHandler h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs(name));
        }
    }

    public class LeftoverEntry : INotifyPropertyChanged
    {
        private bool _isChecked;

        public bool IsChecked
        {
            get { return _isChecked; }
            set
            {
                if (_isChecked != value)
                {
                    _isChecked = value;
                    OnPropertyChanged("IsChecked");
                }
            }
        }

        public LeftoverItemKind Kind { get; set; }
        public string Path { get; set; }
        public string ExtraValueName { get; set; }
        public string RegistryHiveTag { get; set; }
        public string Detail { get; set; }
        public long SizeBytes { get; set; }

        public string KindLabel
        {
            get
            {
                switch (Kind)
                {
                    case LeftoverItemKind.Directory: return "残留目录";
                    case LeftoverItemKind.File: return "残留文件";
                    case LeftoverItemKind.Shortcut: return "失效快捷方式";
                    case LeftoverItemKind.RegistryKey: return "注册表键";
                    case LeftoverItemKind.RegistryValue: return "注册表值";
                    default: return "残留项";
                }
            }
        }

        public string DisplayPath
        {
            get
            {
                if (Kind == LeftoverItemKind.RegistryValue && !string.IsNullOrEmpty(ExtraValueName))
                    return Path + "  ->  " + ExtraValueName;
                return Path;
            }
        }

        public string SizeText
        {
            get
            {
                if (Kind == LeftoverItemKind.RegistryKey || Kind == LeftoverItemKind.RegistryValue)
                    return "注册表";
                return SizeBytes > 0 ? AppConfig.FormatSize(SizeBytes) : "-";
            }
        }

        public LeftoverEntry()
        {
            _isChecked = true;
        }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string name)
        {
            PropertyChangedEventHandler h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs(name));
        }
    }

    public class LeftoverScanResult
    {
        public string AppName { get; set; }
        public List<LeftoverEntry> Items { get; set; }
        public long TotalBytes { get; set; }
        public string Summary { get; set; }

        public LeftoverScanResult()
        {
            Items = new List<LeftoverEntry>();
        }
    }

    public class LeftoverCleanReport
    {
        public int RemovedFiles { get; set; }
        public int RemovedDirs { get; set; }
        public int RemovedRegItems { get; set; }
        public int SkippedItems { get; set; }
        public long FreedBytes { get; set; }
        public string RegistryBackupPath { get; set; }

        public int TotalRemoved
        {
            get { return RemovedFiles + RemovedDirs + RemovedRegItems; }
        }
    }
}

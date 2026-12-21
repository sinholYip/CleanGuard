using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using CleanGuard.Core;

namespace CleanGuard.Modules.JunkCleaner
{
    public enum JunkCategoryType
    {
        SystemGarbage = 0,
        SoftwareGarbage = 1,
        RegistryGarbage = 2,
        ShortcutGarbage = 3,
        UsageTraces = 4,
        DeveloperCache = 5
    }

    public enum JunkEntryKind
    {
        FileEntry,
        DirectoryContent,
        RegistryValue,
        RegistryKey,
        RecycleBin,
        DismComponentCleanup,
        HibernateFileDisable
    }

    public class JunkDetailEntry
    {
        public string DisplayPath { get; set; }
        public string ExtraTarget { get; set; } // 注册表值名等
        public long SizeBytes { get; set; }
        public JunkEntryKind Kind { get; set; }

        public string FormattedSize
        {
            get
            {
                if (Kind == JunkEntryKind.RegistryKey || Kind == JunkEntryKind.RegistryValue)
                    return "注册表项";
                if (Kind == JunkEntryKind.DismComponentCleanup)
                    return SizeBytes > 0 ? ("约 " + AppConfig.FormatSize(SizeBytes)) : "组件存储";
                return AppConfig.FormatSize(SizeBytes);
            }
        }
    }

    public class JunkRuleGroup : INotifyPropertyChanged
    {
        private bool _isChecked;
        private bool _isIgnored;
        private string _statusText;

        public string Id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public JunkCategoryType Category { get; set; }
        public bool DefaultChecked { get; set; }
        public bool IsCaution { get; set; } // true = 谨慎清理, false = 建议清理
        public List<JunkDetailEntry> Entries { get; set; }

        public long TotalBytes { get; set; }
        public int ItemCount { get { return Entries != null ? Entries.Count : 0; } }

        public bool IsChecked
        {
            get { return _isChecked; }
            set
            {
                if (_isChecked != value)
                {
                    _isChecked = value;
                    OnPropertyChanged("IsChecked");
                    if (SelectionChanged != null) SelectionChanged();
                }
            }
        }

        public bool IsIgnored
        {
            get { return _isIgnored; }
            set
            {
                if (_isIgnored != value)
                {
                    _isIgnored = value;
                    OnPropertyChanged("IsIgnored");
                }
            }
        }

        public string StatusText
        {
            get { return _statusText; }
            set
            {
                if (_statusText != value)
                {
                    _statusText = value;
                    OnPropertyChanged("StatusText");
                }
            }
        }

        public string CategoryName
        {
            get
            {
                switch (Category)
                {
                    case JunkCategoryType.SystemGarbage: return "系统垃圾";
                    case JunkCategoryType.SoftwareGarbage: return "常用软件垃圾";
                    case JunkCategoryType.RegistryGarbage: return "注册表垃圾";
                    case JunkCategoryType.ShortcutGarbage: return "快捷方式";
                    case JunkCategoryType.UsageTraces: return "使用痕迹";
                    case JunkCategoryType.DeveloperCache: return "开发缓存";
                    default: return "其他";
                }
            }
        }

        public string AdviceBadgeText
        {
            get { return IsCaution ? "谨慎清理" : "建议清理"; }
        }

        public string SummaryCountOrSize
        {
            get
            {
                if (Category == JunkCategoryType.RegistryGarbage)
                    return string.Format("{0} 条", ItemCount);
                if (Category == JunkCategoryType.ShortcutGarbage)
                    return string.Format("{0} 项 ({1})", ItemCount, AppConfig.FormatSize(TotalBytes));
                return string.Format("{0} ({1} 项)", AppConfig.FormatSize(TotalBytes), ItemCount);
            }
        }

        public ObservableCollection<JunkDetailEntry> PreviewEntries { get; set; }
        public Action SelectionChanged;

        public JunkRuleGroup()
        {
            Entries = new List<JunkDetailEntry>();
            PreviewEntries = new ObservableCollection<JunkDetailEntry>();
            _statusText = "待清理";
        }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string name)
        {
            PropertyChangedEventHandler h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs(name));
        }
    }

    public class JunkCleanReport
    {
        public long FreedBytes { get; set; }
        public int CleanedItems { get; set; }
        public int SkippedLockedItems { get; set; }
        public int DeferredRebootItems { get; set; }
        public string BackupFilePath { get; set; }
    }

    public class DiskFolderStat
    {
        public string FolderPath { get; set; }
        public string FolderName { get; set; }
        public long SizeBytes { get; set; }
        public int FileCount { get; set; }
        public double PercentOfMax { get; set; }
        public string PercentText { get; set; }

        public string SizeText
        {
            get { return AppConfig.FormatSize(SizeBytes); }
        }
    }

    public class DiskLargeFileEntry
    {
        public string FilePath { get; set; }
        public string FileName { get; set; }
        public string DirectoryPath { get; set; }
        public string Extension { get; set; }
        public long SizeBytes { get; set; }
        public string LastWriteText { get; set; }

        public string SizeText
        {
            get { return AppConfig.FormatSize(SizeBytes); }
        }
    }

    public class DiskRadarResult
    {
        public string DriveRoot { get; set; }
        public long DriveTotalBytes { get; set; }
        public long DriveFreeBytes { get; set; }
        public long DriveUsedBytes { get; set; }
        public List<DiskFolderStat> TopFolders { get; set; }
        public List<DiskLargeFileEntry> TopLargeFiles { get; set; }
        public string Summary { get; set; }

        public DiskRadarResult()
        {
            TopFolders = new List<DiskFolderStat>();
            TopLargeFiles = new List<DiskLargeFileEntry>();
        }
    }
}

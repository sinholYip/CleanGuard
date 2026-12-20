using System;
using System.ComponentModel;
using System.Windows.Media;

namespace CleanGuard.Modules.StartupManager
{
    public enum StartupTabCategory
    {
        Startup = 0,
        Service = 1,
        ScheduledTask = 2
    }

    public enum StartupSourceKind
    {
        RegistryRun,
        StartupFolder,
        WindowsService,
        ScheduledTask,
        UwpStartupTask
    }

    public enum StartupRecommendation
    {
        Keep = 0,
        RecommendDisable = 1,
        RecommendDelete = 2
    }

    public class StartupEntry : INotifyPropertyChanged
    {
        private bool _isEnabled;
        private bool _isIgnored;

        public string UniqueKey { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string Publisher { get; set; }
        public string RawCommand { get; set; }
        public string ExecutablePath { get; set; }
        public string LocationLabel { get; set; }
        public StartupTabCategory Category { get; set; }
        public StartupSourceKind SourceKind { get; set; }
        public StartupRecommendation Recommendation { get; set; }
        public bool IsTargetValid { get; set; }
        public bool IsMicrosoft { get; set; }
        public bool RequiresAdmin { get; set; }
        public string RuntimeStatusText { get; set; }
        public ImageSource AppIcon { get; set; }

        // 内部操作定位字段
        public bool IsLocalMachineHive { get; set; }
        public bool IsWow6432 { get; set; }
        public string RegSubKeyPath { get; set; }
        public string RegApprovedSubKeyPath { get; set; }
        public string EntryInternalName { get; set; }

        public bool IsEnabled
        {
            get { return _isEnabled; }
            set
            {
                if (_isEnabled != value)
                {
                    _isEnabled = value;
                    OnPropertyChanged("IsEnabled");
                    OnPropertyChanged("StatusText");
                    OnPropertyChanged("ActionButtonText");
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
            get { return IsEnabled ? "已启用" : "已禁用"; }
        }

        public string ActionButtonText
        {
            get { return IsEnabled ? "禁止启用" : "允许启用"; }
        }

        public string RecommendationText
        {
            get
            {
                switch (Recommendation)
                {
                    case StartupRecommendation.RecommendDelete: return "无效项 · 建议删除";
                    case StartupRecommendation.RecommendDisable: return "建议禁止";
                    default: return "保持现状";
                }
            }
        }

        public string CategoryText
        {
            get
            {
                switch (Category)
                {
                    case StartupTabCategory.Startup: return "启动项";
                    case StartupTabCategory.Service: return "服务项";
                    case StartupTabCategory.ScheduledTask: return "计划任务";
                    default: return "启动项";
                }
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string name)
        {
            PropertyChangedEventHandler h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs(name));
        }
    }

    public class StartupHistoryRecord
    {
        public string UniqueKey { get; set; }
        public string Name { get; set; }
        public string CategoryText { get; set; }
        public string ActionSummary { get; set; }
        public bool PreviousEnabledState { get; set; }
        public string TimeText { get; set; }
    }
}

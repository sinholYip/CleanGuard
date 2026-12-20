using System;
using System.ComponentModel;

namespace CleanGuard.Modules.NetworkRepair
{
    public enum NetDiagState
    {
        Pending = 0,
        Checking = 1,
        Normal = 2,
        Anomaly = 3,
        Ignored = 4,
        Repairing = 5,
        Repaired = 6,
        ManualRequired = 7,
        RepairFailed = 8
    }

    public class NetworkDiagItem : INotifyPropertyChanged
    {
        private NetDiagState _state;
        private string _detailText;
        private bool _isIgnored;

        public string Id { get; set; }
        public string Title { get; set; }
        public string NormalDescription { get; set; }
        public bool CanIgnore { get; set; }
        public bool RequiresAdminForRepair { get; set; }
        public bool NeedsRebootAfterRepair { get; set; }
        public string DetectedContextData { get; set; }

        public NetDiagState State
        {
            get { return _state; }
            set
            {
                if (_state != value)
                {
                    _state = value;
                    OnPropertyChanged("State");
                    OnPropertyChanged("StateBadgeText");
                    OnPropertyChanged("IsAnomalyActive");
                }
            }
        }

        public string DetailText
        {
            get { return _detailText; }
            set
            {
                if (_detailText != value)
                {
                    _detailText = value;
                    OnPropertyChanged("DetailText");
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

        public bool IsAnomalyActive
        {
            get { return State == NetDiagState.Anomaly || State == NetDiagState.ManualRequired || State == NetDiagState.RepairFailed; }
        }

        public string StateBadgeText
        {
            get
            {
                switch (State)
                {
                    case NetDiagState.Pending: return "待检查";
                    case NetDiagState.Checking: return "检查中...";
                    case NetDiagState.Normal: return "正常";
                    case NetDiagState.Anomaly: return "发现异常";
                    case NetDiagState.Ignored: return "已忽略";
                    case NetDiagState.Repairing: return "修复中...";
                    case NetDiagState.Repaired: return "已修复";
                    case NetDiagState.ManualRequired: return "需手动检查";
                    case NetDiagState.RepairFailed: return "修复失败";
                    default: return "待检查";
                }
            }
        }

        public NetworkDiagItem()
        {
            CanIgnore = true;
            _state = NetDiagState.Pending;
        }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string name)
        {
            PropertyChangedEventHandler h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs(name));
        }
    }

    public class NetworkVerifyResult
    {
        public bool GatewayOk { get; set; }
        public long GatewayMs { get; set; }
        public bool PublicIpOk { get; set; }
        public long PublicIpMs { get; set; }
        public bool DnsOk { get; set; }
        public bool HttpOk { get; set; }
        public string ActiveAdapterSummary { get; set; }
        public string OverallSummary { get; set; }
        public bool AllHealthy { get { return PublicIpOk && DnsOk && HttpOk; } }
    }
}

using System;
using System.Net.NetworkInformation;
using System.Threading;
using CleanGuard.Core;
using CleanGuard.Modules.NetworkRepair;

namespace CleanGuard.Services
{
    /// <summary>
    /// 托盘常驻 × 断网修复联动哨兵（假断网自动急救哨兵）：
    /// 监听网络状态变更 + 极轻量周期探针；当检测到代理软件退出后残留失效系统代理或 TUN/FakeIP 假 DNS 导致断网时，
    /// 默认全自动 1 秒静默关闭残留代理恢复直连，并通过托盘气泡告知用户。
    /// </summary>
    public class ProxySentinelService : IDisposable
    {
        private Timer _timer;
        private volatile bool _disposed;
        private int _checkingFlag;

        private string _lastCandidateKey = string.Empty;
        private int _consecutiveFailCount = 0;
        private string _lastNotifiedKey = string.Empty;
        private DateTime _lastNotifiedUtc = DateTime.MinValue;

        /// <summary>已自动关闭残留代理并恢复直连时触发 (summary, fixDetail)</summary>
        public event Action<string, string> OnAutoFixed;

        /// <summary>检测到假断网残留但用户关闭了全自动修复，或 TUN 修复需要管理员权限时触发 (summary, isTunNeedsAdmin)</summary>
        public event Action<string, bool> OnManualAlert;

        public void Start()
        {
            if (_timer != null) return;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            // 启动 6 秒后开始首检，之后每 8 秒轻量检查一次（无代理开启时仅读 1 个注册表项，零 CPU 开销）
            _timer = new Timer(delegate { TriggerProbe(); }, null, 6000, 8000);
        }

        private void OnNetworkAvailabilityChanged(object sender, NetworkAvailabilityEventArgs e)
        {
            TriggerProbe();
        }

        private void OnNetworkAddressChanged(object sender, EventArgs e)
        {
            TriggerProbe();
        }

        private void TriggerProbe()
        {
            if (_disposed) return;
            if (!AppConfig.Current.AutoGuardBrokenProxy) return;
            if (Interlocked.CompareExchange(ref _checkingFlag, 1, 0) != 0) return;

            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    ProbeOnce();
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _checkingFlag, 0);
                }
            });
        }

        private void ProbeOnce()
        {
            string key;
            string summary;
            bool isTunIssue;

            bool broken = NetworkRepairEngine.QuickProbeBrokenProxyOrTun(out key, out summary, out isTunIssue);
            if (!broken)
            {
                _lastCandidateKey = string.Empty;
                _consecutiveFailCount = 0;
                _lastNotifiedKey = string.Empty;
                return;
            }

            if (string.Equals(key, _lastCandidateKey, StringComparison.OrdinalIgnoreCase))
            {
                _consecutiveFailCount++;
            }
            else
            {
                _lastCandidateKey = key;
                _consecutiveFailCount = 1;
            }

            // 连续 2 次确认失效（约 8~16 秒窗口），彻底避免代理软件重启/切换内核瞬间误杀
            if (_consecutiveFailCount < 2)
                return;

            // 冷却去重：同一残留端点 5 分钟内不重复弹窗骚扰
            if (string.Equals(key, _lastNotifiedKey, StringComparison.OrdinalIgnoreCase) &&
                (DateTime.UtcNow - _lastNotifiedUtc).TotalMinutes < 5)
                return;

            _lastNotifiedKey = key;
            _lastNotifiedUtc = DateTime.UtcNow;

            if (AppConfig.Current.AutoFixBrokenProxySilent)
            {
                if (!isTunIssue)
                {
                    string msg;
                    if (NetworkRepairEngine.ClearResidualSystemProxy(out msg))
                    {
                        _lastCandidateKey = string.Empty;
                        _consecutiveFailCount = 0;
                        if (OnAutoFixed != null) OnAutoFixed(summary, msg);
                        return;
                    }
                }
                else if (PrivilegeHelper.IsAdministrator())
                {
                    string msg;
                    if (NetworkRepairEngine.RepairTunAndFakeDnsResidual("", out msg))
                    {
                        _lastCandidateKey = string.Empty;
                        _consecutiveFailCount = 0;
                        if (OnAutoFixed != null) OnAutoFixed(summary, msg);
                        return;
                    }
                }
            }

            // 降级为托盘提醒（用户关闭全自动，或 TUN 网卡残留需管理员提权）
            if (OnManualAlert != null) OnManualAlert(summary, isTunIssue && !PrivilegeHelper.IsAdministrator());
        }

        public void Dispose()
        {
            _disposed = true;
            try
            {
                NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
                NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            }
            catch { }

            if (_timer != null)
            {
                _timer.Dispose();
                _timer = null;
            }
        }
    }
}

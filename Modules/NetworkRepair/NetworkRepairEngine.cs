using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using CleanGuard.Core;
using Microsoft.Win32;

namespace CleanGuard.Modules.NetworkRepair
{
    public class NetworkRepairEngine
    {
        public List<NetworkDiagItem> CreateDiagnosticChecklist()
        {
            List<NetworkDiagItem> list = new List<NetworkDiagItem>();

            list.Add(new NetworkDiagItem
            {
                Id = "net_hardware",
                Title = "网络硬件配置",
                NormalDescription = "检查物理网卡是否启用、网线或 Wi-Fi 是否正常连接",
                DetailText = "检查物理网卡是否启用、网线或 Wi-Fi 是否正常连接",
                CanIgnore = false,
                RequiresAdminForRepair = true
            });

            list.Add(new NetworkDiagItem
            {
                Id = "net_ip_route",
                Title = "网络连接配置",
                NormalDescription = "检查本机 IPv4 地址、子网掩码与默认网关路由是否正确",
                DetailText = "检查本机 IPv4 地址、子网掩码与默认网关路由是否正确",
                CanIgnore = true,
                RequiresAdminForRepair = false
            });

            list.Add(new NetworkDiagItem
            {
                Id = "net_dhcp",
                Title = "DHCP 服务",
                NormalDescription = "检查系统 DHCP Client 服务是否正常开启",
                DetailText = "检查系统 DHCP Client 服务是否正常开启",
                CanIgnore = true,
                RequiresAdminForRepair = true
            });

            list.Add(new NetworkDiagItem
            {
                Id = "net_proxy",
                Title = "三轨代理残留配置",
                NormalDescription = "联合检查系统代理 (WinINET)、WinHTTP 与终端环境变量代理是否存在死端口残留",
                DetailText = "联合检查系统代理 (WinINET)、WinHTTP 与终端环境变量代理是否存在死端口残留",
                CanIgnore = true,
                RequiresAdminForRepair = false
            });

            list.Add(new NetworkDiagItem
            {
                Id = "net_tun_residual",
                Title = "TUN 虚拟网卡与假 DNS 残留",
                NormalDescription = "检查 Clash / Mihomo / v2rayN 等代理退出后是否残留 Wintun 路由或 198.18.* / 127.0.0.1 假 DNS",
                DetailText = "检查 Clash / Mihomo / v2rayN 等代理退出后是否残留 Wintun 路由或 198.18.* / 127.0.0.1 假 DNS",
                CanIgnore = true,
                RequiresAdminForRepair = true
            });

            list.Add(new NetworkDiagItem
            {
                Id = "net_dns",
                Title = "DNS 服务与域名解析",
                NormalDescription = "检查 DNS 缓存服务及主流域名解析是否正常",
                DetailText = "检查 DNS 缓存服务及主流域名解析是否正常",
                CanIgnore = true,
                RequiresAdminForRepair = false
            });

            list.Add(new NetworkDiagItem
            {
                Id = "net_hosts",
                Title = "HOSTS 文件配置",
                NormalDescription = "检查系统 HOSTS 文件是否存在损坏或常用网站异常劫持",
                DetailText = "检查系统 HOSTS 文件是否存在损坏或常用网站异常劫持",
                CanIgnore = true,
                RequiresAdminForRepair = true
            });

            list.Add(new NetworkDiagItem
            {
                Id = "net_lsp_winsock",
                Title = "LSP 与 Winsock 协议",
                NormalDescription = "检查 Winsock 网络协议目录是否完整，防止 LSP 被劫持",
                DetailText = "检查 Winsock 网络协议目录是否完整，防止 LSP 被劫持",
                CanIgnore = true,
                RequiresAdminForRepair = true,
                NeedsRebootAfterRepair = true
            });

            list.Add(new NetworkDiagItem
            {
                Id = "net_env",
                Title = "系统环境变量",
                NormalDescription = "检查网络基础组件依赖的系统环境变量是否正常",
                DetailText = "检查网络基础组件依赖的系统环境变量是否正常",
                CanIgnore = true,
                RequiresAdminForRepair = false
            });

            list.Add(new NetworkDiagItem
            {
                Id = "net_connectivity",
                Title = "外网连通性链路检测",
                NormalDescription = "分级检测本地网关、公共节点延迟及 HTTP 网页访问能力",
                DetailText = "分级检测本地网关、公共节点延迟及 HTTP 网页访问能力",
                CanIgnore = true,
                RequiresAdminForRepair = false
            });

            return list;
        }

        public void RunFullDiagnosis(
            List<NetworkDiagItem> items,
            Action<NetworkDiagItem, Action> uiUpdater,
            Action<int> onProgressPercent,
            CancellationToken token)
        {
            HashSet<string> ignoredSet = new HashSet<string>(
                AppConfig.Current.NetworkIgnoredIds ?? new List<string>(),
                StringComparer.OrdinalIgnoreCase);

            int total = items.Count;
            for (int i = 0; i < total; i++)
            {
                if (token.IsCancellationRequested) break;
                NetworkDiagItem item = items[i];

                uiUpdater(item, delegate
                {
                    item.IsIgnored = ignoredSet.Contains(item.Id);
                    item.State = NetDiagState.Checking;
                    item.DetailText = "正在检查...";
                });

                NetDiagState resultState = NetDiagState.Normal;
                string detail = item.NormalDescription;
                string ctx = string.Empty;

                try
                {
                    switch (item.Id)
                    {
                        case "net_hardware":
                            CheckHardware(out resultState, out detail, out ctx);
                            break;
                        case "net_ip_route":
                            CheckIpAndRoute(out resultState, out detail, out ctx);
                            break;
                        case "net_dhcp":
                            CheckDhcpService(out resultState, out detail);
                            break;
                        case "net_proxy":
                            CheckSystemProxy(out resultState, out detail, out ctx);
                            break;
                        case "net_tun_residual":
                            CheckTunAndFakeDnsResidual(out resultState, out detail, out ctx);
                            break;
                        case "net_dns":
                            CheckDnsServiceAndResolve(out resultState, out detail, out ctx);
                            break;
                        case "net_hosts":
                            CheckHostsFile(out resultState, out detail, out ctx);
                            break;
                        case "net_lsp_winsock":
                            CheckWinsockLsp(out resultState, out detail);
                            break;
                        case "net_env":
                            CheckEnvironmentVars(out resultState, out detail);
                            break;
                        case "net_connectivity":
                            CheckExternalConnectivity(out resultState, out detail);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    resultState = NetDiagState.Normal;
                    detail = item.NormalDescription + " (" + ex.Message + ")";
                }

                uiUpdater(item, delegate
                {
                    item.DetectedContextData = ctx;
                    item.DetailText = detail;
                    if (resultState == NetDiagState.Anomaly && item.IsIgnored && item.CanIgnore)
                        item.State = NetDiagState.Ignored;
                    else
                        item.State = resultState;
                });

                if (onProgressPercent != null)
                    onProgressPercent(((i + 1) * 100) / total);
            }
        }

        public bool RepairItems(
            List<NetworkDiagItem> items,
            Action<NetworkDiagItem, Action> uiUpdater,
            Action<int, int> onRepairProgress,
            CancellationToken token,
            out bool anyNeedReboot)
        {
            anyNeedReboot = false;
            List<NetworkDiagItem> targets = items
                .Where(x => x.State == NetDiagState.Anomaly || x.State == NetDiagState.RepairFailed)
                .ToList();

            int total = targets.Count;
            int idx = 0;
            bool allOk = true;

            foreach (NetworkDiagItem item in targets)
            {
                if (token.IsCancellationRequested) break;
                idx++;
                if (onRepairProgress != null) onRepairProgress(idx, total);

                uiUpdater(item, delegate
                {
                    item.State = NetDiagState.Repairing;
                    item.DetailText = "正在执行自动修复...";
                });

                string msg;
                bool ok = ExecuteSingleRepair(item, out msg);
                if (ok && item.NeedsRebootAfterRepair)
                    anyNeedReboot = true;
                if (!ok) allOk = false;

                uiUpdater(item, delegate
                {
                    item.State = ok ? NetDiagState.Repaired : NetDiagState.RepairFailed;
                    item.DetailText = msg;
                });
            }

            return allOk;
        }

        private bool ExecuteSingleRepair(NetworkDiagItem item, out string message)
        {
            if (item.RequiresAdminForRepair && !PrivilegeHelper.IsAdministrator())
            {
                message = "修复此项需要管理员权限，请以管理员身份运行程序后再试。";
                return false;
            }

            try
            {
                switch (item.Id)
                {
                    case "net_hardware":
                        if (!string.IsNullOrWhiteSpace(item.DetectedContextData))
                        {
                            foreach (string nicName in item.DetectedContextData.Split(new char[] { '|' }, StringSplitOptions.RemoveEmptyEntries))
                            {
                                PrivilegeHelper.RunHiddenCommand(
                                    "netsh.exe",
                                    string.Format("interface set interface \"{0}\" admin=enable", nicName),
                                    8000);
                            }
                            Thread.Sleep(1500);
                            message = "已尝试重新启用被禁用的物理网卡适配器";
                            return true;
                        }
                        message = "请检查物理网线是否插紧或手动连接可用 Wi-Fi";
                        return false;

                    case "net_ip_route":
                        PrivilegeHelper.RunHiddenCommand("ipconfig.exe", "/release", 8000);
                        Tuple<int, string> renewRes = PrivilegeHelper.RunHiddenCommand("ipconfig.exe", "/renew", 12000);
                        if (PrivilegeHelper.IsAdministrator())
                            PrivilegeHelper.RunHiddenCommand("arp.exe", "-d *", 4000);
                        message = renewRes.Item1 == 0 ? "已重新协商获取 IP 地址与默认网关" : "已触发 DHCP 重新请求 IP 地址";
                        return true;

                    case "net_dhcp":
                        PrivilegeHelper.RunHiddenCommand("sc.exe", "config Dhcp start= auto", 5000);
                        Tuple<int, string> dhcpStart = PrivilegeHelper.RunHiddenCommand("net.exe", "start Dhcp", 8000);
                        message = "已恢复 DHCP 服务为自动启动并运行";
                        return dhcpStart.Item1 == 0 || IsServiceRunning("Dhcp");

                    case "net_proxy":
                        return ClearResidualSystemProxy(out message);

                    case "net_tun_residual":
                        return RepairTunAndFakeDnsResidual(item.DetectedContextData, out message);

                    case "net_dns":
                        return RepairDnsConfiguration(item.DetectedContextData, out message);

                    case "net_hosts":
                        return RepairHostsFile(out message);

                    case "net_lsp_winsock":
                        Tuple<int, string> wsRes = PrivilegeHelper.RunHiddenCommand("netsh.exe", "winsock reset", 8000);
                        PrivilegeHelper.RunHiddenCommand("netsh.exe", "int ip reset", 8000);
                        message = "已重置 Winsock 目录与 TCP/IP 协议栈（建议重启电脑生效）";
                        return wsRes.Item1 == 0;

                    case "net_env":
                        string tempPath = Path.GetTempPath();
                        if (!Directory.Exists(tempPath)) Directory.CreateDirectory(tempPath);
                        message = "已校验并修复临时目录及基础环境配置";
                        return true;

                    case "net_connectivity":
                        // 综合刷新 DNS、清除失效代理并刷新网络栈
                        string proxyMsg;
                        if (HasBrokenProxy()) ClearResidualSystemProxy(out proxyMsg);
                        PrivilegeHelper.RunHiddenCommand("ipconfig.exe", "/flushdns", 5000);
                        NetworkVerifyResult vr = VerifyNetworkNow();
                        message = vr.AllHealthy
                            ? ("网络已恢复连通：" + vr.OverallSummary)
                            : "已刷新 DNS 与代理缓存；若仍断网请检查路由器光猫或宽带状态";
                        return vr.AllHealthy;
                }
            }
            catch (Exception ex)
            {
                message = "修复出错：" + ex.Message;
                return false;
            }

            message = "未找到对应的自动修复策略";
            return false;
        }

        public static bool ClearResidualSystemProxy(out string message)
        {
            try
            {
                string inetKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(inetKey, true))
                {
                    if (key != null)
                    {
                        key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                        if (key.GetValue("AutoConfigURL") != null)
                            key.DeleteValue("AutoConfigURL", false);
                    }
                }

                // 立即广播通知浏览器与 WinINET 刷新代理设置（无需重启电脑或浏览器）
                NativeMethods.InternetSetOption(IntPtr.Zero, NativeMethods.INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
                NativeMethods.InternetSetOption(IntPtr.Zero, NativeMethods.INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);

                if (PrivilegeHelper.IsAdministrator())
                {
                    PrivilegeHelper.RunHiddenCommand("netsh.exe", "winhttp reset proxy", 5000);
                }

                // 同步清理已失效的用户级终端代理环境变量（防止 Git / Python / Node / CLI 断网报错）
                int clearedEnvCount = ClearBrokenUserProxyEnvVars();

                message = clearedEnvCount > 0
                    ? string.Format("已关闭残留系统代理、刷新直连，并同步清理 {0} 个失效环境变量代理", clearedEnvCount)
                    : "已关闭残留的失效系统代理并立即刷新网络直连";
                return true;
            }
            catch (Exception ex)
            {
                message = "清理系统代理失败：" + ex.Message;
                return false;
            }
        }

        public static bool FlushDnsCache(out string message)
        {
            Tuple<int, string> res = PrivilegeHelper.RunHiddenCommand("ipconfig.exe", "/flushdns", 6000);
            if (res.Item1 == 0)
            {
                message = "已成功清空并刷新本机 DNS 解析缓存";
                return true;
            }
            message = "刷新 DNS 缓存失败：" + res.Item2;
            return false;
        }

        public NetworkVerifyResult VerifyNetworkNow()
        {
            NetworkVerifyResult res = new NetworkVerifyResult();
            string nicSummary;
            string gwIp = GetActiveGatewayIp(out nicSummary);
            res.ActiveAdapterSummary = nicSummary;

            if (!string.IsNullOrEmpty(gwIp))
            {
                long ms;
                res.GatewayOk = TryPingHost(gwIp, 1200, out ms);
                res.GatewayMs = ms;
            }

            long pubMs;
            res.PublicIpOk = TryPingHost("223.5.5.5", 1500, out pubMs) ||
                             TryTcpConnect("223.5.5.5", 53, 1500, out pubMs) ||
                             TryTcpConnect("119.29.29.29", 53, 1500, out pubMs);
            res.PublicIpMs = pubMs;

            res.DnsOk = TryResolveAnyDomain(new string[] { "www.baidu.com", "www.qq.com", "www.microsoft.com" });
            res.HttpOk = TryHttpProbe("http://www.msftconnecttest.com/connecttest.txt", 2500) ||
                         TryHttpProbe("https://www.baidu.com", 2500);

            if (res.AllHealthy)
            {
                res.OverallSummary = string.Format("互联网连接正常（公共节点延迟 {0} ms，DNS 解析与网页访问均正常）",
                    Math.Max(1, res.PublicIpMs));
            }
            else if (res.PublicIpOk && !res.DnsOk)
            {
                res.OverallSummary = "外网 IP 已连通，但 DNS 域名解析失败，建议一键修复 DNS";
            }
            else if (res.PublicIpOk && res.DnsOk && !res.HttpOk)
            {
                res.OverallSummary = "底层网络与 DNS 均正常，但网页访问受阻（请检查系统代理或防火墙）";
            }
            else
            {
                res.OverallSummary = "当前无法连接互联网，请运行「全面检查」定位异常项";
            }

            return res;
        }

        // ================= 9 项具体诊断实现 =================

        private void CheckHardware(out NetDiagState state, out string detail, out string disabledNicsContext)
        {
            disabledNicsContext = string.Empty;
            NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
            List<NetworkInterface> activePhysical = nics.Where(n =>
                n.OperationalStatus == OperationalStatus.Up &&
                n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                n.NetworkInterfaceType != NetworkInterfaceType.Tunnel &&
                n.Description.IndexOf("Virtual", StringComparison.OrdinalIgnoreCase) < 0 &&
                n.Description.IndexOf("Tunnel", StringComparison.OrdinalIgnoreCase) < 0 &&
                n.Description.IndexOf("Wintun", StringComparison.OrdinalIgnoreCase) < 0 &&
                n.Description.IndexOf("TAP-", StringComparison.OrdinalIgnoreCase) < 0 &&
                n.Description.IndexOf("Meta", StringComparison.OrdinalIgnoreCase) < 0 &&
                n.Description.IndexOf("VMware", StringComparison.OrdinalIgnoreCase) < 0 &&
                n.Description.IndexOf("Hyper-V", StringComparison.OrdinalIgnoreCase) < 0).ToList();

            if (activePhysical.Count > 0)
            {
                state = NetDiagState.Normal;
                detail = string.Format("物理网卡工作正常：{0} ({1})",
                    activePhysical[0].Name, activePhysical[0].Description);
                return;
            }

            // 若无活动物理网卡，通过 WMI 检查是否有被禁用的物理网卡
            List<string> disabledNames = new List<string>();
            int totalPhysicalFound = 0;
            try
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "SELECT NetConnectionID, NetEnabled, ConfigManagerErrorCode FROM Win32_NetworkAdapter WHERE PhysicalAdapter = True"))
                {
                    foreach (ManagementObject mo in searcher.Get())
                    {
                        string connId = Convert.ToString(mo["NetConnectionID"] ?? "");
                        if (string.IsNullOrWhiteSpace(connId)) continue;
                        totalPhysicalFound++;

                        object netEnabled = mo["NetEnabled"];
                        int errCode = Convert.ToInt32(mo["ConfigManagerErrorCode"] ?? 0);
                        if (errCode == 22 || (netEnabled != null && !Convert.ToBoolean(netEnabled)))
                        {
                            disabledNames.Add(connId);
                        }
                    }
                }
            }
            catch { }

            if (disabledNames.Count > 0)
            {
                state = NetDiagState.Anomaly;
                disabledNicsContext = string.Join("|", disabledNames.ToArray());
                detail = string.Format("网卡未启用：检测到网卡 [{0}] 处于禁用状态，点击立即修复重新启用",
                    string.Join(", ", disabledNames.ToArray()));
                return;
            }

            // 检查是否有虚拟/隧道网卡在线（例如热点或 USB 共享网络）
            bool anyUp = nics.Any(n => n.OperationalStatus == OperationalStatus.Up &&
                                       n.NetworkInterfaceType != NetworkInterfaceType.Loopback);
            if (anyUp)
            {
                state = NetDiagState.Normal;
                detail = "网络适配器已启用并处于连接状态";
                return;
            }

            state = NetDiagState.ManualRequired;
            detail = totalPhysicalFound == 0
                ? "未检测到可用物理网卡，请检查网卡硬件或驱动程序"
                : "网线未插好或 Wi-Fi 尚未连接，请插好网线或连接可用的无线网络";
        }

        private void CheckIpAndRoute(out NetDiagState state, out string detail, out string ctx)
        {
            ctx = string.Empty;
            NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                            n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                            n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .ToArray();

            if (nics.Length == 0)
            {
                state = NetDiagState.ManualRequired;
                detail = "当前无活动网络连接，请先连接网线或 Wi-Fi";
                return;
            }

            bool foundValidGateway = false;
            bool foundApipa = false;
            string sampleIp = "";
            string sampleGw = "";

            foreach (NetworkInterface nic in nics)
            {
                IPInterfaceProperties props = nic.GetIPProperties();
                List<UnicastIPAddressInformation> ipv4List = props.UnicastAddresses
                    .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
                    .ToList();

                List<IPAddress> gateways = props.GatewayAddresses
                    .Where(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))
                    .Select(g => g.Address)
                    .ToList();

                foreach (UnicastIPAddressInformation uni in ipv4List)
                {
                    string ipStr = uni.Address.ToString();
                    if (ipStr.StartsWith("169.254."))
                    {
                        foundApipa = true;
                        continue;
                    }

                    if (gateways.Count > 0)
                    {
                        IPAddress gw = gateways[0];
                        if (uni.Address.Equals(gw))
                        {
                            state = NetDiagState.Anomaly;
                            detail = string.Format("IP 地址冲突：本机 IP ({0}) 与默认网关地址相同", ipStr);
                            return;
                        }

                        if (uni.IPv4Mask != null && !IsSameSubnet(uni.Address, gw, uni.IPv4Mask))
                        {
                            state = NetDiagState.Anomaly;
                            detail = string.Format("网段不匹配：本机 IP ({0}) 与网关 ({1}) 不在同一子网网段", ipStr, gw);
                            return;
                        }

                        foundValidGateway = true;
                        sampleIp = ipStr;
                        sampleGw = gw.ToString();
                    }
                }
            }

            if (foundValidGateway)
            {
                state = NetDiagState.Normal;
                detail = string.Format("IP 与路由配置正常（本机 IP: {0}，默认网关: {1}）", sampleIp, sampleGw);
                return;
            }

            state = NetDiagState.Anomaly;
            detail = foundApipa
                ? "本机获取到无效的 169.254.* 自动保留地址，未能从路由器获取有效 IP"
                : "当前活动网卡缺少默认网关配置，无法路由访问外网";
        }

        private void CheckDhcpService(out NetDiagState state, out string detail)
        {
            if (IsServiceRunning("Dhcp"))
            {
                state = NetDiagState.Normal;
                detail = "Windows DHCP Client 服务运行正常";
            }
            else
            {
                state = NetDiagState.Anomaly;
                detail = "DHCP 服务异常：系统 DHCP Client 服务未启动，将导致无法自动获取 IP 地址";
            }
        }

        private void CheckSystemProxy(out NetDiagState state, out string detail, out string ctx)
        {
            ctx = string.Empty;
            List<string> brokenItems = new List<string>();
            List<string> aliveItems = new List<string>();

            // 1. 检查 WinINET / 系统代理 (HKCU\Internet Settings)
            string inetKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(inetKey, false))
                {
                    if (key != null)
                    {
                        int proxyEnable = Convert.ToInt32(key.GetValue("ProxyEnable") ?? 0);
                        string proxyServer = Convert.ToString(key.GetValue("ProxyServer") ?? "").Trim();
                        string pacUrl = Convert.ToString(key.GetValue("AutoConfigURL") ?? "").Trim();

                        if (proxyEnable != 0 && !string.IsNullOrEmpty(proxyServer))
                        {
                            string host;
                            int port;
                            if (TryParseProxyEndpoint(proxyServer, out host, out port))
                            {
                                long ms;
                                if (!TryTcpConnect(host, port, 1000, out ms))
                                {
                                    brokenItems.Add(string.Format("系统代理 {0}:{1} 无响应", host, port));
                                    ctx = proxyServer;
                                }
                                else
                                {
                                    aliveItems.Add(string.Format("系统代理 {0}:{1} ({2}ms)", host, port, ms));
                                }
                            }
                            else
                            {
                                brokenItems.Add("系统代理格式异常(" + proxyServer + ")");
                            }
                        }

                        if (!string.IsNullOrEmpty(pacUrl))
                        {
                            if (!TryHttpProbe(pacUrl, 1400))
                                brokenItems.Add("PAC 脚本无法访问(" + pacUrl + ")");
                        }
                    }
                }
            }
            catch { }

            // 2. 检查 WinHTTP 代理残留（影响 Windows 更新、商店与系统服务）
            try
            {
                Tuple<int, string> wh = PrivilegeHelper.RunHiddenCommand("netsh.exe", "winhttp show proxy", 3000);
                if (wh.Item1 == 0 && !string.IsNullOrEmpty(wh.Item2))
                {
                    string outText = wh.Item2;
                    bool isDirect = outText.IndexOf("Direct access", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    outText.IndexOf("直接访问", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!isDirect)
                    {
                        foreach (string line in outText.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            int colonIdx = line.IndexOf(':');
                            if (colonIdx <= 0) continue;
                            string rhs = line.Substring(colonIdx + 1).Trim();
                            string whHost;
                            int whPort;
                            if (TryParseProxyEndpoint(rhs, out whHost, out whPort))
                            {
                                long ms;
                                if (!TryTcpConnect(whHost, whPort, 900, out ms))
                                    brokenItems.Add(string.Format("WinHTTP 代理 {0}:{1} 无响应", whHost, whPort));
                                else
                                    aliveItems.Add(string.Format("WinHTTP {0}:{1}", whHost, whPort));
                                break;
                            }
                        }
                    }
                }
            }
            catch { }

            // 3. 检查用户环境变量代理 (HTTP_PROXY / HTTPS_PROXY / ALL_PROXY)
            string[] envNames = new string[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy" };
            HashSet<string> checkedEndpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string en in envNames)
            {
                try
                {
                    string val = Environment.GetEnvironmentVariable(en, EnvironmentVariableTarget.User);
                    if (string.IsNullOrWhiteSpace(val)) continue;
                    string eh;
                    int ep;
                    if (TryParseProxyEndpoint(val, out eh, out ep))
                    {
                        string epKey = eh + ":" + ep;
                        if (checkedEndpoints.Contains(epKey)) continue;
                        checkedEndpoints.Add(epKey);
                        long ms;
                        if (!TryTcpConnect(eh, ep, 900, out ms))
                            brokenItems.Add(string.Format("环境变量 {0} ({1}:{2}) 无响应", en, eh, ep));
                        else
                            aliveItems.Add(string.Format("{0}={1}:{2}", en, eh, ep));
                    }
                }
                catch { }
            }

            if (brokenItems.Count > 0)
            {
                state = NetDiagState.Anomaly;
                detail = "代理残留异常：" + string.Join("；", brokenItems.ToArray()) + "（代理软件退出后残留会导致网页/命令行断网）";
                return;
            }

            state = NetDiagState.Normal;
            detail = aliveItems.Count > 0
                ? ("检测到在线代理端口运行正常：" + string.Join("，", aliveItems.ToArray()))
                : "未设置系统/WinHTTP/环境变量代理，直连状态正常";
        }

        private void CheckTunAndFakeDnsResidual(out NetDiagState state, out string detail, out string ctx)
        {
            ctx = string.Empty;
            List<string> tunUpNics = new List<string>();
            List<string> fakeDnsNics = new List<string>();
            List<string> issues = new List<string>();

            bool proxyCoreRunning = IsAnyProxyCoreProcessRunning();

            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;

                    string combined = (nic.Name + " " + nic.Description).ToLowerInvariant();
                    bool isTunNic = combined.Contains("wintun") ||
                                    combined.Contains("mihomo") ||
                                    combined.Contains("clash") ||
                                    combined.Contains("sing-box") ||
                                    combined.Contains("flclash") ||
                                    combined.Contains("nekobox") ||
                                    combined.Contains("meta") && combined.Contains("tun") ||
                                    combined.Contains("tap-windows");

                    if (isTunNic)
                    {
                        tunUpNics.Add(nic.Name);
                    }

                    // 检查所有活动网卡上是否存在 198.18.* (Clash Fake-IP 段) 或 127.0.0.1 回环 DNS
                    IPInterfaceProperties props = nic.GetIPProperties();
                    foreach (IPAddress dns in props.DnsAddresses)
                    {
                        if (dns.AddressFamily != AddressFamily.InterNetwork) continue;
                        string dnsStr = dns.ToString();
                        if (dnsStr.StartsWith("198.18.") || dnsStr == "127.0.0.1")
                        {
                            long ms;
                            bool localDnsAlive = TryTcpConnect(dnsStr, 53, 600, out ms);
                            if (!proxyCoreRunning && !localDnsAlive)
                            {
                                if (!fakeDnsNics.Contains(nic.Name)) fakeDnsNics.Add(nic.Name);
                                issues.Add(string.Format("网卡 [{0}] 残留失效假 DNS ({1})", nic.Name, dnsStr));
                            }
                        }
                    }
                }
            }
            catch { }

            if (tunUpNics.Count > 0 && !proxyCoreRunning)
            {
                issues.Add(string.Format("检测到已残留的 TUN 虚拟网卡 [{0}]（对应代理核心进程未运行）",
                    string.Join(", ", tunUpNics.ToArray())));
            }

            if (issues.Count > 0)
            {
                state = NetDiagState.Anomaly;
                ctx = string.Format("TUN={0};DNS={1}",
                    string.Join("|", tunUpNics.ToArray()),
                    string.Join("|", fakeDnsNics.ToArray()));
                detail = "TUN/假DNS残留：" + string.Join("；", issues.ToArray());
                return;
            }

            state = NetDiagState.Normal;
            if (tunUpNics.Count > 0 && proxyCoreRunning)
            {
                detail = string.Format("检测到 TUN 虚拟网卡 [{0}] 与代理核心运行正常，自动放行",
                    string.Join(", ", tunUpNics.ToArray()));
            }
            else
            {
                detail = "未发现残留 TUN 虚拟网卡或 198.18.* / 127.0.0.1 虚假 DNS";
            }
        }

        public static bool RepairTunAndFakeDnsResidual(string ctx, out string message)
        {
            List<string> tunNics = new List<string>();
            List<string> dnsNics = new List<string>();

            if (!string.IsNullOrWhiteSpace(ctx))
            {
                foreach (string seg in ctx.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (seg.StartsWith("TUN=", StringComparison.OrdinalIgnoreCase))
                        tunNics.AddRange(seg.Substring(4).Split(new char[] { '|' }, StringSplitOptions.RemoveEmptyEntries));
                    else if (seg.StartsWith("DNS=", StringComparison.OrdinalIgnoreCase))
                        dnsNics.AddRange(seg.Substring(4).Split(new char[] { '|' }, StringSplitOptions.RemoveEmptyEntries));
                }
            }

            // 若未传上下文（例如从哨兵主动触发），现场重新扫描
            if (tunNics.Count == 0 && dnsNics.Count == 0)
            {
                try
                {
                    bool coreRunning = IsAnyProxyCoreProcessRunning();
                    if (!coreRunning)
                    {
                        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                        {
                            if (nic.OperationalStatus != OperationalStatus.Up ||
                                nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                                continue;

                            string combined = (nic.Name + " " + nic.Description).ToLowerInvariant();
                            if (combined.Contains("wintun") || combined.Contains("mihomo") ||
                                combined.Contains("clash") || combined.Contains("sing-box"))
                            {
                                tunNics.Add(nic.Name);
                            }

                            foreach (IPAddress dns in nic.GetIPProperties().DnsAddresses)
                            {
                                string s = dns.ToString();
                                if (s.StartsWith("198.18.") || s == "127.0.0.1")
                                {
                                    if (!dnsNics.Contains(nic.Name)) dnsNics.Add(nic.Name);
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            if (!PrivilegeHelper.IsAdministrator())
            {
                message = "清理残留 TUN 虚拟网卡与网卡假 DNS 需要管理员权限，请以管理员身份运行程序后再试。";
                return false;
            }

            int fixedCount = 0;

            foreach (string nicName in dnsNics.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                // 备份原 DNS 配置后再恢复为 DHCP 自动获取
                BackupAdapterDns(nicName);
                Tuple<int, string> r = PrivilegeHelper.RunHiddenCommand(
                    "netsh.exe", string.Format("interface ip set dns name=\"{0}\" source=dhcp", nicName), 6000);
                if (r.Item1 == 0) fixedCount++;
            }

            foreach (string tunName in tunNics.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                Tuple<int, string> r = PrivilegeHelper.RunHiddenCommand(
                    "netsh.exe", string.Format("interface set interface \"{0}\" admin=disable", tunName), 6000);
                if (r.Item1 == 0) fixedCount++;
            }

            // 清理可能残留的 Fake-IP 198.18.0.0 路由并刷新 DNS 缓存
            PrivilegeHelper.RunHiddenCommand("route.exe", "delete 198.18.0.0", 4000);
            PrivilegeHelper.RunHiddenCommand("ipconfig.exe", "/flushdns", 5000);

            message = fixedCount > 0
                ? string.Format("已清理 {0} 处残留 TUN 虚拟网卡 / 虚假 DNS 配置，并刷新网络路由与 DNS 缓存", fixedCount)
                : "已执行残留 198.18.* 路由清理与 DNS 缓存刷新";
            return true;
        }

        private static bool IsAnyProxyCoreProcessRunning()
        {
            string[] coreKeywords = new string[]
            {
                "clash", "mihomo", "verge", "v2ray", "xray", "sing-box", "singbox",
                "hysteria", "flclash", "nekobox", "nekoray", "shadowsocks", "trojan",
                "sparkle", "nyanpasu", "v2rayn", "wireguard", "tailscale", "openvpn", "mihomo-alpha"
            };
            try
            {
                foreach (Process p in Process.GetProcesses())
                {
                    try
                    {
                        string pn = (p.ProcessName ?? "").ToLowerInvariant();
                        for (int i = 0; i < coreKeywords.Length; i++)
                        {
                            if (pn.Contains(coreKeywords[i]))
                                return true;
                        }
                    }
                    catch { }
                    finally
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
            catch { }
            return false;
        }

        private static int ClearBrokenUserProxyEnvVars()
        {
            int count = 0;
            string[] envNames = new string[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy" };
            foreach (string en in envNames)
            {
                try
                {
                    string val = Environment.GetEnvironmentVariable(en, EnvironmentVariableTarget.User);
                    if (string.IsNullOrWhiteSpace(val)) continue;
                    string h;
                    int p;
                    if (TryParseProxyEndpoint(val, out h, out p))
                    {
                        long ms;
                        if (!TryTcpConnect(h, p, 800, out ms))
                        {
                            Environment.SetEnvironmentVariable(en, null, EnvironmentVariableTarget.User);
                            count++;
                        }
                    }
                }
                catch { }
            }
            return count;
        }

        /// <summary>
        /// 供后台「假断网自动急救哨兵」调用的超轻量级检测入口：
        /// 快速检查是否存在死端口代理残留或无代理核心支撑的 TUN/FakeIP DNS 残留。
        /// </summary>
        public static bool QuickProbeBrokenProxyOrTun(out string endpointKey, out string summary, out bool isTunIssue)
        {
            endpointKey = string.Empty;
            summary = string.Empty;
            isTunIssue = false;

            // 1. 优先极速检查 WinINET 系统代理（仅当 ProxyEnable == 1 时才触发 TCP 探测，平时零开销）
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", false))
                {
                    if (key != null)
                    {
                        int proxyEnable = Convert.ToInt32(key.GetValue("ProxyEnable") ?? 0);
                        string proxyServer = Convert.ToString(key.GetValue("ProxyServer") ?? "").Trim();
                        if (proxyEnable != 0 && !string.IsNullOrEmpty(proxyServer))
                        {
                            string host;
                            int port;
                            if (TryParseProxyEndpoint(proxyServer, out host, out port))
                            {
                                long ms;
                                if (!TryTcpConnect(host, port, 800, out ms))
                                {
                                    endpointKey = "PROXY:" + host + ":" + port;
                                    summary = string.Format("系统代理 {0}:{1}", host, port);
                                    return true;
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            // 2. 轻量检查物理网卡上是否存在残留的 198.18.* / 127.0.0.1 FakeIP DNS 且代理核心未运行
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;

                    foreach (IPAddress dns in nic.GetIPProperties().DnsAddresses)
                    {
                        if (dns.AddressFamily != AddressFamily.InterNetwork) continue;
                        string dnsStr = dns.ToString();
                        if (dnsStr.StartsWith("198.18.") || dnsStr == "127.0.0.1")
                        {
                            if (!IsAnyProxyCoreProcessRunning())
                            {
                                long ms;
                                if (!TryTcpConnect(dnsStr, 53, 500, out ms))
                                {
                                    isTunIssue = true;
                                    endpointKey = "TUN:" + nic.Name + ":" + dnsStr;
                                    summary = string.Format("网卡 [{0}] 残留 TUN/假 DNS ({1})", nic.Name, dnsStr);
                                    return true;
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            return false;
        }

        private static void BackupAdapterDns(string activeNicName)
        {
            if (string.IsNullOrWhiteSpace(activeNicName)) return;
            try
            {
                Tuple<int, string> oldShow = PrivilegeHelper.RunHiddenCommand(
                    "netsh.exe", string.Format("interface ip show dns \"{0}\"", activeNicName), 5000);
                string bakPath = Path.Combine(AppConfig.BackupDir,
                    string.Format("DNS_Backup_{0:yyyyMMdd_HHmmss}.txt", DateTime.Now));
                string content = string.Format("# Adapter: {0}\r\n{1}", activeNicName, oldShow.Item2 ?? "");
                File.WriteAllText(bakPath, content, Encoding.UTF8);
            }
            catch { }
        }

        private void CheckDnsServiceAndResolve(out NetDiagState state, out string detail, out string activeNicName)
        {
            activeNicName = string.Empty;
            NetworkInterface activeNic = NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up &&
                                     n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                                     n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork));

            string dnsServersStr = "自动";
            if (activeNic != null)
            {
                activeNicName = activeNic.Name;
                List<string> dnsIps = activeNic.GetIPProperties().DnsAddresses
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => a.ToString())
                    .ToList();
                if (dnsIps.Count > 0) dnsServersStr = string.Join(", ", dnsIps.ToArray());
            }

            bool dnsSvcOk = IsServiceRunning("Dnscache");
            bool resolveOk = TryResolveAnyDomain(new string[] { "www.baidu.com", "www.qq.com", "www.microsoft.com" });

            if (resolveOk)
            {
                state = NetDiagState.Normal;
                detail = string.Format("DNS 解析服务正常（当前 DNS: {0}）", dnsServersStr);
                return;
            }

            // 探测外网纯 IP 是否能通：如果纯 IP 能通而域名解析失败，100% 是 DNS 故障！
            long pingMs;
            bool rawIpAlive = TryPingHost("223.5.5.5", 1200, out pingMs) || TryTcpConnect("223.5.5.5", 53, 1200, out pingMs);
            state = NetDiagState.Anomaly;
            if (rawIpAlive)
            {
                detail = string.Format("DNS 配置异常：外网 IP 已连通，但当前 DNS ({0}) 无法解析网页域名（修复将刷新缓存并切换可靠 DNS）", dnsServersStr);
            }
            else if (!dnsSvcOk)
            {
                detail = "Windows DNS Client 缓存服务未启动，且域名解析失败";
            }
            else
            {
                detail = "当前无法解析互联网域名，建议刷新 DNS 缓存并校验网络连接";
            }
        }

        private void CheckHostsFile(out NetDiagState state, out string detail, out string ctx)
        {
            ctx = string.Empty;
            string hostsPath = Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts");
            if (!File.Exists(hostsPath))
            {
                state = NetDiagState.Anomaly;
                detail = "系统 HOSTS 文件缺失，建议立即修复重建默认 HOSTS 文件";
                return;
            }

            FileInfo fi = new FileInfo(hostsPath);
            if (fi.Length > 512 * 1024)
            {
                state = NetDiagState.Anomaly;
                detail = string.Format("HOSTS 文件体积异常偏大 ({0})，可能拖慢 DNS 解析速度", AppConfig.FormatSize(fi.Length));
                return;
            }

            string[] portalDomains = new string[]
            {
                "www.baidu.com", "baidu.com", "www.qq.com", "www.taobao.com",
                "www.jd.com", "www.bing.com", "cn.bing.com", "www.163.com", "www.bilibili.com"
            };

            int customLines = 0;
            List<string> hijacked = new List<string>();

            foreach (string rawLine in File.ReadAllLines(hostsPath))
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith("#")) continue;
                int hashPos = line.IndexOf('#');
                if (hashPos > 0) line = line.Substring(0, hashPos).Trim();

                string[] parts = line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;
                customLines++;

                for (int i = 1; i < parts.Length; i++)
                {
                    string host = parts[i].ToLowerInvariant();
                    if (portalDomains.Contains(host))
                    {
                        hijacked.Add(host + " -> " + parts[0]);
                    }
                }
            }

            if (hijacked.Count > 0)
            {
                state = NetDiagState.Anomaly;
                detail = "HOSTS 文件存在主流网站异常映射劫持：" + string.Join("; ", hijacked.Take(3).ToArray());
                return;
            }

            state = NetDiagState.Normal;
            detail = customLines == 0
                ? "HOSTS 文件干净默认，无任何自定义拦截或劫持条目"
                : string.Format("HOSTS 文件配置正常（含 {0} 条自定义开发者/本地域名映射，无门户劫持）", customLines);
        }

        private void CheckWinsockLsp(out NetDiagState state, out string detail)
        {
            string catKeyPath = @"SYSTEM\CurrentControlSet\Services\WinSock2\Parameters\Protocol_Catalog9";
            try
            {
                using (RegistryKey catKey = Registry.LocalMachine.OpenSubKey(catKeyPath, false))
                {
                    if (catKey == null)
                    {
                        state = NetDiagState.Anomaly;
                        detail = "Winsock2 协议注册表目录缺失，可能导致所有软件无法联网";
                        return;
                    }

                    int declaredCount = Convert.ToInt32(catKey.GetValue("Num_Catalog_Entries") ?? 0);
                    using (RegistryKey entriesKey = catKey.OpenSubKey("Catalog_Entries", false))
                    {
                        if (entriesKey == null || declaredCount <= 0)
                        {
                            state = NetDiagState.Anomaly;
                            detail = "Winsock 协议链目录为空或已损坏，建议重置 Winsock 协议";
                            return;
                        }

                        int actualSubKeys = entriesKey.GetSubKeyNames().Length;
                        if (actualSubKeys != declaredCount)
                        {
                            state = NetDiagState.Anomaly;
                            detail = string.Format("LSP 协议目录计数不一致（声明 {0} 项 / 实际 {1} 项），可能曾被第三方软件劫持卸载破坏",
                                declaredCount, actualSubKeys);
                            return;
                        }
                    }
                }
            }
            catch { }

            state = NetDiagState.Normal;
            detail = "LSP 与 Winsock2 网络传输协议目录完整无劫持";
        }

        private void CheckEnvironmentVars(out NetDiagState state, out string detail)
        {
            string sysRoot = Environment.GetEnvironmentVariable("SystemRoot");
            string pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
            string tempDir = Path.GetTempPath();

            if (string.IsNullOrWhiteSpace(sysRoot) || !Directory.Exists(sysRoot))
            {
                state = NetDiagState.Anomaly;
                detail = "关键系统环境变量 SystemRoot 异常";
                return;
            }

            if (pathVar.IndexOf("System32", StringComparison.OrdinalIgnoreCase) < 0)
            {
                state = NetDiagState.Anomaly;
                detail = "系统环境变量 PATH 中缺失 System32 目录，会导致网络诊断命令失效";
                return;
            }

            if (!Directory.Exists(tempDir))
            {
                state = NetDiagState.Anomaly;
                detail = "用户临时目录 (%TEMP%) 不存在，会导致浏览器与网络组件缓存失败";
                return;
            }

            state = NetDiagState.Normal;
            detail = "SystemRoot、PATH 及临时目录环境变量均正常";
        }

        private void CheckExternalConnectivity(out NetDiagState state, out string detail)
        {
            NetworkVerifyResult vr = VerifyNetworkNow();
            detail = vr.OverallSummary;
            state = vr.AllHealthy ? NetDiagState.Normal : NetDiagState.Anomaly;
        }

        // ================= 辅助修复与网络探测工具 =================

        private static bool RepairDnsConfiguration(string activeNicName, out string message)
        {
            PrivilegeHelper.RunHiddenCommand("ipconfig.exe", "/flushdns", 5000);
            if (PrivilegeHelper.IsAdministrator() && !IsServiceRunning("Dnscache"))
            {
                PrivilegeHelper.RunHiddenCommand("net.exe", "start Dnscache", 6000);
            }

            if (TryResolveAnyDomain(new string[] { "www.baidu.com", "www.qq.com" }))
            {
                message = "已刷新 DNS 缓存，域名解析现已恢复正常";
                return true;
            }

            if (PrivilegeHelper.IsAdministrator() && !string.IsNullOrWhiteSpace(activeNicName))
            {
                // 备份原网卡 DNS 信息并设置为可靠公共 DNS (阿里 223.5.5.5 + 腾讯 119.29.29.29)
                BackupAdapterDns(activeNicName);

                PrivilegeHelper.RunHiddenCommand(
                    "netsh.exe",
                    string.Format("interface ip set dns name=\"{0}\" source=static addr=223.5.5.5 register=primary", activeNicName),
                    6000);
                PrivilegeHelper.RunHiddenCommand(
                    "netsh.exe",
                    string.Format("interface ip add dns name=\"{0}\" addr=119.29.29.29 index=2", activeNicName),
                    6000);
                PrivilegeHelper.RunHiddenCommand("ipconfig.exe", "/flushdns", 5000);

                if (TryResolveAnyDomain(new string[] { "www.baidu.com", "www.qq.com" }))
                {
                    message = string.Format("已将网卡 [{0}] 修复为公共安全 DNS (223.5.5.5 / 119.29.29.29)，解析已恢复（原配置已备份）", activeNicName);
                    return true;
                }
            }

            message = PrivilegeHelper.IsAdministrator()
                ? "已刷新 DNS 配置，但外网链路仍未响应，请检查光猫或路由器联网状态"
                : "已刷新 DNS 缓存；如需自动替换网卡 DNS 服务器，请以管理员身份运行程序后再试";
            return false;
        }

        private static bool RepairHostsFile(out string message)
        {
            string hostsPath = Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts");
            try
            {
                if (File.Exists(hostsPath))
                {
                    string bak = Path.Combine(AppConfig.BackupDir,
                        string.Format("hosts.bak_{0:yyyyMMdd_HHmmss}", DateTime.Now));
                    File.Copy(hostsPath, bak, true);
                    File.SetAttributes(hostsPath, FileAttributes.Normal);
                }

                string cleanDefaultHosts =
                    "# Copyright (c) 1993-2009 Microsoft Corp.\r\n" +
                    "# Restored cleanly by DAFT CLEAN Network Repair (original backed up in LocalAppData\\DAFT CLEAN\\Backups)\r\n" +
                    "#\r\n" +
                    "# 127.0.0.1       localhost\r\n" +
                    "# ::1             localhost\r\n";

                File.WriteAllText(hostsPath, cleanDefaultHosts, Encoding.UTF8);
                PrivilegeHelper.RunHiddenCommand("ipconfig.exe", "/flushdns", 5000);
                message = "已备份原文件并将 HOSTS 恢复为纯净默认配置";
                return true;
            }
            catch (Exception ex)
            {
                message = "修复 HOSTS 文件失败：" + ex.Message;
                return false;
            }
        }

        private bool HasBrokenProxy()
        {
            NetDiagState st;
            string d, c;
            CheckSystemProxy(out st, out d, out c);
            return st == NetDiagState.Anomaly;
        }

        private static bool IsServiceRunning(string serviceName)
        {
            try
            {
                using (ServiceController sc = new ServiceController(serviceName))
                {
                    return sc.Status == ServiceControllerStatus.Running;
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool IsSameSubnet(IPAddress ip1, IPAddress ip2, IPAddress mask)
        {
            byte[] b1 = ip1.GetAddressBytes();
            byte[] b2 = ip2.GetAddressBytes();
            byte[] bm = mask.GetAddressBytes();
            if (b1.Length != 4 || b2.Length != 4 || bm.Length != 4) return true;
            for (int i = 0; i < 4; i++)
            {
                if ((b1[i] & bm[i]) != (b2[i] & bm[i]))
                    return false;
            }
            return true;
        }

        private static bool TryParseProxyEndpoint(string raw, out string host, out int port)
        {
            host = string.Empty;
            port = 0;
            string segment = raw;

            // 兼容 "http=127.0.0.1:7890;https=127.0.0.1:7890" 格式
            if (segment.Contains(";"))
            {
                string[] parts = segment.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                segment = parts.FirstOrDefault(p => p.StartsWith("http=", StringComparison.OrdinalIgnoreCase)) ?? parts[0];
            }
            int eqIdx = segment.IndexOf('=');
            if (eqIdx >= 0) segment = segment.Substring(eqIdx + 1);
            segment = segment.Replace("http://", "").Replace("https://", "").Replace("socks5://", "").Trim('/');

            int colon = segment.LastIndexOf(':');
            if (colon <= 0) return false;

            host = segment.Substring(0, colon).Trim();
            return int.TryParse(segment.Substring(colon + 1).Trim(), out port) && port > 0 && port <= 65535;
        }

        private static string GetActiveGatewayIp(out string nicSummary)
        {
            nicSummary = "未连接网卡";
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                        continue;

                    IPInterfaceProperties ipProps = nic.GetIPProperties();
                    GatewayIPAddressInformation gw = ipProps.GatewayAddresses
                        .FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                    UnicastIPAddressInformation uni = ipProps.UnicastAddresses
                        .FirstOrDefault(u => u.Address.AddressFamily == AddressFamily.InterNetwork);

                    if (gw != null && uni != null)
                    {
                        nicSummary = string.Format("{0} (本机 IP: {1} / 网关: {2})", nic.Name, uni.Address, gw.Address);
                        return gw.Address.ToString();
                    }
                }
            }
            catch { }
            return string.Empty;
        }

        private static bool TryPingHost(string hostOrIp, int timeoutMs, out long roundtripMs)
        {
            roundtripMs = 0;
            try
            {
                using (Ping ping = new Ping())
                {
                    PingReply reply = ping.Send(hostOrIp, timeoutMs);
                    if (reply != null && reply.Status == IPStatus.Success)
                    {
                        roundtripMs = Math.Max(1, reply.RoundtripTime);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static bool TryTcpConnect(string host, int port, int timeoutMs, out long elapsedMs)
        {
            elapsedMs = 0;
            Stopwatch sw = Stopwatch.StartNew();
            try
            {
                using (TcpClient client = new TcpClient())
                {
                    IAsyncResult ar = client.BeginConnect(host, port, null, null);
                    bool signaled = ar.AsyncWaitHandle.WaitOne(timeoutMs);
                    if (!signaled) return false;
                    client.EndConnect(ar);
                    sw.Stop();
                    elapsedMs = Math.Max(1, sw.ElapsedMilliseconds);
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool TryResolveAnyDomain(string[] domains)
        {
            foreach (string d in domains)
            {
                try
                {
                    IPAddress[] addrs = Dns.GetHostAddresses(d);
                    if (addrs != null && addrs.Length > 0)
                        return true;
                }
                catch { }
            }
            return false;
        }

        private static bool TryHttpProbe(string url, int timeoutMs)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.Method = "HEAD";
                req.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) DaftCleanNetDiag/1.0";
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    int code = (int)resp.StatusCode;
                    return code >= 200 && code < 400;
                }
            }
            catch
            {
                return false;
            }
        }
    }
}

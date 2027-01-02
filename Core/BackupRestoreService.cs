using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace CleanGuard.Core
{
    public enum BackupItemKind
    {
        RegistryClean = 0,
        HostsFile = 1,
        DnsConfig = 2
    }

    public class BackupEntryInfo
    {
        public string FilePath { get; set; }
        public string FileName { get; set; }
        public BackupItemKind Kind { get; set; }
        public string Title { get; set; }
        public string Subtitle { get; set; }
        public DateTime CreatedTime { get; set; }
        public long SizeBytes { get; set; }
    }

    /// <summary>
    /// 一键时光机还原中心：统一管理并一键还原注册表清理备份、HOSTS 备份与网卡 DNS 备份
    /// </summary>
    public static class BackupRestoreService
    {
        public static List<BackupEntryInfo> ListAllBackups()
        {
            List<BackupEntryInfo> result = new List<BackupEntryInfo>();
            AppConfig.EnsureDirectories();
            if (!Directory.Exists(AppConfig.BackupDir)) return result;

            try
            {
                string[] files = Directory.GetFiles(AppConfig.BackupDir);
                foreach (string f in files)
                {
                    FileInfo fi = new FileInfo(f);
                    string name = fi.Name;
                    BackupEntryInfo info = null;

                    if (name.StartsWith("RegClean_", StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    {
                        List<Dictionary<string, string>> recs = AppConfig.LoadJson<List<Dictionary<string, string>>>(f);
                        int cnt = recs != null ? recs.Count : 0;
                        info = new BackupEntryInfo
                        {
                            FilePath = f,
                            FileName = name,
                            Kind = BackupItemKind.RegistryClean,
                            Title = string.Format("注册表清理备份 ({0} 项)", cnt),
                            Subtitle = string.Format("{0:yyyy-MM-dd HH:mm:ss}  ·  {1}  ·  可一键写回注册表", fi.LastWriteTime, AppConfig.FormatSize(fi.Length)),
                            CreatedTime = fi.LastWriteTime,
                            SizeBytes = fi.Length
                        };
                    }
                    else if (name.StartsWith("hosts.bak_", StringComparison.OrdinalIgnoreCase))
                    {
                        info = new BackupEntryInfo
                        {
                            FilePath = f,
                            FileName = name,
                            Kind = BackupItemKind.HostsFile,
                            Title = "系统 HOSTS 文件备份",
                            Subtitle = string.Format("{0:yyyy-MM-dd HH:mm:ss}  ·  {1}  ·  还原至 System32\\drivers\\etc\\hosts", fi.LastWriteTime, AppConfig.FormatSize(fi.Length)),
                            CreatedTime = fi.LastWriteTime,
                            SizeBytes = fi.Length
                        };
                    }
                    else if (name.StartsWith("DNS_Backup_", StringComparison.OrdinalIgnoreCase) &&
                             name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                    {
                        info = new BackupEntryInfo
                        {
                            FilePath = f,
                            FileName = name,
                            Kind = BackupItemKind.DnsConfig,
                            Title = "网卡 DNS 配置备份",
                            Subtitle = string.Format("{0:yyyy-MM-dd HH:mm:ss}  ·  {1}  ·  可恢复原 DHCP/静态 DNS", fi.LastWriteTime, AppConfig.FormatSize(fi.Length)),
                            CreatedTime = fi.LastWriteTime,
                            SizeBytes = fi.Length
                        };
                    }

                    if (info != null) result.Add(info);
                }
            }
            catch { }

            return result.OrderByDescending(x => x.CreatedTime).ToList();
        }

        public static bool RestoreBackup(BackupEntryInfo entry, out string message)
        {
            message = string.Empty;
            if (entry == null || !File.Exists(entry.FilePath))
            {
                message = "备份文件不存在或已被移除。";
                return false;
            }

            try
            {
                switch (entry.Kind)
                {
                    case BackupItemKind.RegistryClean:
                        return RestoreRegistryBackup(entry.FilePath, out message);
                    case BackupItemKind.HostsFile:
                        return RestoreHostsBackup(entry.FilePath, out message);
                    case BackupItemKind.DnsConfig:
                        return RestoreDnsBackup(entry.FilePath, out message);
                }
            }
            catch (Exception ex)
            {
                message = "还原失败：" + ex.Message;
                return false;
            }

            message = "未知的备份类型。";
            return false;
        }

        private static bool RestoreRegistryBackup(string jsonPath, out string message)
        {
            List<Dictionary<string, string>> recs = AppConfig.LoadJson<List<Dictionary<string, string>>>(jsonPath);
            if (recs == null || recs.Count == 0)
            {
                message = "该注册表备份文件内容为空，无可还原项。";
                return false;
            }

            int restored = 0;
            int failed = 0;

            foreach (Dictionary<string, string> rec in recs)
            {
                try
                {
                    string type = rec.ContainsKey("Type") ? rec["Type"] : "";
                    string keyPath = rec.ContainsKey("Key") ? rec["Key"] : "";
                    string hiveView = rec.ContainsKey("HiveView") ? rec["HiveView"] : "";
                    string subPath;
                    RegistryKey hiveBase = OpenBaseHiveForRestore(keyPath, hiveView, out subPath);
                    if (hiveBase == null || string.IsNullOrEmpty(subPath))
                    {
                        failed++;
                        continue;
                    }

                    using (hiveBase)
                    {
                        if (string.Equals(type, "Value", StringComparison.OrdinalIgnoreCase))
                        {
                            string valName = rec.ContainsKey("ValueName") ? rec["ValueName"] : "";
                            string oldData = rec.ContainsKey("OldData") ? rec["OldData"] : "";
                            string valKindStr = rec.ContainsKey("ValueKind") ? rec["ValueKind"] : "String";
                            using (RegistryKey k = hiveBase.CreateSubKey(subPath))
                            {
                                if (k != null)
                                {
                                    WriteTypedRegistryValue(k, valName, oldData, valKindStr);
                                    restored++;
                                }
                                else
                                {
                                    failed++;
                                }
                            }
                        }
                        else if (string.Equals(type, "Key", StringComparison.OrdinalIgnoreCase))
                        {
                            using (RegistryKey k = hiveBase.CreateSubKey(subPath))
                            {
                                if (k != null)
                                {
                                    foreach (KeyValuePair<string, string> kv in rec)
                                    {
                                        if (!kv.Key.StartsWith("Val_", StringComparison.Ordinal)) continue;
                                        string rawVn = kv.Key.Substring(4);
                                        string vn = (rawVn == "(Default)") ? "" : rawVn;
                                        string kindKey = "Kind_" + rawVn;
                                        string kindStr = rec.ContainsKey(kindKey) ? rec[kindKey] : "String";
                                        WriteTypedRegistryValue(k, vn, kv.Value ?? "", kindStr);
                                    }
                                    restored++;
                                }
                                else
                                {
                                    failed++;
                                }
                            }
                        }
                    }
                }
                catch
                {
                    failed++;
                }
            }

            if (restored > 0)
            {
                message = failed > 0
                    ? string.Format("已还原 {0} 项注册表记录（{1} 项因权限限制跳过，HKLM 项需管理员模式）", restored, failed)
                    : string.Format("已成功完整还原全部 {0} 项注册表记录！", restored);
                return true;
            }

            message = "注册表还原失败（若包含 HKLM 系统项，请先切换管理员模式再还原）。";
            return false;
        }

        private static bool RestoreHostsBackup(string backupPath, out string message)
        {
            if (!PrivilegeHelper.IsAdministrator())
            {
                message = "还原系统 HOSTS 文件需要管理员权限，请以管理员身份运行程序后再试。";
                return false;
            }

            string hostsPath = Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts");
            if (File.Exists(hostsPath))
                File.SetAttributes(hostsPath, FileAttributes.Normal);

            File.Copy(backupPath, hostsPath, true);
            PrivilegeHelper.RunHiddenCommand("ipconfig.exe", "/flushdns", 5000);
            message = "已成功将系统 HOSTS 文件还原至该历史备份，并刷新 DNS 缓存！";
            return true;
        }

        private static bool RestoreDnsBackup(string backupPath, out string message)
        {
            if (!PrivilegeHelper.IsAdministrator())
            {
                message = "还原网卡 DNS 配置需要管理员权限，请以管理员身份运行程序后再试。";
                return false;
            }

            string text = File.ReadAllText(backupPath, Encoding.UTF8);
            // 解析网卡名：优先读取自定义头 "# Adapter: xxx"，兼容旧版 netsh 输出（带引号的接口名）
            string adapterName = string.Empty;
            foreach (string line in text.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("# Adapter:", StringComparison.OrdinalIgnoreCase))
                {
                    adapterName = line.Substring(10).Trim();
                    break;
                }
                Match qm = Regex.Match(line, "\"([^\"]+)\"");
                if (qm.Success)
                {
                    adapterName = qm.Groups[1].Value.Trim();
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(adapterName))
            {
                message = "无法从该旧版备份中识别网卡名称，请手动查看备份文件内容或在网络连接中恢复。";
                return false;
            }

            bool wasDhcp = text.IndexOf("DHCP", StringComparison.OrdinalIgnoreCase) >= 0;
            List<string> ips = new List<string>();
            foreach (Match m in Regex.Matches(text, @"\b(?:\d{1,3}\.){3}\d{1,3}\b"))
            {
                string ip = m.Value;
                if (!ips.Contains(ip)) ips.Add(ip);
            }

            if (wasDhcp || ips.Count == 0)
            {
                Tuple<int, string> res = PrivilegeHelper.RunHiddenCommand(
                    "netsh.exe",
                    string.Format("interface ip set dns name=\"{0}\" source=dhcp", adapterName),
                    6000);
                PrivilegeHelper.RunHiddenCommand("ipconfig.exe", "/flushdns", 5000);
                if (res.Item1 == 0)
                {
                    message = string.Format("已将网卡 [{0}] 恢复为自动获取 (DHCP) DNS！", adapterName);
                    return true;
                }
                message = "恢复 DHCP DNS 失败：" + res.Item2;
                return false;
            }
            else
            {
                PrivilegeHelper.RunHiddenCommand(
                    "netsh.exe",
                    string.Format("interface ip set dns name=\"{0}\" source=static addr={1} register=primary", adapterName, ips[0]),
                    6000);
                for (int i = 1; i < ips.Count; i++)
                {
                    PrivilegeHelper.RunHiddenCommand(
                        "netsh.exe",
                        string.Format("interface ip add dns name=\"{0}\" addr={1} index={2}", adapterName, ips[i], i + 1),
                        6000);
                }
                PrivilegeHelper.RunHiddenCommand("ipconfig.exe", "/flushdns", 5000);
                message = string.Format("已将网卡 [{0}] 还原为原静态 DNS ({1})！", adapterName, string.Join(", ", ips.ToArray()));
                return true;
            }
        }

        public static bool DeleteBackup(BackupEntryInfo entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.FilePath)) return false;
            try
            {
                if (File.Exists(entry.FilePath)) File.Delete(entry.FilePath);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static string SerializeRegistryValueData(object rawVal, RegistryValueKind kind)
        {
            if (rawVal == null) return string.Empty;
            if (kind == RegistryValueKind.Binary)
            {
                byte[] bytes = rawVal as byte[];
                return bytes != null ? Convert.ToBase64String(bytes) : string.Empty;
            }
            if (kind == RegistryValueKind.MultiString)
            {
                string[] arr = rawVal as string[];
                return arr != null ? string.Join("\u001F", arr) : Convert.ToString(rawVal);
            }
            return Convert.ToString(rawVal);
        }

        private static void WriteTypedRegistryValue(RegistryKey key, string valueName, string serializedData, string kindStr)
        {
            RegistryValueKind kind;
            if (!Enum.TryParse<RegistryValueKind>(kindStr ?? "String", true, out kind))
                kind = RegistryValueKind.String;

            try
            {
                if (kind == RegistryValueKind.DWord)
                {
                    int dv;
                    if (int.TryParse(serializedData, out dv))
                    {
                        key.SetValue(valueName, dv, RegistryValueKind.DWord);
                        return;
                    }
                    uint uv;
                    if (uint.TryParse(serializedData, out uv))
                    {
                        key.SetValue(valueName, unchecked((int)uv), RegistryValueKind.DWord);
                        return;
                    }
                }
                else if (kind == RegistryValueKind.QWord)
                {
                    long qv;
                    if (long.TryParse(serializedData, out qv))
                    {
                        key.SetValue(valueName, qv, RegistryValueKind.QWord);
                        return;
                    }
                }
                else if (kind == RegistryValueKind.Binary)
                {
                    byte[] bytes = string.IsNullOrEmpty(serializedData)
                        ? new byte[0]
                        : Convert.FromBase64String(serializedData);
                    key.SetValue(valueName, bytes, RegistryValueKind.Binary);
                    return;
                }
                else if (kind == RegistryValueKind.MultiString)
                {
                    string[] arr = string.IsNullOrEmpty(serializedData)
                        ? new string[0]
                        : serializedData.Split(new char[] { '\u001F' });
                    key.SetValue(valueName, arr, RegistryValueKind.MultiString);
                    return;
                }
                else if (kind == RegistryValueKind.ExpandString)
                {
                    key.SetValue(valueName, serializedData ?? "", RegistryValueKind.ExpandString);
                    return;
                }
            }
            catch { }

            key.SetValue(valueName, serializedData ?? "", RegistryValueKind.String);
        }

        private static RegistryKey OpenBaseHiveForRestore(string fullPath, string hiveView, out string subPath)
        {
            subPath = string.Empty;
            if (string.IsNullOrWhiteSpace(fullPath)) return null;

            RegistryView view = string.Equals(hiveView, "HKLM32", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(hiveView, "HKCU32", StringComparison.OrdinalIgnoreCase)
                ? RegistryView.Registry32
                : RegistryView.Registry64;

            if (fullPath.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase))
            {
                subPath = fullPath.Substring(5);
                return RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
            }
            if (fullPath.StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase))
            {
                subPath = fullPath.Substring(5);
                return RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            }
            return null;
        }
    }
}

# 清绒工具箱 (CleanGuard) 🛡️

**轻量级 Windows 四合一系统清理、主动哨兵与弹窗防护套件** —— 参考火绒安全 6.0 打造并全面进化，集成 **极速垃圾清理（含 GB 级空间大户与一键还原）**、**启动项管理（含 UWP 与防回弹守护）**、**弹窗拦截（含多屏混合 DPI 截图拦截、IFEO 源头禁启与社区规则订阅）**、**断网修复（含 TUN/假 DNS 残留与全自动假断网哨兵）**，编译为 **~302 KB 零外部依赖原生单文件 `.exe`**。

---

## ✨ 特性概览

### 1. 🧹 极速垃圾清理 & 一键备份还原中心
- **Win32 `FindFirstFileExW` + 并行扫描引擎**：较传统目录枚举提速 5–10 倍，数秒完成全盘缓存体检。
- **六大分类覆盖（直击 GB 级空间大户）**：
  - **系统垃圾**：`%TEMP%`、系统临时目录、缩略图缓存、WER/Dump、DirectX 着色器缓存、Windows 更新与 **Delivery Optimization 交付优化缓存**、**WinSxS 组件存储深度瘦身 (`DISM`)**、**休眠文件 (`hiberfil.sys`) 管理** 与回收站。
  - **常用软件垃圾**：Edge / Chrome / Firefox 网页缓存（保留书签/密码/登录态），**微信 / QQ / 飞书 可再生缓存与 30 天过期大视频专清**（严守红线，绝不触碰聊天记录与接收原文件），VS Code / Steam / 常用桌面应用缓存。
  - **开发者与 AI 工具缓存**：`npm` / `pnpm` / `yarn`、`pip` / `uv` / `Poetry`、`NuGet` / `Gradle` / `Go` / `Cargo`、Cursor / Windsurf / JetBrains 缓存与日志。
  - **注册表垃圾**、**无效快捷方式**、**使用痕迹**（清理注册表前自动 JSON 备份）。
- **内置一键时光机还原中心**：应用内直接列出历史注册表、HOSTS 与网卡 DNS 备份，随时一键还原。

### 2. 🚀 启动项管理 & 自启防回弹守护
- 统一管理 **注册表启动项 / 启动文件夹 / UWP 商店应用自启 (`AppModel StartupTask`)**、**系统服务项**、**计划任务**，实时标注当前后台运行内存占用。
- **自启防回弹守护盾**：基于 Win32 `RegNotifyChangeKeyValue`（事件驱动、平时 0% CPU 占用），自动拦截流氓软件偷偷重新恢复已禁止的开机自启。
- **与 Windows 任务管理器状态双向无损同步**（原生兼容 `StartupApproved`），支持智能建议、一键优化、优化历史随时恢复与忽略区。

### 3. 🛡️ 弹窗拦截（多屏混合 DPI 截图拦截 + IFEO 源头禁启 + 社区规则订阅）
- **低耗后台引擎**：PID 路径短期缓存 + 5 秒防抖合并写盘，降低约 90% 后台 CPU/磁盘 IO 消耗；全事件监听（`SHOW / LOCATIONCHANGE / NAMECHANGE / FOREGROUND`）。
- **四阶拦截策略 + UIPI 权限感知**：支持 **关闭窗口（含 `SC_CLOSE` 与隐藏移出兜底）**、**仅隐藏**、**强杀独立广告进程**、**IFEO 源头零闪烁禁启**（`systray.exe` 0ms 空桩，内置系统/主程序安全保护白名单）；普通权限遇到管理员弹窗时主动提示提权，杜绝静默假拦截。
- **全屏游戏 / 演示免打扰**：调用 `SHQueryUserNotificationState` 感知全屏状态，自动压制可疑浮窗并保护前台焦点不被抢走。
- **🎯 多屏混合 DPI 精准截图拦截 (`Ctrl + Alt + B`)**：使用 Win32 物理像素全虚拟屏定位，彻底根治“主屏 150% + 副屏 100%”等混合缩放下的高亮框与裁剪偏移。
- **📸 窗口记录快照 & 规则库活水化**：支持抓拍一闪而过的弹窗并点击放大预览；支持规则包 JSON 导入/导出与 GitHub [community_rules.json](community_rules.json) 一键在线更新。

### 4. 🌐 断网修复 & 全自动「假断网急救哨兵」
- **托盘常驻 × 断网修复主动联动（默认全自动关闭）**：后台轻量监听网络变化与代理端口存活，当代理软件退出后残留失效代理端口时，确认后 **自动静默关闭残留代理并 1 秒恢复直连**，同步托盘提醒。
- **十维深度网络诊断与修复**：
  1. 物理网卡硬件启用与连接状态检测
  2. IPv4 地址、子网掩码与默认网关冲突/网段校验
  3. Windows DHCP Client 服务检测与修复
  4. **三轨代理残留检测**：联合检查 **系统代理 (WinINET) + WinHTTP 代理 + 终端环境变量 (`HTTP_PROXY`/`HTTPS_PROXY`)** 端口存活状态，一键全清即时刷新直连
  5. **现代 TUN 虚拟网卡与假 DNS 残留检测**：精准识别 Clash / Mihomo / v2rayN / sing-box 退出后残留的 Wintun 网卡、异常路由与 `198.18.*` / `127.0.0.1` 假 DNS（代理运行中自动放行，崩溃残留时一键清理恢复）
  6. DNS 缓存服务与域名解析修复（自动备份原网卡 DNS 并支持还原）
  7. `HOSTS` 文件异常与门户劫持检测还原（修改前自动备份）
  8. LSP 与 Winsock2 协议目录完整性校验与重置
  9. 系统网络基础环境变量检查
  10. 本地网关 -> 公共节点 -> HTTP 网页三级连通延迟实测验证

### 5. ⚡ 开机静默自启 & 绿色便携模式
- **双模式自启**：普通权限下写入 `HKCU\...\Run`；管理员权限下自动升级为 **Windows 计划任务（最高权限免 UAC 弹窗静默自启）**。
- **绿色便携模式 (`portable.flag`)**：程序同目录存在 `portable.flag`（可在设置页一键开关）时，全部配置、规则、快照与备份自动存放于同目录 `CleanGuardData`，U 盘随插随用。

---

## 📦 下载与运行

1. 前往 [**Releases 页面**](https://github.com/sinholYip/CleanGuard/releases) 直接下载单文件 `CleanGuard.exe` 双击运行即可（支持 Windows 10 / Windows 11 64 位，无需安装额外运行时）。
2. **全局快捷键**：
   - `Ctrl + Alt + B`：启动截图拦截弹窗
   - `Ctrl + Alt + M`：快速呼出 / 隐藏主界面

---

## 🛠️ 从源码编译

本项目仅依赖 Windows 10 / 11 系统自带的 `.NET Framework 4.8`，无需安装额外第三方 NuGet 包：

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

编译产物将自动生成至 `bin\Release\CleanGuard.exe` 并同步至项目根目录 `CleanGuard.exe`。

# Clash 实时分流监控台 & 零硬编码跨机配置套装

专为 **Clash Verge (Rev) + Mihomo** 打造的独立 Windows 监控台与**零硬编码全局分流规则套装**：
- **零硬编码全局扩展脚本**（`clash-config/Script.js`）：不写死任何机场的节点名或分组名，自动生成 `🚀 主代理` 与 **`🤖 AI / Google`（美国优先自动测速 + 新加坡/其他解锁地区故障转移）**，并内置规则目标自检与 `try/catch` 兜底，彻底杜绝切换订阅或节点改名时 Clash 校验失败卡死的问题。
- **跨电脑一键同步/修复脚本**（`apply-clash-config.ps1` / `apply-clash-config.bat`）：在其他 Windows 电脑上一键应用相同规则、自动备份原配置、迁移旧自定义规则并清理冲突的旧单订阅硬编码脚本。
- **独立桌面托盘监控台**（`ClashMonitor.exe`）：直接通过 Mihomo 命名管道采集实时流量、延迟与规则，零第三方运行时依赖。

---

## 其他电脑一键部署 / 修复卡死订阅

### 方式 1：拉取仓库后一键双击（推荐，断网/代理异常也能用）

```powershell
git clone https://github.com/SwufeNinja/clash-llm.git
cd clash-llm
.\apply-clash-config.bat
```

或使用 PowerShell 命令（可按需加参数）：

```powershell
# 自动备份并部署 Script.js + 清理冲突旧脚本 + 重启 Clash Verge 立即生效
powershell -NoProfile -ExecutionPolicy Bypass -File .\apply-clash-config.ps1 -RestartClash

# 先演练预览，不改动任何文件
powershell -NoProfile -ExecutionPolicy Bypass -File .\apply-clash-config.ps1 -DryRun

# 同时覆写通用 TUN 模板 Merge.yaml（会自动保留已有局域网排除网段）
powershell -NoProfile -ExecutionPolicy Bypass -File .\apply-clash-config.ps1 -ApplyMerge -RestartClash
```

### 方式 2：单行 PowerShell 远程执行（免 clone，需当前可访问 GitHub）

```powershell
irm https://raw.githubusercontent.com/SwufeNinja/clash-llm/main/apply-clash-config.ps1 | iex
```

> 执行完后，如果未加 `-RestartClash`，请在 Clash Verge **「订阅」页点当前订阅卡片右上角的 `↻` 刷新图标**（或重启 Clash Verge）。刷新后在 **「代理」** 页顶部即可看到 **`🚀 主代理`** 和 **`🤖 AI / Google`**（默认选中 **`⚡ AI 故障转移` → `🇺🇸 美国自动`**）。

### 脚本自动完成的 5 件事

1. 自动定位 `%APPDATA%\io.github.clash-verge-rev.clash-verge-rev\profiles`。
2. 自动备份原 `Script.js`（`.bak-时间戳`）并写入零硬编码版本。
3. 自动迁移原 `Script.js` 监控台区的自定义规则（旧 `${SG_NODE}`/`${US_NODE}` 自动迁移为 `${AI_PROXY}`）。
4. 自动扫描并重置残留硬编码节点的单订阅脚本（如旧 `s*.js`），防止其覆盖全局脚本导致依然切不了订阅。
5. 若本机 `Merge.yaml` 为空白/默认模板（或传入 `-ApplyMerge`），自动写入通用 `gvisor` TUN 模板并保留原有局域网绕过网段。

---

## 监控台使用方式

* **直接运行**：双击 `ClashMonitor.exe`（或在开始菜单搜索 **Clash 监控台**），应用常驻右下角系统托盘并自动打开 `http://127.0.0.1:17890/`。
* **系统托盘菜单**：
  * **双击托盘图标**：打开监控台网页
  * **右键托盘图标**：切换「开机自动启动」、打开安装目录、重启监控服务或退出应用
* **重新编译（如修改了源码）**：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

## 核心功能

1. **实时网速与分流占比**：每秒刷新下载/上传速率曲线，区分展示 **代理 IP** 与 **原生 IP (`DIRECT`)** 的活跃连接数和流量占比。
2. **一键分流体检**：自动验证原生出口 IP（`myip.ipip.net`）、Google（代理）与 GitHub（代理）连通性及延迟。
3. **实时连接 & 按程序汇总**：查看每个进程（如 `Antigravity.exe`、`language_server.exe`、浏览器等）的实时连接、命中规则与出口链路，支持筛选与断开连接。
4. **节点切换与测速**：自动识别当前主策略组（优先 `🚀 主代理`，兼容任意机场分组名），支持一键切换和批量延迟测试。
5. **代理白名单管理**：自动定位 Clash Verge 全局扩展脚本（`Script.js`）或当前订阅扩展脚本，支持按类别查看、新增（可选 `🚀 主代理` / `🤖 AI / Google` / `DIRECT`）与删除规则。

## 目录结构

* `clash-config/Script.js`：零硬编码全局扩展脚本（美国优先 AI/Google + 防死锁自检）
* `clash-config/Merge.yaml`：通用 TUN + 节点记忆覆写模板
* `apply-clash-config.ps1` / `apply-clash-config.bat`：跨电脑一键部署与修复脚本
* `ClashMonitor.exe`：独立 Windows 系统托盘应用（内置监控 HTTP 服务与白名单热重载 API）
* `src/ClashMonitorApp.cs`：桌面应用完整源码
* `server.ps1`：PowerShell 版监控 HTTP 服务脚本
* `web/`：监控前端页面（直接修改后刷新浏览器即生效，无需重编译）
* `chrome-extension/`：Chrome 一键加代理扩展（网页打不开时一键加入白名单、热重载 Mihomo 并刷新页面）
* `build.ps1`：一键生成图标并编译 `.exe` 的脚本
* `start.bat`：快捷启动脚本

## Chrome 一键加代理扩展安装

1. 打开 Chrome 访问 `chrome://extensions/`，打开右上角 **开发者模式**。
2. 点击左上角 **加载已解压的扩展程序**，选择本仓库下的 `chrome-extension` 目录。
3. 将扩展图标固定到工具栏即可使用：支持点击弹窗一键添加、页面右键一键添加，或按快捷键 `Alt+Shift+P` 极速添加并刷新。

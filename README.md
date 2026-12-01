# Clash 实时分流监控台

专为本机 **Clash Verge (Rev) + Mihomo** 打造的零依赖本地监控网页：直接通过 Mihomo Windows 命名管道读取实时数据，无需开启外部控制 TCP 端口，也无需安装 Python/Node。

## 启动方式

* **一键启动**：双击 [start.bat](file:///e:/clash-llm/start.bat)（自动启动服务并打开浏览器 `http://127.0.0.1:17890/`）
* **命令行启动**：
  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File e:\clash-llm\server.ps1 -Port 17890
  ```

## 功能说明

1. **实时网速与分流占比**：每秒刷新下载/上传速率曲线，区分展示 **代理 IP** 与 **原生 IP (`DIRECT`)** 的活跃连接数和流量占比。
2. **一键分流体检**：自动验证原生出口 IP（`myip.ipip.net`）、Google（代理）与 GitHub（代理）连通性及延迟。
3. **实时连接 & 按程序汇总**：查看每个进程（如 `Antigravity.exe`、`language_server.exe`、浏览器等）的实时连接、命中规则与出口链路，支持筛选与断开连接。
4. **节点切换与测速**：展示 `🔰 选择节点` 下的全部节点，支持一键切换和批量延迟测试。
5. **代理白名单管理**：直接查看/新增代理白名单规则到扩展脚本 `sA480pUYUhl0.js`，并自动检测脚本是否需要重载生效。

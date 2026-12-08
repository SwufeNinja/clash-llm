# Clash 实时分流监控台（独立桌面托盘应用）

专为本机 **Clash Verge (Rev) + Mihomo** 打造的独立 Windows 托盘应用：直接通过 Mihomo 命名管道采集实时数据，**完全脱离 Antigravity 独立运行**，支持开机静默自启，零第三方运行时依赖。

## 使用方式

* **直接运行**：双击 [ClashMonitor.exe](file:///e:/clash-llm/ClashMonitor.exe)（或在 Windows 开始菜单搜索 **Clash 监控台**），应用将常驻右下角系统托盘并自动打开监控网页 `http://127.0.0.1:17890/`。
* **系统托盘菜单**：
  * **双击托盘图标**：打开监控台网页
  * **右键托盘图标**：支持切换「开机自动启动」、打开安装目录、重启监控服务或退出应用
* **开机自启动**：已自动写入当前用户启动项（`HKCU\Software\Microsoft\Windows\CurrentVersion\Run\ClashMonitor`，带 `--autostart` 参数开机静默驻留托盘，不弹窗）。

## 重新编译（如修改了源码）

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File e:\clash-llm\build.ps1
```

## 目录结构

* [ClashMonitor.exe](file:///e:/clash-llm/ClashMonitor.exe)：独立 Windows 系统托盘应用（内置监控 HTTP 服务与白名单热重载 API）
* [src/ClashMonitorApp.cs](file:///e:/clash-llm/src/ClashMonitorApp.cs)：应用完整源码
* [web/](file:///e:/clash-llm/web)：Claude 风格监控前端页面（直接修改后刷新浏览器即生效，无需重编译）
* [chrome-extension/](file:///e:/clash-llm/chrome-extension)：Chrome 一键加代理扩展（网页打不开时一键加入白名单、热重载 Mihomo 并刷新页面）
* [build.ps1](file:///e:/clash-llm/build.ps1)：一键生成图标并编译 `.exe` 的脚本
* [start.bat](file:///e:/clash-llm/start.bat)：快捷启动脚本

## Chrome 一键加代理扩展安装

1. 打开 Chrome 访问 `chrome://extensions/`，打开右上角 **开发者模式**。
2. 点击左上角 **加载已解压的扩展程序**，选择目录 `e:\clash-llm\chrome-extension`。
3. 将扩展图标固定到工具栏即可使用：支持点击弹窗一键添加、页面右键一键添加，或按快捷键 `Alt+Shift+P` 极速添加并刷新。

<div align="center">

<img src="assets/logo.svg" width="96" height="96" alt="WinCUA Logo" />

# WinCUA v2.0

**Windows 原生终极多 Agent 桌面总线（Computer Use MCP + CLI）**
*终极模式鼠标零干扰 · 多 Agent 共享 FIFO 队列 · COM 零界面直连 · 离线中文 OCR + 模板找图 · 8 大桌面软件开箱即用*

[![Version](https://img.shields.io/badge/Release-v2.0.0%20Ultimate-A855F7?style=flat-square)](https://github.com/qiubite0/win-cua/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11-0078D6?style=flat-square&logo=windows)](https://github.com/qiubite0/win-cua)
[![Runtime](https://img.shields.io/badge/.NET-9.0%20Native%20Daemon-512BD4?style=flat-square&logo=dotnet)](https://github.com/qiubite0/win-cua)
[![Node](https://img.shields.io/badge/Node.js-18%2B%20Zero%20Deps-339933?style=flat-square&logo=nodedotjs)](https://github.com/qiubite0/win-cua)
[![Agents](https://img.shields.io/badge/Multi--Agent-Antigravity%20%7C%20Claude%20%7C%20Codex%20%7C%20Cursor%20%7C%20CLI-0EA5E9?style=flat-square)](https://github.com/qiubite0/win-cua)
[![License](https://img.shields.io/badge/License-MIT-10B981?style=flat-square)](LICENSE)

[**项目详情页**](https://qiubite0.github.io/win-cua/) · [**下载 v2.0.0 一键安装包**](https://github.com/qiubite0/win-cua/releases/latest) · [**30 秒全生态安装**](#-30-秒全生态一键安装) · [**v2.0 API 文档**](server/api-reference.mjs)

</div>

---

## 🚀 WinCUA v2.0 带来了什么？

从 v1.x 的单窗无感脚本引擎，**WinCUA v2.0** 全面进化为 **零第三方依赖（0 npm 包 + 0 NuGet 包）的 Windows 多 Agent 共享桌面总线**：

### 1. ⚡ 终极模式（默认开启）—— 您的鼠标绝不打断 CUA，除非您点「终止」
- **默认 `humanYieldMode: "ultimate"`**：彻底关闭鼠标碰触暂停与 450ms 打字等待，您在主屏正常回微信、画图、甩鼠标，CUA 照常全速推进。
- **醒目红色「⏹ 终止」大按钮 + 全局急停**：底部极光灵动岛显示 `⚡ [agentId]` 状态与大号红色 **「⏹ 终止」** 按钮（外加全局热键 `Ctrl+Alt+Pause` 与终端命令 `wincua stop`），**唯一能停下它的只有您主动点终止**，且托盘右键可一键切回「柔和软暂停」。
- **高权限原子防抖 + 双屏隔离工位**：管理员权限下瞬时物理点击自带微秒级 `BlockInput` 防抖并无损归还光标；支持 `cua.monitors()` + `win.moveToMonitor(1, "center")` 一键将目标窗放到副屏安静干活。

### 2. 🤖 多 Agent 原生共享守护总线（彻底干掉 `BUSY_CONCURRENT` 互撞）
- **单实例常驻 `WinCuaDaemon_v2`**：监听本机 Named Pipe（`\\.\pipe\WinCuaDaemon_v2`）+ 回环鉴权 HTTP JSON-RPC（`http://127.0.0.1:17892`，随机 Bearer Token 仅存本机）。
- **公平 FIFO 自动排队**：**Antigravity、Claude Code、Codex、Cursor、以及全局 `wincua` CLI** 可同时连接同一守护内核；读操作并发，批任务自动公平排队（灵动岛实时显示 `⚡ [claude-code] ... · 排队1`），客户端异常断开自动释放锁防死锁。

### 3. 🛡️ 穿透管理员窗口（UIPI）+ 进程全生命周期掌控
- **高权限守护模式**：内置标准 UAC 提权计划任务脚本 [`scripts/Enable-AdminDaemon.ps1`](scripts/Enable-AdminDaemon.ps1)（一次授权，非管理员 Agent 亦可无缝通过 Named Pipe 操控管理员版 Revit / AutoCAD / 广联达 / 系统安装器）。
- **进程管理 `cua.process.*`**：`launch` / `launchOrFocus` / `list` / `kill`，自动剥离 `ELECTRON_RUN_AS_NODE` 防止 Electron 桌面客户端秒退。

### 4. 🔥 四级零干扰执行栈（COM → 8 大软件适配器 → UIA/零污染剪贴板 → 视觉兜底）
- **L0 零鼠标 COM 直连（`cua.com.*`）**：直连已打开的 **Excel / AutoCAD / Word / WPS**，读写单元格公式、发 CAD 指令、读图层、导出 PDF，**连窗口都不用切、光标零移动**。
- **L1 8 大高频桌面软件实战适配器（`cua.apps.*`）**：开箱即用，告别重复写选择器（详见下表）。
- **L2 原生 UIA Pattern + 零污染剪贴板**：真实 `toggle(node, true/false)`（幂等开关）、`select`、`expand`、`collapse`、`setRange`、`drag`、`contextMenu`；原生 Win32 `OpenClipboard` + `OleFlushClipboard` + `WM_PASTE` 实现中文不丢字粘贴与 `CF_HDROP` 发文件，**自动备份并在粘贴后无损还原您的原有剪贴板**。
- **L3 视觉识别全家桶**：
  - **本机原生离线中英 OCR**：调用 Windows 内置 `Windows.Media.Ocr`（`zh-Hans-CN` + `en-US`）+ **2 倍 `Fant` 超分**与窗口坐标自动回算，`win.ocr()` / `win.findText()` / `win.clickText()` 攻克微信 4.x / CAD 画布 / WPS 自绘盲区；
  - **纯 C# `LockBits` 模板找图**：`win.findImage(tplPng)` / `win.clickImage()` 精准命中无文字纯图标按钮；
  - **画面稳定等待**：`win.waitVisualStable()` / `win.waitVisualChange()` 自动判定加载或渲染完成。

---

## 🧩 8 大内置桌面软件实战适配器（`cua.apps.*`）

| 适配器 | 覆盖软件 / 窗口 | 核心开箱即用能力 |
| :--- | :--- | :--- |
| **`cua.apps.fileDialog`** | 全软件 `#32770` 打开/保存框 | `selectFile(path)` / `saveAs(path)`：直填 `文件名(N)` 完整路径 + 自动确认覆盖，告别逐层翻目录 |
| **`cua.apps.cad`** | AutoCAD / 浩辰 / 中望 CAD | COM 零鼠标优先 + UIA/OCR 兜底：`info()`、`sendCommand()`、`runCommands()`、`readHistory()`、`openDwg()`、`saveAs()` |
| **`cua.apps.revit`** | Autodesk Revit 2018–2024 | 外部弹窗协同：`getDialogs()`、`dismissWarning()`、`openFile()`、`clickRibbonTab()` |
| **`cua.apps.wechat`** | 微信 3.x/4.x & 企业微信 | `searchChat()`、`readMessages()`、`sendText(..., { confirm })`、`sendFile(..., { confirm })`（**内置 `confirm: true` 防误发锁**） |
| **`cua.apps.excel`** | Microsoft Excel / WPS 表格 | COM 零鼠标优先 + TSV 剪贴板回退：`info()`、`gotoCell()`、`writeRange()`、`readRange()`、`exportPdf()`、`saveAs()` |
| **`cua.apps.word`** | Microsoft Word / WPS 文字 | COM 直连读写：`info()`、`readText()`、`appendText()`、`exportPdf()`、`saveAs()` |
| **`cua.apps.explorer`** | Windows 资源管理器 | `navigate(folder)`、`getCurrentPath()`、`newFolder(name)` |
| **`cua.apps.browser`** | 已登录本机 Edge / Chrome | `navigate(url)`、`newTab()`、`closeTab()`、`nextTab()`、`ocrPage()`、`saveDialog()` |

---

## 🏗️ v2.0 架构总览

```mermaid
flowchart LR
    A1["Antigravity"] --> B["MCP Server / wincua CLI<br/>Zero-Deps Node.js"]
    A2["Claude Code"] --> B
    A3["Codex / Cursor"] --> B
    B -->|Named Pipe WinCuaDaemon_v2| D["WinCuaDaemon v2.0<br/>.NET 9 单实例共享内核 + FIFO 队列"]
    B -->|Loopback HTTP + Bearer| D
    D --> L0["L0 零鼠标 COM 直连<br/>Excel / AutoCAD / Word / WPS"]
    D --> L1["L1 8 大软件实战适配器<br/>cua.apps.*"]
    D --> L2["L2 原生 UIA Pattern & Win32<br/>零污染剪贴板 / 拖拽 / 双屏调度"]
    D --> L3["L3 视觉兜底引擎<br/>2x 离线中英 OCR / LockBits 找图 / 帧稳定"]
    D --> HUD["⚡ 终极模式极光灵动岛<br/>大号红色「⏹ 终止」+ Ctrl+Alt+Pause"]
```

---

## 🚀 实测性能基准（Windows 11）

| 测试指标 | 传统同步 UIA / 截图派 | **WinCUA v2.0** | 亮点 |
| :--- | ---: | ---: | :--- |
| **核心 6 步写入/勾选/点击合计** | `12,172 ms` | **`23 ms`** | **529× 提速 · 物理光标零移动** |
| **14 步表单全流程（含极光 HUD）** | `13,082 ms` | **`667 ms`** | 单次本地批处理零往返 |
| **双 Agent 并发执行（Claude + Codex）** | 报错 `BUSY_CONCURRENT` | **`724 ms` FIFO 平滑串行** | 共享同一常驻 Daemon 0 冲突 |
| **纯 C# 模板找图 `findImage`（72×44 图标）** | 需 Python/OpenCV | **毫秒级 `score=1.0000`** | 0 第三方库纯 `LockBits` |
| **外部依赖体积** | 数百 MB venv | **0 npm 包 + 0 NuGet 包** | 纯原生轻量 |

---

## ⚡ 30 秒全生态一键安装

### 环境要求
- Windows 10 / 11 (x64)
- **Node.js 18+**（推荐 Node 20 / 22 / 24）
- **.NET 9 Desktop Runtime**（若本机已装 .NET 6/8/9/10 SDK 会自动编译适配；否则运行 `winget install Microsoft.DotNet.DesktopRuntime.9`）

### 方式一：下载 Release 一键安装（推荐）
1. 前往 [Releases](https://github.com/qiubite0/win-cua/releases/latest) 下载 `win-cua-v2.0.0.zip` 并解压；
2. 双击 **`一键安装.bat`**，回车即可一键安装到 **Antigravity + Claude Code + Codex + 全局 `wincua` CLI** 并自动完成自检。

### 方式二：源码克隆安装
```powershell
git clone https://github.com/qiubite0/win-cua.git
cd win-cua
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

### 开启管理员高权限模式（可选，穿透 UIPI 操控管理员版 Revit / AutoCAD / 安装器）
```powershell
powershell -ExecutionPolicy Bypass -File "$env:USERPROFILE\.gemini\config\plugins\win-cua\scripts\Enable-AdminDaemon.ps1"
# 如需切回普通用户权限：运行 Disable-AdminDaemon.ps1
```

---

## 💻 全局 `wincua` CLI 与代码示例

### 任意终端 / 脚本一行直控
```powershell
wincua status                        # 查看共享总线状态、高权限(isElevated)、终极模式与排队数
wincua monitors                      # 查看多屏分辨率与工作区坐标
wincua mode ultimate                 # 开启终极模式（鼠标零干扰，仅点终止才停）
wincua mode soft_pause               # 切回柔和软暂停（鼠标碰目标窗暂停，离开 2.5s 自动续跑）
wincua stop                          # 紧急终止当前及所有排队任务
wincua run "return await cua.monitors()"
```

### 示例 1：双屏隔离 + 零鼠标 COM 直连 Excel & AutoCAD
```js
// 1. 零鼠标 COM 读写 Excel（不切窗口、不动鼠标）
const xl = await cua.com.excel.writeRange("A1", [["项目", "管径", "数量"], ["冷冻水主干管", "DN150", 48]]);

// 2. 零鼠标向已打开 AutoCAD 发批处理命令并读取图纸信息
const cad = await cua.apps.cad.attach();
await cad.win.moveToMonitor(1, "center"); // 把 CAD 安静放到副屏
const cadInfo = await cad.info();
await cad.runCommands(["_ZOOM", "E", "_QSAVE"]);

cua.done();
return { xl, cadInfo };
```

### 示例 2：离线中文 OCR + 纯图标模板找图 + 微信安全发文件
```js
// 自绘界面走 2x 离线中文 OCR 或 LockBits 模板找图
const win = await cua.findWindow({ titleContains: "商业授权" });
const hit = await win.clickText("同步云端列表");
await win.waitVisualStable({ quietMs: 500 });

// 微信发送文件（未传 confirm: true 时自动 dry-run 拦截防误发）
const wx = await cua.apps.wechat.attach();
const sent = await wx.sendFile("文件传输助手", "D:\\deliver\\package.zip", { confirm: true });

cua.done();
return { hit, sent };
```

---

## 🛡️ 默认策略配置（`state/policy.json`）

```json
{
  "requireAuthForWrite": false,
  "allowPhysicalFallback": true,
  "stopOnLockScreen": false,
  "humanYieldMode": "ultimate",
  "humanResumeIdleMs": 2500,
  "humanPauseMaxWaitMs": 60000,
  "standbyAfterBatchMs": 4500,
  "overlayEnabled": true,
  "allowedProcesses": [],
  "blockedProcesses": []
}
```

---

## 📄 License

本项目采用 [MIT License](LICENSE) 开源，欢迎 Star、Issue 与 PR。

<div align="center">

<img src="assets/logo.svg" width="88" height="88" alt="WinCUA Logo" />

# WinCUA v4.0

**OS 级自治 Windows 桌面内核（MCP + CLI + Live Studio）**
*WGC+D3D11 零遮挡 GPU 63.5 FPS · 零落盘内存视觉 · Ghost 幽灵隐身窗口 · DangerGuard 中英高危硬拦截 · 三源事件触发器 · 0 npm / 0 NuGet 跨机直跑*

[![Version](https://img.shields.io/badge/Release-v4.0.0%20OS--Kernel-10B981?style=flat-square)](https://github.com/qiubite0/win-cua/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?style=flat-square&logo=windows)](https://github.com/qiubite0/win-cua)
[![Runtime](https://img.shields.io/badge/.NET-9.0%20WGC%20%2B%20COM%20UIA%203.0-512BD4?style=flat-square&logo=dotnet)](https://github.com/qiubite0/win-cua)
[![Node](https://img.shields.io/badge/Node.js-18%2B%20Zero%20Deps-339933?style=flat-square&logo=nodedotjs)](https://github.com/qiubite0/win-cua)
[![Agents](https://img.shields.io/badge/Multi--Agent-Antigravity%20%7C%20Claude%20%7C%20Codex%20%7C%20Cursor%20%7C%20CLI-0EA5E9?style=flat-square)](https://github.com/qiubite0/win-cua)
[![License](https://img.shields.io/badge/License-MIT-A855F7?style=flat-square)](LICENSE)

[**项目宣传主页**](https://qiubite0.github.io/win-cua/) · [**下载 v4.0.0 一键安装包**](https://github.com/qiubite0/win-cua/releases/latest) · [**30 秒全生态安装**](#-30-秒全生态一键安装) · [**v4.0 API 文档**](server/api-reference.mjs)

<br />

<img src="assets/hero-v4.0.png" width="100%" alt="WinCUA v4.0 OS 级自治桌面内核架构总览" />

</div>

---

## 🔥 WinCUA v4.0 八大跨代能力突破

在 v3.0「内核 `SetWinEventHook` + `DialogAutoPilot` 0–16 ms 弹窗自治 + 原生 COM UIA 3.0」之上，**WinCUA v4.0** 全面突破了最后一块 GPU 高频截帧短板，并面向全开源社区新增七大硬核能力，依然严守 **0 npm 包 + 0 NuGet 包** 零依赖架构，所有 Windows 10 (1903+) / 11 用户下载即用：

| # | 核心突破 | 技术原理与实测价值 |
| :-: | :--- | :--- |
| **1** | **🚀 WGC + D3D11 零遮挡 GPU 逐窗捕获** | 纯 COM vtable 直调 Windows Graphics Capture（无黄框、无鼠标指针），在被遮挡的活体 Revit 2018（`1780×1190`）上实测 **`63.5 FPS`（`15.75 ms/帧`）**，对比旧版 `PrintWindow`（`8.3 FPS / 120.64 ms`）提速 **7.7×**；既比 DXGI 更稳（被遮挡也能截），又支持全屏 GPU 截帧与自动 `PrintWindow` 兜底。 |
| **2** | **🧠 零落盘内存视觉引擎** | `waitVisualStable`、`waitVisualChange` 与模板找图直接在 GPU BGRA 内存块（48×36 亮度网格 `<0.3 ms`）完成，实测 `state/captures` 写入 **`0` 个文件**，告别海量临时 PNG 与磁盘抖动。 |
| **3** | **👻 Ghost Mode 幽灵隐身窗口** | `win.enterGhostMode({ alpha: 1, clickThrough: true })` 让自动化窗口对人眼完全隐身且鼠标穿透，但 **WGC GPU 仍可在 `35 ms` 内清晰捕获原画**，单屏用户也能边办公边让 AI 后台跑软件；退出或紧急停止时自动 100% 还原窗口样式。 |
| **4** | **🛡️ DangerGuard 中英文高危语义硬护栏** | 默认拦截中英文破坏性按钮（`永久删除 / 格式化 / 清空 / 确认支付 / 转账 / Delete Permanently / Format / Wipe` 等），未显式传入 `{ force: true }` 直接抛 `DANGER_ACTION_BLOCKED`，且在 `DialogAutoPilot` 内强制生效，杜绝 AI 幻觉误删。 |
| **5** | **🔔 三源桌面事件触发器引擎** | `cua.triggers` 常驻后台同时监听 **`window`**（内核 `SetWinEventHook`）、**`clipboard`**（Win32 `AddClipboardFormatListener` `<1 ms`）与 **`visual`**（GPU 零落盘差分）三类事件，支持 AI 响应“剪切板出现某内容 / 某进度条停止变化 / 某报错窗弹出”。 |
| **6** | **🩹 自愈语义操作 + Electron 无障碍唤醒** | `win.smartClick` / `win.smartFill` 自动执行「UIA 3.0 → `WM_GETOBJECT` 唤醒无障碍树 → 2x 离线中文 OCR」自愈降级链；`process.launch(..., { enableAccessibility: true })` 一键注入 `--force-renderer-accessibility` 打通微信 / VS Code / 飞书等 Electron/Chromium 应用。 |
| **7** | **📼 参数化宏录制回放 + 4 大双语预设包** | `cua.macro.{save,list,run,delete}` 支持 `{{var}}` 模板变量零 LLM 毫秒复跑；`cua.autopilot.armPreset` 开箱内置 `revitSafe`、`installerNext`、`officeSafe`、`browserNoise` 四大中英双语安全弹窗预设。 |
| **8** | **🎬 内嵌 Live Studio 实时控制台 + 元素拾取器** | 守护进程原生托管 **`GET /studio`** 暗黑单页监控台与 **`GET /stream`** GPU 实时 MJPEG 视频流（零额外前端依赖）；`wincua pick` / `cua.elementAtPoint()` 一秒直接吐出可直接粘贴的定位代码片段。 |

---

## 📊 v4.0 实测硬核基准 & 六大工具全景横向评测

<div align="center">
<img src="assets/benchmark-v4.0.png" width="100%" alt="WinCUA v4.0 真机实测基准（Windows 11 + 活体 Revit 2018）" />
<br /><br />
<img src="assets/comparison-v4.0-16x9.png" width="100%" alt="WinCUA v4.0 vs Windows-MCP / CLI-Anything / trycua / Codex / 进程内 MCP 16:9 全景评测" />
</div>

| 实测场景（Windows 11 · 活体非前台 Revit 2018） | 传统方案 / 旧版 | **WinCUA v4.0 实测** | 核心突破 |
| :--- | ---: | ---: | :--- |
| **被遮挡 Revit 逐窗连续截帧（`1780×1190`）** | `8.3 FPS` (`120.64 ms`) | **`63.5 FPS` (`15.75 ms/帧`)** | **7.7× 提速 · WGC+D3D11 零遮挡无黄框** |
| **Ghost Mode 隐身窗（`alpha=1` 穿透）捕获** | 不可见 / 被遮挡失明 | **`35 ms` 全清晰原画** | **人眼 0 感知 · WGC GPU 穿透捕获** |
| **视觉稳态检测（`waitVisualStable` 6 帧）** | 每帧写磁盘 PNG | **`0` 磁盘文件写入** | **GPU BGRA 内存直算差分（`<0.3 ms`）** |
| **连续 5 个真实 `#32770` 模态弹窗消解** | `~100,000 ms`（多轮 LLM） | **`316 ms` 总计（`0–16 ms`/个）** | **0 次 LLM 往返 · 100% 审计日志** |
| **DangerGuard 中英文破坏性按钮拦截** | 易被 AI 幻觉误点 | **`100%` 硬拦截 / `1 ms` force 放行** | **中英双语高危语义内核锁** |
| **内嵌 Live Studio + 实时视频流** | 需额外推流工具 | **HTTP 200 · 8 帧连续 MJPEG 推流** | **浏览器直看 AI 干活 + 一键急停** |
| **活体 Revit 2018 主窗交互控件扫描** | `15,115 ms`（UIA 2.0） | **`2,837 ms`** | **5.3× 提速 · `budgetMs` 防卡死** |
| **核心 6 步表单写入/勾选/点击合计** | `12,172 ms` | **`23 ms`** | **529× 提速 · 光标移动 `0 px`** |

---

## 🧩 8 大内置桌面软件实战适配器（`cua.apps.*`）

| 适配器 | 覆盖软件 / 窗口 | 核心开箱即用能力 |
| :--- | :--- | :--- |
| **`cua.apps.revit`** | Autodesk Revit 2018–2026 | `armSafeAutoDismiss()` 双语弹窗护航、`inspectDialog()`（`2ms`）、`dismissAllWarnings()`、`clickRibbonTab()` |
| **`cua.apps.fileDialog`** | 全软件 `#32770` 打开/保存框 | `selectFile(path)` / `saveAs(path)`：直填完整路径 + 自动确认覆盖 |
| **`cua.apps.cad`** | AutoCAD / 浩辰 / 中望 CAD | COM 零鼠标优先 + UIA/OCR 兜底：`info()`、`sendCommand()`、`runCommands()`、`readHistory()`、`openDwg()`、`saveAs()` |
| **`cua.apps.wechat`** | 微信 3.x/4.x & 企业微信 | `searchChat()`、`readMessages()`、`sendText(..., { confirm })`、`sendFile(..., { confirm })`（**强制 `confirm: true` 防误发锁**） |
| **`cua.apps.excel`** | Microsoft Excel / WPS 表格 | COM 零鼠标优先 + TSV 剪贴板回退：`info()`、`gotoCell()`、`writeRange()`、`readRange()`、`exportPdf()`、`saveAs()` |
| **`cua.apps.word`** | Microsoft Word / WPS 文字 | COM 直连读写：`info()`、`readText()`、`appendText()`、`exportPdf()`、`saveAs()` |
| **`cua.apps.explorer`** | Windows 资源管理器 | `navigate(folder)`、`getCurrentPath()`、`newFolder(name)` |
| **`cua.apps.browser`** | 已登录本机 Edge / Chrome | `navigate(url)`、`newTab()`、`closeTab()`、`nextTab()`、`ocrPage()`、`saveDialog()` |

---

## ⚡ 30 秒全生态一键安装

### 环境要求
- Windows 10 (1903+) / Windows 11 (x64)（旧版 Win10 自动无缝降级 `PrintWindow`）
- **Node.js 18+**（推荐 Node 20 / 22 / 24）
- **.NET 9 Desktop Runtime**（若本机已装 .NET 6/8/9/10 SDK 会自动编译适配；否则运行 `winget install Microsoft.DotNet.DesktopRuntime.9`）

### 方式一：下载 Release 一键安装（推荐）
1. 前往 [Releases](https://github.com/qiubite0/win-cua/releases/latest) 下载 `win-cua-v4.0.0.zip` 并解压；
2. 双击 **`一键安装.bat`**，回车即可一键接入 **Antigravity + Claude Code + Codex + 全局 `wincua` CLI** 并完成自检。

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

## 💻 v4.0 实战代码示例

### 示例 1：WGC 零遮挡 GPU 截帧 + Ghost 隐身窗 + 零落盘等待
```js
const revit = await cua.findWindow({ process: "revit" });
// 1. 实测 63.5 FPS WGC GPU 性能对比
const bench = await revit.benchmarkCapture(30);
// 2. 零落盘内存帧差分：等视图渲染彻底稳定（0 文件写盘）
const stable = await revit.waitVisualStable({ stableMs: 400, intervalMs: 80 });

// 3. 把辅助窗口设为幽灵隐身态（人眼完全看不见 + 鼠标穿透，但 WGC GPU 照常 35ms 清晰捕获）
const note = await cua.findWindow({ process: "notepad" });
await note.enterGhostMode({ alpha: 1, clickThrough: true });
const shot = await note.screenshot({ format: "jpeg", quality: 85, useGpu: true });
await note.exitGhostMode();

cua.done();
return { speedup: bench.speedupFactor, zeroDisk: stable.zeroDisk, shot: shot.method };
```

### 示例 2：4 大弹窗预设 + DangerGuard 护栏 + 参数化宏零 LLM 复跑
```js
// 一键开启双语安全弹窗护航（revitSafe / installerNext / officeSafe / browserNoise）
await cua.autopilot.armPreset("revitSafe");

// 录制并复跑零 LLM 宏（支持 {{var}} 模板变量）
cua.macro.save("wait_revit_ready", [
  { op: "findWindow", process: "{{proc}}" },
  { op: "waitVisualStable", opts: { stableMs: 300, intervalMs: 60 } }
], { description: "等待 Revit 视图渲染稳定" });
const runRes = await cua.macro.run("wait_revit_ready", { proc: "revit" });

// 注册剪贴板 / 窗口 / 视觉三源事件触发器
await cua.triggers.add({ id: "watch-clip", kind: "clipboard", pattern: "https://" });

cua.done();
return { runRes, studioUrl: cua.studioUrl() };
```

### 示例 3：全局 `wincua` v4.0 CLI 一行直控
```powershell
wincua status                 # 查看版本、WGC GPU 引擎、UIA 3.0、UIPI 提权与队列
wincua digest                 # <200 Token 全局桌面摘要（多屏/窗口/光标/剪贴板）
wincua pick 2000              # 2 秒后拾取鼠标下控件并直接输出可粘贴代码
wincua bench 459944 30        # 对指定窗口跑 WGC GPU vs PrintWindow 30 帧基准
wincua studio                 # 直接在浏览器打开 WinCUA v4.0 Live Studio 实时视频控制台
wincua ghost-restore          # 一键复原全部 Ghost Mode 隐身窗口
wincua macro list             # 列出已保存的零 LLM 参数化宏
wincua stop                   # 紧急终止当前及所有排队任务（同步还原全部幽灵窗）
```

---

## 📄 License

本项目采用 [MIT License](LICENSE) 开源，欢迎 Star、Issue 与 PR。

<div align="center">

<img src="assets/logo.svg" width="88" height="88" alt="WinCUA Logo" />

# WinCUA v6.0 OmniStream

**无限制全实时 Windows 桌面 AI 内核：融合 OpenAI Skydive 实时流 + DSH 确定性原语并反超其平台与额度上限 · 20 真实连击 0.68ms · 32–46ms 零落盘内存 OCR · 多窗并行 · 屏幕画圈教学 · 双按 Esc 零漏发原子急停**
*<sub>底层内核：Always-Warm StreamEngine（&lt;1ms 热帧 / WebSocket `/live` + SSE 脏区推流）· 零落盘内存 WinRT OCR（~35ms + `act` Tier-4 兜底）· HyperExecutor 4 档调速 + 多窗并发 · 16kHz PCM 麦克风 VAD + LivePilot · 完整连续手势 + 0 依赖原生 CDP 浏览器/WebView2 DOM 直连 · UIA 语义锁定屏幕圈注教学（CoachOverlay）· Shadow UI Graph + 色彩感知 GPU ROI（-92.2%）+ 0-Token 语义蓝图 + WGC 12 FPS 非抢焦 PiP · 0 npm / 0 NuGet 跨机直跑</sub>*

[![Version](https://img.shields.io/badge/Release-v6.0.0%20OmniStream-10B981?style=flat-square)](https://github.com/qiubite0/win-cua/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?style=flat-square&logo=windows)](https://github.com/qiubite0/win-cua)
[![Runtime](https://img.shields.io/badge/.NET-9.0%20WGC%20%2B%20WinRT%20OCR%20%2B%20UIA3-512BD4?style=flat-square&logo=dotnet)](https://github.com/qiubite0/win-cua)
[![Node](https://img.shields.io/badge/Node.js-18%2B%20Zero%20Deps-339933?style=flat-square&logo=nodedotjs)](https://github.com/qiubite0/win-cua)
[![Agents](https://img.shields.io/badge/Multi--Agent-Antigravity%20%7C%20Claude%20%7C%20Codex%20%7C%20ZeroMod%20%7C%20CLI-0EA5E9?style=flat-square)](https://github.com/qiubite0/win-cua)
[![Tests](https://img.shields.io/badge/Real%20Tests-17%2F17%20PASS-22C55E?style=flat-square)](#-真机实测基准--1717-项不变量全量验收)
[![License](https://img.shields.io/badge/License-MIT-A855F7?style=flat-square)](LICENSE)

[**项目宣传主页**](https://qiubite0.github.io/win-cua/) · [**v6.0 六大破圈引擎**](#-v60-omnistream-六大破圈引擎全面融合并反超-openai-skydive--dsh) · [**全景硬核对比**](#-深度对比wincua-v60-vs-openai-skydive--dsh--传统像素-cua) · [**17/17 实机压测**](#-真机实测基准--1717-项不变量全量验收) · [**30 秒安装**](#-30-秒全生态一键安装)

<br />

<img src="assets/summary-v6.0.png" width="100%" alt="WinCUA v6.0 OmniStream 一图流总结大图：六大破圈引擎、Skydive 全维度对比与 17/17 实机验收" />

</div>

---

## 🚀 v6.0 OmniStream 六大破圈引擎（全面融合并反超 OpenAI Skydive & DSH）

1. **📡 变化驱动实时视觉流 + 16kHz 麦克风全双工（Windows 原生 Skydive）**：
   - `StreamEngine` 常驻 WGC/RAM 环形缓冲（**热帧 5.7–7.6ms，静态 0% CPU 休眠**），仅在画面 RGB 脏块或 UIA 发生变化时通过 **WebSocket `/live`** 与 **SSE `/stream/events`** 推送增量帧，彻底告别 Skydive 高速档每周 2.7 小时的云端视觉额度焦虑；
   - 内置 `AudioCaptureEngine`（纯 `winmm.dll` 16kHz PCM + 实时 RMS VAD）与 `server/live-pilot.mjs`（`wincua live`），在 Windows 上原生实现「边说边看边操作」实时多模态驾驶。
2. **🔎 零落盘内存 WinRT OCR（32–46ms）+ `win.act` Tier-4 语义兜底**：
   - `NativeOcrEngine` 进程内直接通过原生 WinRT COM ABI 调用系统 `Windows.Media.Ocr` 读取 GPU/RAM BGRA 内存帧，**0 磁盘写入、0 PowerShell 进程启动（提速 ~20×）**；
   - 遇到微信 4.0 Qt、AutoCAD、广联达、画布软件等无 UIA 节点界面时，`win.act` 自动降级 Tier-4 文字精确定位并支持 `clickText` / `waitText` 一击命中。
3. **⚡ HyperExecutor 突发连击 + 4 档调速 + 多窗并行**：
   - 开放 `demo / normal / fast / hyper` 四档速度调节（默认 `fast`）；
   - `cua.burst(hwnd, ops, { speed: "hyper" })` 驱动内零 IPC 管道实测 **20 次真实按钮连击仅 0.68–1.62ms**（均摊 `0.034–0.081ms/击`）；
   - `cua.parallel([...])` 后台无鼠标同时操作 2–4 个窗口（实测双窗各 5 击并行仅 **3–4ms**），主屏照常画 Revit 或回微信。
4. **🎯 UIA 语义锁定屏幕圈注教学（`CoachOverlay`）**：
   - `win.coach({ target, shape: "circle|box|arrow|spotlight", text, color, waitForUserClick })` 直接在任意软件上画高清防锯齿圆圈/框/箭头/聚光灯与中文气泡；
   - 以 30Hz 绑定 UIA/OCR 真实控件位置随窗移动不飘移，开启 `WDA_EXCLUDEFROMCAPTURE` 绝不污染截图，支持等待小白点击后再自动推进下一步。
5. **🖱️ 完整连续物理手势 + 0 依赖原生浏览器/WebView2 CDP 直连**：
   - 补齐 `hover`、`drag`、`dragPath`（多点路径拖拽）、`mouseDown/Up`、`keyDown/Up`、`holdKey`、`zoom` 与每显示器独立 DPI 换算，打通 CAD/PS/滑块/画布全交互；
   - `server/cdp-bridge.mjs`（0 npm 依赖原生 WebSocket）直接接管 Edge / Chrome / Electron / VS Code / 飞书 / Revit WebView2 DOM，**&lt;5ms 精准读写网页元素**。
6. **🔓 零人工限制直通 + 双按 `Esc` 原子零漏发急停 + 实时纠偏 + OS 事件总线**：
   - 全面移除烦人确认弹窗与人为限制（默认 `DangerGuardEnabled=false`、`RequireAuthForWrite=false`、Focus/Keyboard/Pointer 全通、微信直发零阻塞）；
   - 物理键盘 **双按 `Esc`（&lt;800ms）** 触发 `CancellationToken` 每微步原子取消（**0 在途漏发**）；`cua.steer(note)` 中途改口实时注入；`cua.os.*` 通过 `FileSystemWatcher` 与剪贴板序列号监听 `.dwg`/下载落地毫秒唤醒。
   - **完整继承 v5.0 五大闭环底座**：Shadow UI Graph（`&lt;1ms` 热命中，136–184× 提速）、因果三通道自愈 + `RouteOracle`、色彩感知 GPU 脏块 ROI（像素 `-92.2%` / 体积 `-89.0%`）、0-Token 语义蓝图本地复跑（`184–296ms`）、WGC 12 FPS 原生悬浮 PiP 与 `[secure]` 密码框根脱敏。

---

## ⚔️ 深度对比：WinCUA v6.0 vs OpenAI Skydive / DSH / 传统像素 CUA

| 核心工程维度 | **WinCUA v6.0 OmniStream** | OpenAI Skydive (2026.12) | DSH Computer Use / 传统 CUA |
| :--- | :--- | :--- | :--- |
| **支持平台** | **Windows 10/11 原生内核** | 仅 macOS（Windows 未出） | macOS 或慢速轮询截屏 |
| **实时视觉成本** | **变化脏区推流 + GPU ROI (-92.2%)，静态 0 额度** | Pro 500 最快档仅 2.7h/周 | 全图轮询，Token 消耗极高 |
| **本地执行吞吐** | **20 真实连击 0.68ms + 多窗并行 (3–4ms)** | 178ms/步（322 clicks/min） | 1500–4500ms/步 单窗串行 |
| **无控件树软件** | **32–46ms 零落盘内存 WinRT OCR + SoM/网格** | 纯云端像素猜测，无 UIA | 外部 PowerShell OCR ~800ms |
| **网页 / Electron / WebView2** | **&lt;5ms 零依赖原生 CDP DOM 直连** | 像素点击，受缩放/遮挡影响 | 慢速 UIA 树或坐标盲点 |
| **屏幕教学圈注** | **UIA/OCR 30Hz 锁定不飘移 + 等用户点击** | 静态像素画圈，拖窗飘移 | 不支持 |
| **紧急打断与纠偏** | **双按 `Esc` 0 漏发原子急停 + `SteerMailbox`** | 暂停时在途动作仍可能漏发 | 无实时中途改口 |
| **人工限制与隐私** | **零人工限制直通 · 阅后即焚零落盘内存帧** | 高危固定停顿 · 全屏上传云端 | 频繁弹窗确认打断流程 |

---

## 📊 真机实测基准 & 17/17 项不变量全量验收

<div align="center">
<img src="assets/benchmark-v6.0.png" width="100%" alt="WinCUA v6.0 OmniStream 真机实测基准与 17/17 自动化验收" />
</div>

> 同口径诚实声明：WinCUA 是本地 OS 执行与感知内核，不夸大替代云端大模型远端 TTFT；下表数据全部来自本机 Windows 11 x64 (`dotnet build -c Release` 0 警告 0 错误) 上 `test_v60_omnistream.py` (10/10) + `test_v50_breakthrough.py` (7/7) 真实自动化测试输出。

| 实测场景（Windows 11 x64 真机） | 对比基线 | **WinCUA v6.0 实测** | 核心突破 |
| :--- | ---: | ---: | :--- |
| **HyperExecutor 20 次真实按钮连击** | `~3,560 ms` (Skydive 178ms/击) | **`0.68–1.62 ms` (`0.034ms/击`)** | **驱动内零 IPC 突发管道 · CLICK_COUNT=21** |
| **双真实窗口各 5 击并发执行** | 单窗串行 + 抢焦点 | **`3–4 ms`（零抢焦点）** | **多窗后台并行协作** |
| **Always-Warm 零落盘内存截屏** | `120 ms` (冷截屏落盘) | **`5.7–7.6 ms`（0 磁盘文件）** | **热帧环缓冲 + 阅后即焚** |
| **进程内 WinRT 零落盘内存 OCR** | `~800 ms` (外部 PowerShell) | **`32–46 ms`（提速 ~20×）** | **直接吃 RAM BGRA 帧 + `act` Tier-4** |
| **Shadow UI 图零脏热命中** | `68–92 ms`（冷扫） | **`0.0 ms`（`&lt;1 ms`）** | **136–184× 提速 · SetWinEvent+RGB 双检** |
| **色彩感知 GPU 脏块 ROI 差分截图** | `25,316 B` (`760×500`) | **`2,792 B` (`207×143`)** | **像素 `-92.2%` · 体积 `-89.0%`** |
| **0-Token 语义蓝图本地复跑（2 步变量）** | `8–15 s`（多轮 LLM） | **`184–296 ms`（0 LLM Token）** | **去坐标自愈 + 断步外科回退** |
| **原生非抢焦 PiP 透视 Ghost 隐身窗** | 需开浏览器 / 4 FPS | **~12 FPS（0 磁盘 / 防截屏污染）** | **隐身干活随时可视化监工** |

---

## 🧩 8 大内置无限制桌面软件实战适配器（`cua.apps.*`）

| 适配器 | 覆盖软件 / 窗口 | 核心开箱即用能力 |
| :--- | :--- | :--- |
| **`cua.apps.revit`** | Autodesk Revit 2018–2026 | `armSafeAutoDismiss()` 双语弹窗护航、`inspectDialog()`（`2ms`）、`dismissAllWarnings()`、`clickRibbonTab()` |
| **`cua.apps.fileDialog`** | 全软件 `#32770` 打开/保存框 | `selectFile(path)` / `saveAs(path)`：直填完整路径 + 自动确认覆盖 |
| **`cua.apps.cad`** | AutoCAD / 浩辰 / 中望 CAD | COM 零鼠标优先 + 35ms 内存 OCR 兜底：`info()`、`sendCommand()`、`runCommands()`、`openDwg()`、`saveAs()` |
| **`cua.apps.wechat`** | 微信 3.x/4.x & 企业微信 | `searchChat()`、`readMessages()`、`sendText()`、`sendFile()`（**v6.0 无阻塞直发，默认不弹窗拦截**） |
| **`cua.apps.excel`** | Microsoft Excel / WPS 表格 | COM 零鼠标优先 + TSV 剪贴板回退：`gotoCell()`、`writeRange()`、`readRange()`、`exportPdf()`、`saveAs()` |
| **`cua.apps.word`** | Microsoft Word / WPS 文字 | COM 直连读写：`info()`、`readText()`、`appendText()`、`exportPdf()`、`saveAs()` |
| **`cua.apps.explorer`** | Windows 资源管理器 | `navigate(folder)`、`getCurrentPath()`、`newFolder(name)` |
| **`cua.apps.browser`** | Edge / Chrome / Electron / WebView2 | 原生 **`cua.cdp.*` (&lt;5ms DOM 直连)** + `navigate()`、`newTab()`、`ocrPage()`、`saveDialog()` |

---

## ⚡ 30 秒全生态一键安装

### 环境要求
- Windows 10 (1903+) / Windows 11 (x64)（旧系统/RDP/VM 自动无缝降级零落盘内存 `PrintWindow`）
- **Node.js 18+**（推荐 Node 20 / 22 / 24）
- **.NET 9 Desktop Runtime**（或本机任意 .NET 6/8/9/10 SDK 自动编译）

### 一键克隆安装（自动接入 Antigravity / Claude Code / Codex / 全局 `wincua` CLI）
```powershell
git clone https://github.com/qiubite0/win-cua.git
cd win-cua
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

---

## 💻 v6.0 OmniStream 实战代码示例

### 示例 1：零落盘 35ms 内存 OCR + `win.act` Tier-4 + 屏幕画圈教学（`CoachOverlay`）
```js
const win = await cua.findWindow({ process: "revit" });
await cua.setSpeed("fast"); // demo | normal | fast | hyper

// 1. 屏幕语义锁定画圈教小白点击（随窗口移动不飘移、防截屏污染）
await win.coach({
  target: { role: "Button", name: "导出" },
  shape: "circle",
  text: "点这里一键静默导出 DWG",
  color: "#10B981",
  waitForUserClick: true
});

// 2. 零节点画布/微信 4.0/CAD 直接走 35ms 内存 WinRT OCR 精确定位点击
const hit = await win.clickText("确定", { timeoutMs: 3000 });

// 3. 单 RPC 因果闭环 + SoM/网格零落盘内存截图
const shot = await win.screenshot({ annotateMode: "hybrid", ephemeral: true, attach: true });
cua.done();
return { hit, shot };
```

### 示例 2：HyperExecutor 突发连击 + 多窗并行 + 原生 CDP DOM 直连
```js
// 20 次连击驱动内零 IPC 管道实测 <2ms
await cua.burst(winA.hwnd, [
  { op: "click", automationId: "btnApply" },
  { op: "drag", fromX: 120, fromY: 200, toX: 480, toY: 200, durationMs: 60 },
  { op: "zoom", x: 300, y: 300, delta: 240 }
], { speed: "hyper" });

// 后台双窗并行协作（零抢焦点）
await cua.parallel([
  { hwnd: winA.hwnd, ops: [{ op: "click", name: "刷新" }] },
  { hwnd: winB.hwnd, ops: [{ op: "click", name: "导出" }] }
]);

// 0 依赖原生 CDP 毫秒直控 Edge / Chrome / Electron / WebView2 DOM
const pages = await cua.cdp.discover();
const domText = await cua.cdp.eval(pages[0].webSocketDebuggerUrl, "document.title");
cua.done();
return { domText };
```

### 示例 3：全局 `wincua` v6.0 CLI 一行直控
```powershell
wincua doctor                     # 全链路体检（v6.0.0 / .NET 9 / UIA3 / WGC GPU / 零限制状态）
wincua live                       # 启动 Windows 原生 Skydive 语音+视觉流多模态驾驶
wincua speed hyper                # 实时切换 4 档调速 (demo | normal | fast | hyper)
wincua coach 459944 "点击导出"     # 在目标窗口画语义锁定教学圈注
wincua ocr 459944                 # 35ms 零落盘内存 WinRT OCR 识字与词框输出
wincua cdp list                   # 发现本机所有 Edge/Chrome/Electron/WebView2 CDP 调试目标
wincua steer "改为只导出地下室"    # 运行中实时纠偏，不打断当前任务上下文
wincua pip 459944 1               # 呼出原生 WGC 12 FPS 非抢焦悬浮 PiP 小窗（off 关闭）
wincua recipe run export_bom projectName=B12  # 纯本地 0-Token 秒跑语义蓝图
wincua studio                     # 打开 Live Studio 2.0（内置 WebSocket /live 与 SSE 流）
```

### 示例 4：零依赖 Python / TypeScript SDK（v6.0.0）
```python
from wincua import WinCuaClient

client = WinCuaClient(agent_id="bim-v6")
with client.session() as s:
    s.set_speed("hyper")
    ocr = s.ocr(hwnd)
    s.click_text(hwnd, "导出明细表")
    s.coach_annotate(hwnd, text="已完成导出，请核对图纸", shape="spotlight", duration_ms=3000)
    s.burst(hwnd, [{"type": "act", "action": "click", "name": "刷新"}, {"type": "sendKeys", "keys": "Ctrl+S"}], speed="hyper")
```

---

## 📄 License

本项目采用 [MIT License](LICENSE) 开源，欢迎 Star、Issue 与 PR。

<div align="center">

<img src="assets/logo.svg" width="88" height="88" alt="WinCUA Logo" />

# WinCUA v7.0 FlashCore

**实时 Hybrid-RIL Windows 桌面 AI 内核：融合 CMU FlashCUA 六大系统工程范式 + OpenAI Skydive 实时流 + DSH 确定性原语 · 动作输出 Token -88.5% · 字符级流式首动 3ms · 离散多块脏区图集比单 ROI 再省 88.6% · 2D 异步预取 0.005ms 热命中 · 25/25 真机实测全绿**
*<sub>v7.0 FlashCore 新增内核：Hybrid RIL（融合坐标 + SoM `#id` + UIA3 语义 + 35ms 内存 OCR，4–9 tok/步）· Token-by-Token SSE 流式动作执行（Gemini + OpenAI-compatible，边吐字边落盘）· 8-邻域连通域 Multi-Tile Delta Atlas（>45% 自动全图熔断，静态 0B）· 2D 异步流水线热预取槽（`<1ms` 消费）· Ahead-of-Time 后台异步上下文压缩（`0.03ms` 零停顿切换）· Behavior TemporalGuard（时间头 + OS 滞后防抖）· 完整保留 v6.0 OmniStream + v5.0 全部底座（0 npm / 0 NuGet）</sub>*

[![Version](https://img.shields.io/badge/Release-v7.0.0%20FlashCore-10B981?style=flat-square)](https://github.com/qiubite0/win-cua/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?style=flat-square&logo=windows)](https://github.com/qiubite0/win-cua)
[![Runtime](https://img.shields.io/badge/.NET-9.0%20WGC%20%2B%20WinRT%20OCR%20%2B%20UIA3-512BD4?style=flat-square&logo=dotnet)](https://github.com/qiubite0/win-cua)
[![Node](https://img.shields.io/badge/Node.js-18%2B%20Zero%20Deps-339933?style=flat-square&logo=nodedotjs)](https://github.com/qiubite0/win-cua)
[![Agents](https://img.shields.io/badge/Multi--Agent-Antigravity%20%7C%20Claude%20%7C%20Codex%20%7C%20ZeroMod%20%7C%20CLI-0EA5E9?style=flat-square)](https://github.com/qiubite0/win-cua)
[![Tests](https://img.shields.io/badge/Real%20Tests-25%2F25%20PASS-22C55E?style=flat-square)](#-真机实测基准--1717-项不变量全量验收)
[![License](https://img.shields.io/badge/License-MIT-A855F7?style=flat-square)](LICENSE)

[**项目宣传主页**](https://qiubite0.github.io/win-cua/) · [**v7.0 六大实时突破**](#-v70-flashcore-六大实时突破吸收并反超-cmu-flashcua-系统工程范式) · [**四方硬核对比**](#-深度对比wincua-v70-vs-cmu-flashcua--openai-skydive--传统像素-cua) · [**25/25 实机压测**](#-真机实测基准--2525-项不变量全量验收) · [**30 秒安装**](#-30-秒全生态一键安装)

<br />

<img src="assets/summary-v7.0.png" width="100%" alt="WinCUA v7.0 FlashCore 一图流总结大图：六大实时引擎、四方对比与 25/25 实机验收" />

</div>

---

## ⚡ v7.0 FlashCore 六大实时突破（吸收并反超 CMU FlashCUA 系统工程范式）

1. **⚡ Hybrid RIL 紧凑动作语言（`cua_run_ril` / `win.ril` / `wincua ril`）**：将 50–120 tok 的冗长 JSON 压缩为 **4–9 tok**，并在原版像素坐标基础上原生融合 **SoM `#id` + UIA 语义 + 35ms 内存 OCR**（`«a!导出» «c!#14» «o!确定» «t!"hello"» «k!Ctrl+S»`，实测 **21 tok vs 182 tok，节省 88.5%**）。
2. **🌊 字符级流式动作执行（Streaming Actions）**：`live-pilot` 升级为 **Gemini + OpenAI-compatible 双 SSE 流式**（原生兼容本地 vLLM/SGLang/Ollama），指令闭合即落地、`«t!"...` 边生成边落字（实测首字 **TTFA = 3ms vs 全量 228.9ms**，同步升级 `PostMessageW` 彻底修复后台 Unicode/中文输入，且双按 `Esc` 急停 **0 字符漏发**）。
3. **🧩 连通域多块脏区图集（Multi-Tile Delta Atlas）**：8-邻域 32×32 色差聚类（最多 4 簇），彻底解决对角双变化时单包围盒 ROI 退化成 93.6% 全图的问题——实测压回 **10.7% 面积（比单 ROI 再省 88.6%）**，超过 45% 自动熔断回退整图、静态画面 **0 字节**。
4. **🚀 2D 异步流水线预采集（Pipelined Prefetch）**：动作落地瞬间后台由 `WaitForChangeEvent` 唤醒预编码下一帧 Delta Atlas，主循环下轮消费耗时从 **47.19ms 降至 0.005ms**。
5. **🗜️ 后台异步提前上下文压缩（Ahead-of-Time Compaction）**：空闲窗口内异步折叠旧帧为单行语义锚点并保持不可变 System Prefix（提升 Prompt/KV Cache 命中），12 轮高帧率实测省下 **390.6 KB** base64，主线程切换 **`0.03ms`** 零停顿。
6. **⏱️ 超高速时间轴感知与 OS 滞后防抖（TemporalGuard）**：每帧自动附带 `[t+...ms | last=... | uiΔ=... | settling=...]` 时间头与可选 `dedupWindowMs` 防抖，避免高速代理在 OS 动画未完成时重复误点。

---

## 🚀 v6.0 OmniStream 六大破圈引擎（完整保留 & 100% 兼容）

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

## ⚔️ 深度对比：WinCUA v7.0 vs CMU FlashCUA / OpenAI Skydive / 传统像素 CUA

<div align="center">
<img src="assets/comparison-v7.0-16x9.png" width="100%" alt="WinCUA v7.0 FlashCore vs CMU FlashCUA / OpenAI Skydive / 传统 CUA 全景架构对比图" />
</div>

| 核心工程维度 | **WinCUA v7.0 FlashCore** | CMU FlashCUA (2026) | OpenAI Skydive | DSH / 传统像素 CUA |
| :--- | :--- | :--- | :--- | :--- |
| **紧凑动作协议** | **Hybrid RIL (-88.5% tok，像素+SoM+UIA+OCR)** | 纯像素坐标 RIL (<10 tok) | 闭源私有协议 | 冗长 JSON/XML (50–120 tok) |
| **流式动作执行** | **SSE 逐块实时打字 (TTFA 3ms) + PostMessageW** | RIL Streaming Parser (Linux/B300) | 整轮生成后下发 | 同步阻塞批执行 |
| **视觉脏区传输** | **8-邻域 Multi-Tile Atlas (10.7% vs 93.6%) · >45% 熔断 · 静帧 0B** | 帧差分 + H.265 + QUIC | 云端视频流 (2.7h/周限额) | 全屏整图重传 |
| **2D 流水线与压缩** | **后台热预取 0.005ms + AoT 异步压缩 0.03ms** | 2D Pipeline + GPU KV 压缩 | 云端私有调度 (~388ms) | 1D 严格串行 |
| **控件树 / OCR / 网页** | **UIA3 + 34ms 内存 OCR + <5ms CDP + COM** | 纯像素，无 UIA/COM/CDP | 仅 macOS 纯视觉 | 外部 PowerShell OCR ~800ms |
| **OS 滞后与急停** | **TemporalGuard 时间头 + 防抖 + 双按 Esc 0 漏急停** | Behavior Prompting 时间戳 | 暂停时在途动作易漏发 | 无时间感知与急停 |

---

## 📊 真机实测基准 & 25/25 项不变量全量验收

<div align="center">
<img src="assets/benchmark-v7.0.png" width="100%" alt="WinCUA v7.0 FlashCore 真机实测基准与 25/25 自动化验收" />
</div>

> 同口径诚实声明：WinCUA 是本地 OS 执行/感知/桥接内核，不改云端 B300 CUDA Kernel；下表数据全部来自本机 Windows 11 x64 (`dotnet build -c Release` 0 警告 0 错误) 上 `test_v70_flashcore.py` (8/8) + `test_v60_omnistream.py` (10/10) + `test_v50_breakthrough.py` (7/7) + `test_sdk_ts.mjs` 真实自动化测试输出。

| 实测场景（Windows 11 x64 真机） | 对比基线（v6 / 传统） | **WinCUA v7.0 FlashCore 实测** | 核心突破 |
| :--- | ---: | ---: | :--- |
| **Hybrid RIL 4 模态指令输出** | `~182 tok` (JSON 包装) | **`21 tok` (`-88.5%`)** | **像素 + SoM `#id` + UIA + 内存 OCR 合一** |
| **Streaming Actions 流式首字落盘** | `228.94 ms` (等整段生成完) | **`3 ms`（首动快 76×）** | **边吐字边落盘 + `PostMessageW` 全 Unicode** |
| **对角双变化脏区面积（Multi-Tile）** | `93.6%` (单矩形 ROI 退化) | **`10.7%`（再省 88.6%）** | **`12,470 B` vs `22,487 B` 全图 · 静帧 `0 B`** |
| **2D 流水线轮间取帧耗时** | `47.193 ms` (串行冷采集) | **`0.005 ms`（热槽命中）** | **后台预取 `47.01 ms` 掩盖进动作间隙** |
| **AoT 异步提前上下文压缩（12 轮）** | `468.8 KB` 原始 12 帧 | **`78.1 KB`（省 `390.6 KB`）** | **`maxSwap = 0.03 ms` 零停顿切换** |
| **HyperExecutor 20 次真实连击** | `~3,560 ms` (Skydive 178ms/击) | **`2.89 ms`（415k clicks/min）** | **双窗并行 `2 ms` · 内存 OCR `34 ms`** |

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

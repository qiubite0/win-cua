<div align="center">

<img src="assets/logo.svg" width="88" height="88" alt="WinCUA Logo" />

# WinCUA v7.0 FlashCore

**给任意 AI 助手装上 Windows 的「实时眼睛」与「灵巧双手」—— 不管软件有没有开放 API，一句话就能让 AI 看懂画面、点按钮、填表格、跨软件发文件、画圈教新人，后台静默干活还不抢你的鼠标**

*<sub>开源免费 · 零依赖跨机直跑 · 支持 Antigravity / Claude Code / OpenAI Codex / Cursor / 本地开源视觉模型 (Qwen / DeepSeek) / Python & TS SDK / 全局命令行 CLI</sub>*

[![Version](https://img.shields.io/badge/Release-v7.0.0%20FlashCore-10B981?style=flat-square)](https://github.com/qiubite0/win-cua/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?style=flat-square&logo=windows)](https://github.com/qiubite0/win-cua)
[![Runtime](https://img.shields.io/badge/.NET-9.0%20WGC%20%2B%20WinRT%20OCR%20%2B%20UIA3-512BD4?style=flat-square&logo=dotnet)](https://github.com/qiubite0/win-cua)
[![Node](https://img.shields.io/badge/Node.js-18%2B%20Zero%20Deps-339933?style=flat-square&logo=nodedotjs)](https://github.com/qiubite0/win-cua)
[![Agents](https://img.shields.io/badge/Multi--Agent-Antigravity%20%7C%20Claude%20%7C%20Codex%20%7C%20Cursor%20%7C%20CLI-0EA5E9?style=flat-square)](https://github.com/qiubite0/win-cua)
[![Tests](https://img.shields.io/badge/Real%20Tests-25%2F25%20PASS-22C55E?style=flat-square)](#-真机实测基准--2525-项不变量全量验收)
[![License](https://img.shields.io/badge/License-MIT-A855F7?style=flat-square)](LICENSE)

[**✨ 在线展示主页**](https://qiubite0.github.io/win-cua/) · [**💡 一句话看懂**](#-一句话看懂-wincua它是什么能帮我干什么) · [**🌟 六大实用场景**](#-六大高频实用场景从日常办公到专业工程) · [**⚡ v7.0 六大技术突破**](#-v70-flashcore-六大实时突破吸收并反超-cmu-flashcua-系统工程范式) · [**⚔️ 四方硬核对比**](#-深度对比wincua-v70-vs-cmu-flashcua--openai-skydive--传统像素-cua) · [**📊 25/25 实测**](#-真机实测基准--2525-项不变量全量验收) · [**⚡ 30 秒安装**](#-30-秒全生态一键安装)

<br />

<img src="assets/hero-v7.0.png" width="100%" alt="WinCUA v7.0 FlashCore 全景简介：给任意 AI 助手装上 Windows 的实时眼睛与灵巧双手" />

</div>

---

## 💡 一句话看懂 WinCUA：它是什么？能帮我干什么？

大多数桌面软件（微信、财务/ERP、老旧客户端、专业设计工具等）**没有开放 API**，平时大模型只能“动嘴给建议”，没法直接帮你点电脑干活；而传统的“整屏截图 + 猜坐标点击”方案又慢、又容易点歪、疯狂烧 Token，还会霸占你的鼠标。

**WinCUA** 是专为 Windows 打造的 **轻量级 AI 桌面执行引擎**（开源免费、零第三方依赖、普通电脑直跑）。装上之后，你正在用的 **Antigravity、Claude Code、Codex、Cursor 或本地开源模型** 就立刻拥有了操控整台 Windows 电脑的能力：

- **🖱️ 后台静默干活，不抢你的鼠标**：支持后台多窗口并行与隐身操控，AI 在后台填 Excel、导出 PDF、发消息，你主屏照常看网页或开会，还能在右上角开一个迷你悬浮小窗随时监工；
- **🎯 看得懂软件界面，不靠瞎猜像素**：原生融合 Windows 控件树（UIA3）、34ms 零落盘内存识字（OCR）、网页直连（CDP）与 Office 原生接口（COM），哪怕软件完全没有控件树也能稳稳点准；
- **⚡ 极速省流，越用越省钱**：吸收 CMU FlashCUA 六大系统范式——指令长度压缩 **88.5%**、画面不动 **0 字节**不传图、动了只传局部变化块、写长文边生成边实时敲入；每天重复的流程录一次后第 2 次起 **0 Token 本地秒跑**；
- **🛡️ 人类随时接管，绝对安全可控**：运行中随时发一句话中途改口，物理键盘 **双按 `Esc`** 毫秒级原子急停（0 字符/0 动作漏发），密码框自动底层脱敏永不外泄。

---

## 🌟 六大高频实用场景（从日常办公到专业工程）

<div align="center">
<img src="assets/scenarios-v7.0.png" width="100%" alt="WinCUA v7.0 六大高频实用场景：日常办公、跨软件搬运、网页直控、屏幕画圈教学、专业工程与 0 费用复跑" />
</div>

| 场景类别 | 你只需要对 AI 说一句话（示例） | WinCUA 在底层为你做什么 |
| :--- | :--- | :--- |
| **📑 日常办公提效** | “把桌面这 5 份 Excel 汇总进月报模板并导出 PDF” | 原生 COM 接口直读写表格，不抢焦点、不占鼠标，几秒搞定 |
| **💬 跨软件消息搬运** | “查完网页数据整理成摘要，用微信发给项目群并附带附件” | 网页直读 + 微信 4.0 34ms 内存识字定位 + 3ms 首字流式输入 |
| **🌐 网页与客户端直控** | “登录后台系统批量导出本月发票” | 内置 0 依赖 CDP 协议 `<5ms` 直控 Edge/Chrome/飞书/VS Code DOM |
| **🎯 屏幕画圈带新人** | “一步步教我怎么在这个软件里导出图纸” | 在任意软件上画抗锯齿圆圈/箭头/气泡，随窗移动不飘移，点完自动推进 |
| **🏗️ 专业工程与设计** | “打开 Revit/CAD 批量导出图纸，遇到警告弹窗自动处理” | 连续拖拽缩放 + 双语弹窗自动消警 + 文件落地毫秒监听唤醒 |
| **🔄 日常重复 0 费用秒跑** | “把每天晨会前的这套导出上传流程存成蓝图” | 一次录制自动去坐标化，第 2 次起纯本地 ~0.2s 执行，**0 大模型费用** |

---

## 🧠 3 步看懂它怎么工作（零门槛原理解读）

1. **只看“变化的部分”**：画面静止时完全休眠（0% CPU / 0 流量）；界面变化时只截取发生变化的局部小图块拼成紧凑图集（Multi-Tile Delta Atlas），比传统全屏截图狂省 **80%–92%** 视觉开销；
2. **用极简指令“边想边干”**：抛弃冗长的 JSON 包装，AI 输出类似 `«a!导出» «t!"月报"» «k!Ctrl+S»` 的极短指令（4–9 Token/步），流式一边吐字一边实时敲进目标窗口；
3. **动作落地自动预热下一帧**：上一个动作刚执行完，驱动立刻在后台把下一帧变化提前准备好，并附带时间状态头防止点太快把系统动画点重，随时双按 `Esc` 零延迟叫停。

<div align="center">
<img src="assets/summary-v7.0.png" width="100%" alt="WinCUA v7.0 FlashCore 技术一图流总结大图：六大实时引擎、四方对比与 25/25 实机验收" />
</div>

---

## ⚡ v7.0 FlashCore 六大实时突破（吸收并反超 CMU FlashCUA 系统工程范式）

1. **⚡ Hybrid RIL 紧凑动作语言（`cua_run_ril` / `win.ril` / `wincua ril`）**：将 50–120 tok 的冗长 JSON 压缩为 **4–9 tok**，并在原版像素坐标基础上原生融合 **SoM `#id` + UIA 语义 + 34ms 内存 OCR**（`«a!导出» «c!#14» «o!确定» «t!"hello"» «k!Ctrl+S»`，实测 **21 tok vs 182 tok，节省 88.5%**）。
2. **🌊 字符级流式动作执行（Streaming Actions）**：`live-pilot` 升级为 **Gemini + OpenAI-compatible 双 SSE 流式**（原生兼容本地 vLLM/SGLang/Ollama），指令闭合即落地、`«t!"...` 边生成边落字（实测首字 **TTFA = 3ms vs 全量 228.94ms**，同步升级 `PostMessageW + EM_SETSEL` 彻底修复后台 Unicode/中文输入与光标保序，且双按 `Esc` 急停 **0 字符漏发**）。
3. **🧩 连通域多块脏区图集（Multi-Tile Delta Atlas）**：8-邻域 32×32 色差聚类（最多 4 簇），彻底解决对角双变化时单包围盒 ROI 退化成 93.6% 全图的问题——实测压回 **10.7% 面积（比单 ROI 再省 88.6%）**，超过 45% 自动熔断回退整图、静态画面 **0 字节**。
4. **🚀 2D 异步流水线预采集（Pipelined Prefetch）**：动作落地瞬间后台由 `WaitForChangeEvent` 唤醒预编码下一帧 Delta Atlas，主循环下轮消费耗时从 **47.193ms 降至 0.005ms**。
5. **🗜️ 后台异步提前上下文压缩（Ahead-of-Time Compaction）**：空闲窗口内异步折叠旧帧为单行语义锚点并保持不可变 System Prefix（提升 Prompt/KV Cache 命中），12 轮高帧率实测省下 **390.6 KB** base64，主线程切换 **`0.03ms`** 零停顿。
6. **⏱️ 超高速时间轴感知与 OS 滞后防抖（TemporalGuard）**：每帧自动附带 `[t+...ms | last=... | uiΔ=... | settling=...]` 时间头与可选 `dedupWindowMs` 防抖，避免高速代理在 OS 动画未完成时重复误点。

---

## 🚀 完整继承 v6.0 + v5.0 工业级底座（100% 向后兼容）

- **📡 Always-Warm 实时视觉流 + 16kHz 麦克风 VAD**：WGC/RAM 热环缓冲（热帧 5.7–7.6ms，静态 0% CPU），内置 WebSocket `/live`、SSE `/stream/events` 与纯 `winmm.dll` 语音监听。
- **🔎 零落盘内存 WinRT OCR（34ms）+ `act` Tier-4 兜底**：进程内直接读取内存 BGRA 帧，0 磁盘文件、0 PowerShell 启动，专治微信 4.0 Qt、AutoCAD、广联达等无控件树界面。
- **⚡ HyperExecutor 突发连击 + 4 档调速 + 多窗并行**：`demo / normal / fast / hyper` 四档调速，20 次真实按钮连击 **2.89ms**，双窗并行操作仅 **2ms** 不抢前台焦点。
- **🎯 UIA 语义锁定屏幕圈注教学（`CoachOverlay`）**：30Hz 锁定真实控件随窗移动不飘移，`WDA_EXCLUDEFROMCAPTURE` 绝不污染截图，支持等待用户点击推进下一步。
- **🖱️ 完整连续物理手势 + 0 依赖原生 CDP + Shadow UI 图 + 0-Token 语义蓝图 + 12FPS 原生 PiP**。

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

> **同口径诚实声明**：WinCUA 是本地 OS 执行/感知/桥接内核，不改云端 B300 CUDA Kernel（调用云端模型时远端 TTFT 仍为外部物理下限）；下表数据全部来自本机 Windows 11 x64 (`dotnet build -c Release` 0 警告 0 错误) 上 `test_v70_flashcore.py` (8/8) + `test_v60_omnistream.py` (10/10) + `test_v50_breakthrough.py` (7/7) + `test_sdk_ts.mjs` 真实自动化测试输出。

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
| **`cua.apps.excel`** | Microsoft Excel / WPS 表格 | COM 零鼠标优先 + TSV 剪贴板回退：`gotoCell()`、`writeRange()`、`readRange()`、`exportPdf()`、`saveAs()` |
| **`cua.apps.word`** | Microsoft Word / WPS 文字 | COM 直连读写：`info()`、`readText()`、`appendText()`、`exportPdf()`、`saveAs()` |
| **`cua.apps.wechat`** | 微信 3.x/4.x & 企业微信 | `searchChat()`、`readMessages()`、`sendText()`、`sendFile()`（无阻塞直发 + 34ms 内存 OCR） |
| **`cua.apps.browser`** | Edge / Chrome / Electron / WebView2 | 原生 **`cua.cdp.*` (&lt;5ms DOM 直连)** + `navigate()`、`newTab()`、`ocrPage()`、`saveDialog()` |
| **`cua.apps.explorer`** | Windows 资源管理器 | `navigate(folder)`、`getCurrentPath()`、`newFolder(name)` |
| **`cua.apps.fileDialog`** | 全软件 `#32770` 打开/保存框 | `selectFile(path)` / `saveAs(path)`：直填完整路径 + 自动确认覆盖 |
| **`cua.apps.revit`** | Autodesk Revit 2018–2026 | `armSafeAutoDismiss()` 双语弹窗护航、`inspectDialog()`（`2ms`）、`dismissAllWarnings()`、`clickRibbonTab()` |
| **`cua.apps.cad`** | AutoCAD / 浩辰 / 中望 CAD | COM 零鼠标优先 + 34ms 内存 OCR 兜底：`info()`、`sendCommand()`、`runCommands()`、`openDwg()`、`saveAs()` |

---

## ⚡ 30 秒全生态一键安装

### 环境要求
- Windows 10 (1903+) / Windows 11 (x64)（无独显、旧系统、RDP/VM 均可直跑，自动无缝降级零落盘内存 `PrintWindow`）
- **Node.js 18+**（推荐 Node 20 / 22 / 24）
- **.NET 9 Desktop Runtime**（或本机任意 .NET 6/8/9/10 SDK 自动编译）

### 一键克隆安装（自动接入 Antigravity / Claude Code / Codex / `.agents` / Cursor 模板 / 全局 `wincua` CLI）
```powershell
git clone https://github.com/qiubite0/win-cua.git
cd win-cua
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

---

## 💻 v7.0 FlashCore 实战代码示例

### 示例 1：Hybrid RIL 极简操控 + Multi-Tile Delta Atlas + SSE 流式驾驶
```js
const win = await cua.findWindow({ process: "excel" });

// 1. 一行 4 模态 Hybrid RIL（比传统 JSON 省 88.5% Token，自动后台预取下一帧）
const res = await win.ril('«a!导出» «c!#14» «t+!#5,"Q4_Report.pdf"» «o!确定» «k!Enter»', {
  speed: "fast",
  dedupWindowMs: 180
});

// 2. 离散多区域脏块图集（对角变化 10.7% vs 单 ROI 93.6%，>45% 自动全图熔断）
const delta = await win.deltaTiles({ mode: "atlas", attach: true });
const temporal = await win.temporalState();

// 3. 对接 Gemini 或本地 vLLM/Qwen4 的 SSE 流式实时驾驶
const pilot = await cua.live.run("把本月报表导出为 PDF 并保存到桌面", {
  hwnd: win.hwnd,
  provider: "openai", // 或 "gemini"
  baseUrl: "http://127.0.0.1:8000/v1",
  format: "ril",
  deltaMode: "atlas",
  streaming: true
});
cua.done();
return { res, delta, temporal, pilot };
```

### 示例 2：34ms 零落盘内存 OCR + 屏幕语义锁定画圈教学（`CoachOverlay`）
```js
const win = await cua.findWindow({ process: "revit" });
await cua.setSpeed("fast"); // demo | normal | fast | hyper

// 屏幕语义锁定画圈教小白点击（30Hz 跟随窗口移动不飘移、防截屏污染）
await win.coach({
  target: { role: "Button", name: "导出" },
  shape: "circle",
  text: "点这里一键静默导出图纸",
  color: "#10B981",
  waitForUserClick: true
});

// 零节点黑盒（微信 4.0 Qt / AutoCAD / 广联达）直接 34ms 内存 WinRT OCR 精确定位点击
const hit = await win.clickText("确定", { timeoutMs: 3000 });
cua.done();
return { hit };
```

### 示例 3：全局 `wincua` v7.0 FlashCore CLI 一行直控
```powershell
wincua doctor                               # 全链路体检（v7.0.0 / .NET 9 / UIA3 / WGC GPU / FlashCore）
wincua ril 459944 '«a!导出» «k!Ctrl+S»'     # 极简 Hybrid RIL 直控（4-9 tok/步）
wincua delta 459944 atlas                   # Multi-Tile Delta Atlas 多块脏区采集
wincua temporal 459944                      # 查看 OS 滞后时间头 [t+ms | uiΔ | settling]
wincua live "整理报表" --provider openai --format ril --delta atlas  # SSE 流式实时驾驶
wincua ocr 459944                           # 34ms 零落盘内存 WinRT OCR 识字与词框输出
wincua coach 459944 "点击这里导出"           # 在目标窗口画语义锁定教学圈注
wincua pip 459944 1                         # 呼出原生 WGC 12 FPS 非抢焦悬浮 PiP 小窗（off 关闭）
wincua studio                               # 打开 Live Studio 3.0 控制台
```

### 示例 4：零依赖 Python / TypeScript SDK（v7.0.0）
```python
from wincua import WinCuaClient

client = WinCuaClient(agent_id="my-app-v7")
with client.session() as s:
    s.set_speed("hyper")
    s.ril_exec(hwnd, '«a!导出» «t+!#5,"report.pdf"» «k!Enter»', dedup_window_ms=180)
    delta = s.tile_delta(hwnd, mode="atlas")
    pipe = s.pipeline_next_frame(hwnd, delta_mode="atlas")
    temp = s.temporal_state(hwnd)
```

---

## ❓ 常见问题 FAQ

- **Q1：普通笔记本没有高端独立显卡能用吗？**  
  完全可以。WinCUA 仅依赖 Windows 系统自带的硬件捕获与 OCR 能力（旧系统/无独显/RDP/虚拟机自动无缝降级零落盘内存 `PrintWindow`），无需本地部署 B300/H200，可自由对接云端 Gemini/Claude/OpenAI 或本机轻量模型。
- **Q2：AI 操作软件时会不会抢占我的鼠标键盘？**  
  常规 UIA、COM、CDP 和多窗并行操作均在后台静默完成，不抢夺你的前台焦点和物理鼠标；还支持 Ghost 隐身窗 + 右上角 12 FPS 悬浮迷你监看窗，让你边办公边看 AI 干活。
- **Q3：万一 AI 点错了或者我想中途改需求怎么办？**  
  任何时候物理键盘 **双按 `Esc`（<800ms）** 立即原子级终止当前所有动作与流式输入（实测 0 漏发），同时自动还原隐身窗；也可以用 `wincua steer "改为只导出第 1 页"` 运行中实时改口。
- **Q4：这个项目收费吗？会有隐私风险吗？**  
  完全开源免费（MIT License），0 npm / 0 NuGet 依赖。截图支持 `ephemeral: true` 纯内存阅后即焚不落盘，密码输入框底层自动脱敏为 `[secure]` 永不发送给大模型。

---

## 📄 License

本项目采用 [MIT License](LICENSE) 开源，欢迎 Star、Issue 与 PR。

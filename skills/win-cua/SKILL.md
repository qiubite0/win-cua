---
name: win-cua
description: WinCUA v7.0 FlashCore Real-Time Hybrid-RIL Windows Desktop Kernel — Hybrid RIL (4-9 tok/action fusing pixels, SoM #id, UIA3 semantics & 34ms RAM OCR, -88.5% tokens), Token-by-Token SSE Streaming Actions (3ms TTFA, Gemini + OpenAI-compatible), 8-Connected Multi-Tile Delta Atlas (10.7% vs 93.6% single-ROI, >45% auto-full, 0B static), 2D Pipelined Speculative Prefetch (0.005ms hot consume), AoT Context Compaction (0.03ms zero-stall swap), TemporalGuard OS-lag dedup, plus full v6.0 OmniStream (Always-Warm StreamEngine, Audio VAD, CDP DOM Bridge, HyperExecutor Burst/Parallel, CoachOverlay, Double-Esc Atomic Abort, Shadow UI Graph, RouteOracle, 0-Token Recipes, PiP, Ghost Mode, COM & Unrestricted 8 App Adapters — 0 npm/NuGet deps).
---

# WinCUA v7.0 FlashCore — 实时 Hybrid-RIL Windows 桌面内核

## 核心铁律（v7.0 FlashCore 实时加速 + 零人工限制直通）
1. **Hybrid RIL 紧凑动作语言 (`cua_run_ril` / `win.ril` / `wincua ril`)**：
   - 简单连续操控首选 `cua_run_ril` 或 `win.ril('«a!导出» «c!#14» «t+!#5,"hello"» «o!确定» «k!Ctrl+S»')`（4–9 tok/步，比 JSON 节省 **88.5%** 输出 Token，同时融合像素坐标、SoM 标号 `#id`、UIA 语义与 34ms 内存 OCR，ASCII `<<...>>` 同等兼容）；
   - SoM `#id` 已绑定 `ObservationId + TargetHandle + NativeHwnd + AutomationId` 稳定重映射，跨树重建零漂移。
2. **字符级流式动作执行 (`cua.rilStream` / `cua.live.run`)**：
   - `cua.live.run(goal, { hwnd, provider: "gemini"|"openai", format: "ril", deltaMode: "atlas", streaming: true })` 基于双 SSE 流边吐字边下发驱动实时敲字（首动 TTFA **3 ms**），原生兼容 Gemini 与本地 vLLM/SGLang（Qwen/DeepSeek），且驱动已升级 `PostMessageW + EM_SETSEL` 彻底根治后台中文乱码与光标倒插。
3. **8-邻域多块脏区图集 (`win.deltaTiles` / `cua.tileDelta`) + 2D 流水线热预取 (`win.pipelineNextFrame`)**：
   - 离散多区域画面变化走 `win.deltaTiles({ mode: "atlas", attach: true })`（最多 4 簇合成单图带坐标条，对角变化 10.7% vs 单 ROI 93.6%，`>45%` 自动熔断回退整图，静态 `0 B`）；
   - RIL / Burst 落地后自动触发后台预取，`pipeline_next_frame` `<1ms`（实测 `0.005 ms`）热槽秒取下一帧。
4. **提前上下文压缩 (AoT Compaction) + 超高速时间轴防抖 (`win.temporalState`)**：
   - `live-pilot` 空闲窗口异步折叠旧帧并保持固定 System Prefix（`maxSwap = 0.03 ms`）；
   - 每帧附带 `[t+...ms | last=... | uiΔ=... | settling=...]` 时间头，开启 `dedupWindowMs` 防止高速代理在 OS 动画未完成时重复误点。
5. **完整保留 v6.0 + v5.0 工业底座**：
   - `win.ocr` / `win.clickText`（34ms 零落盘内存 WinRT OCR）、`cua.burst(..., { speed: "hyper" })`（20 击 2.89ms）、`cua.parallel`（双窗并发 2ms）、`cua.cdp.*`（`<5ms` Edge/Chrome/Electron/WebView2 DOM）、`win.coach`（30Hz UIA 语义锁定画圈教学）、`cua.stream` + `cua.audio`、`cua.os` 文件/剪贴板反应堆、`cua.recipe` 0-Token 复跑、`cua.pip` 12FPS 隐身监看、`cua.steer` 中途改口与物理双按 `Esc` 原子急停（流式 0 字符漏发）。

---
name: win-cua
description: WinCUA v6.0 OmniStream Unrestricted OS-Native Real-Time Windows Desktop Kernel — Always-Warm <1ms StreamEngine + WebSocket/SSE Delta Stream, Native 16kHz PCM Audio VAD + Gemini Live Pilot, Zero-Disk RAM WinRT OCR (~35ms) + clickText + act Tier-4 grounding, Continuous Gestures (drag/dragPath/hover/holdKey/zoom), Zero-Dep CDP Browser/WebView2 DOM Bridge, HyperExecutor >1000 clicks/min Burst + Multi-Window Parallel, UIA-Locked CoachOverlay, Double-Esc Atomic Abort + SteerMailbox, Shadow UI Graph, RouteOracle, 0-Token Recipes, 12FPS PiP, Ghost Mode, COM & Unrestricted 8 App Adapters (0 npm/NuGet deps).
---

# WinCUA v6.0 OmniStream — 零限制实时全感官 Windows 桌面内核

## 核心铁律（零人工限制 · 默认极速直通）
1. **实时变化流 + 音视频全双工领航 (`cua.stream` / `cua.audio` / `cua.live`)**：
   - `cua.stream.start(hwnd, { fps: 15 })` 开启 WGC/RAM 零拷贝热环缓冲（`<1ms` 读热帧、5s 空闲自动休眠 0% CPU），Daemon HTTP 提供 `/stream/events`（SSE 变化帧）、`/stream/latest.jpg` 与全双工 WebSocket `/live`；
   - `cua.audio.start()` 启动原生 `winmm.dll` 16kHz PCM + RMS VAD 麦克风流；`cua.live.run(goal, { hwnd, voice })` / `wincua live "<目标>"` 开箱即用实现 Windows 原生 Skydive 音视频+语义实时领航，静态画面 0 帧不烧额度。
2. **驱动内置零落盘 WinRT 内存 OCR (`win.ocr` / `win.clickText` / `win.waitText`) + `act` Tier-4 兜底**：
   - 彻底告别外部 PowerShell 读盘 OCR：直接吃内存 BGRA 帧 **~32–45ms** 识别中英文与精确词框；
   - `win.act({ op: "click", name: "..." })` 在零 UIA 节点软件（微信 4.0 Qt、AutoCAD、广联达、Canvas、RDP）上自动降级走 Tier-4 内存 OCR 文字定位。
3. **HyperExecutor 零 Sleep 突发管道 + 4 档独立调速 + 多窗并行**：
   - `cua.setSpeed("demo" | "normal" | "fast" | "hyper")` 独立调节光标速度与事件驱动早返；
   - `cua.burst(actions, { hwnd, speed: "hyper" })` 驱动内零 IPC 往返连发（实测 20 次真实按钮点击 **0.68ms**）；
   - `cua.parallel([{ hwnd: h1, actions: [...] }, { hwnd: h2, actions: [...] }])` 多窗并发后台操控（零鼠标抢占）。
4. **完整物理连续手势 + 浏览器/Electron/WebView2 零截屏 CDP 直连**：
   - 补齐 `win.hover`、`win.drag`、`win.dragPath`、`win.mouseDown/Up`、`cua.keyDown/Up`、`cua.holdKey`、`win.zoom`；
   - `cua.cdp.discover()` / `cua.cdp.launch()` / `cua.cdp.attach()` 零 npm 依赖原生 WebSocket `<5ms` 直接操控 Chrome/Edge/Electron/WebView2 DOM。
5. **UIA 语义锁定可交互屏幕教学层 (`win.coach` / `cua.coach`) + SoM/网格视觉标注**：
   - `win.coach([{ role, name, shape: "circle"|"box"|"arrow"|"spotlight", label, stepBadge, accentColor, bgColor, textColor }])` 穿透绘制、防截屏污染（`WDA_EXCLUDEFROMCAPTURE`）、30Hz 跟随窗口移动不飘移，配合 `win.coachWaitClick` 实现交互式分步教学；
   - `win.screenshot({ annotateMode: "som"|"grid"|"hybrid", roiDiff: true, ephemeral: true })` 支持 UIA+OCR 融合标号、脏区裁剪与零落盘内存直出。
6. **双按 `Esc`（<800ms）原子零漏发急停 + 实时纠偏 `cua.steer` + OS 文件/剪贴板事件反应堆 `cua.os`**：
   - 默认全放开无人工限制（`DangerGuard=false`、`Focus/Keyboard/Pointer` 全通、微信直发零确认）；
   - 任务中随时 `cua.steer.push("redirect"|"pause"|"resume"|"skip"|"speed"|"abort", ...)` 实时改口，或双按 `Esc` 原子中止（0 在途动作漏发）；
   - `cua.os.watchFile` / `waitFile` / `watchClipboard` 在文件落地或剪贴板变化瞬间毫秒级唤醒。

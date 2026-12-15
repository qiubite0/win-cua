# WinCUA v6.0 OmniStream 零限制全实时操作系统桌面内核路由规则

当需要读取、启动、教学引导或自动化操控本机 Windows 桌面软件窗口时：
1. **优先使用 `win-cua` v6.0 MCP 工具**（`cua_run_code` / `cua_status`）：默认零人工限制直通（`DangerGuard=false`、`Focus/Keyboard/Pointer` 全放开、微信直发无需 `confirm`、超时上限 600s），全局摸底 `cua.desktopDigest()`，单窗观测 `win.state({ diffOnly: true })`（Shadow `<1ms` 热命中）。
2. **极速执行与多通道路由**：
   - 浏览器 / Electron / WebView2 优先 `cua.cdp.*`（`<5ms` 原生 DOM 直连）；
   - 常规软件首选 `win.act(...)`（3 级回绑 + 3 通道因果自愈 + 零节点软件自动 Tier-4 内存 OCR ~35ms 兜底）；
   - 连续高速批操作用 `cua.burst(..., { speed: "hyper" })`（驱动内零 IPC 突发）与 `cua.parallel([...])`（多窗并发零抢焦）；
   - 连续物理手势用 `win.hover` / `win.drag` / `win.dragPath` / `cua.holdKey` / `win.zoom`；独立调速 `cua.setSpeed("demo"|"normal"|"fast"|"hyper")`。
3. **实时音视频流、屏幕教学与 OS 事件反应堆**：
   - 持续观测用 `cua.stream`（`<1ms` 热帧 + SSE/WS 变化帧）与 `cua.audio`（16kHz PCM VAD）或 `cua.live.run(goal)`；
   - 屏幕圈注教学用 `win.coach(...)`（UIA/OCR 语义锁定不飘移 + `WDA_EXCLUDEFROMCAPTURE`）与 `win.coachWaitClick`；
   - 视觉核验用 `win.screenshot({ roiDiff: true, annotateMode: "hybrid", ephemeral: true })`；等待文件导出/剪贴板变化用 `cua.os.waitFile` / `watchClipboard`；
   - 后台无打扰用 `win.enterGhostMode()` + `cua.pip.show(hwnd)`；固定流程用 `cua.recipe` 0-Token 毫秒级复跑。
4. **中途实时纠偏与原子急停**：
   - 运行中随时 `cua.steer.push(...)` 改口/调速/暂停；用户双按 `Esc`（<800ms）或点 HUD **「⏹ 终止」** 触发原子硬急停（0 在途漏发）并自动还原隐身窗、PiP 与教学层；收工调 `cua.done()` 或 `final: true`。

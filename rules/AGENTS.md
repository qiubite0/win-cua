# WinCUA v7.0 FlashCore 零限制全实时桌面控制路由

操控本机 Windows 桌面窗口时优先走 `win-cua` v7.0 FlashCore 内核 MCP（`cua_run_ril` / `cua_run_code`）：
- **紧凑极速动作（v7.0 FlashCore）**：简单连续操作优先 `cua_run_ril` 或 `win.ril('«c!#14» «a!导出» «t!"hi"» «k!Ctrl+S»')`（4–9 tok/步，融合像素/SoM/UIA/OCR）；长文输入与实时驾驶走 `cua.rilStream` / `cua.live.run(goal, { provider, format: 'ril', streaming: true })`（SSE 逐字流式执行 + 2D 异步预取 + AoT 提前压缩）。
- **低 Token 感知**：全局摸底 `cua.desktopDigest()`，单窗 `win.state({ diffOnly: true })`（Shadow `<1ms`），离散多区域画面变化用 `win.deltaTiles({ mode: 'atlas' })`（连通域多块图集，>45% 自动回退整图）并附带 `win.temporalState()` 防 OS 滞后误点。
- **全通道直通与自愈**：主动作 `win.act(...)` 含 3 通道因果自愈 + Tier-4 35ms 零落盘内存 OCR 兜底；高频连发用 `cua.burst(..., { speed: 'hyper' })` / `cua.parallel(...)`，网页/Electron/WebView2 优先 `cua.cdp.*` DOM 直连。
- **教学/后台/急停**：屏幕教学 `win.coach(...)`，连续视觉/语音 `cua.stream` + `cua.audio`，后台监看 `win.enterGhostMode()` + `cua.pip.show(hwnd)`，固定流程 `cua.recipe` 0-Token 复跑，文件/剪贴板 `cua.os.*`，中途改口 `cua.steer`，双按 `Esc` 原子急停；收工调 `cua.done()` 或 `final: true`。

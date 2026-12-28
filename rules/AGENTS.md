# WinCUA v8.0 HyperMind 双脑自进化实时桌面控制路由

操控本机 Windows 桌面窗口时优先走 `win-cua` v8.0 HyperMind 内核 MCP（`cua_run_ril` / `cua_run_code`）：
- **紧凑极速与无损精看**：简单连续操作优先 `cua_run_ril` 或 `win.ril('«c!#14» «a!导出» «t!"hi"» «k!Ctrl+S»')`（4–9 tok/步）；高分屏小图标/密字用 `win.zoomInspect(x1,y1,x2,y2)` 或 `«z!x1,y1,x2,y2»` 无损高清放大；长任务实时驾驶走 `cua.live.run(goal, { dualBrain: true, format: 'ril', streaming: true })`（快慢双脑 + 冷库 `«recall!step»` + `<1ms` 提示词注入边界盾）。
- **自进化接口与死循环护航**：重复软件能力用 `cua.interfaces.learn/invoke` 按进程沉淀复用；`win.loopStatus()` 自动捕捉无效重复死循环；纯图形图标可配 `cua.grounder.configure(...)` 开启 Tier-5 本地视觉 Grounder（`«g!描述»`）。
- **低 Token 感知与全通道直通**：`cua.desktopDigest()`、`win.state({ diffOnly: true })`、`win.deltaTiles({ mode: 'atlas' })`、`win.temporalState()`；主动作 `win.act(...)` 含 3 通道自愈 + 34ms 内存 OCR + Tier-5 Grounder；网页/WebView2 优先 `cua.cdp.*`；高频批操 `cua.burst(..., { speed: 'hyper' })` / `cua.parallel(...)`。
- **教学/后台/急停**：屏幕教学 `win.coach(...)`，隐身监看 `win.enterGhostMode()` + `cua.pip.show(hwnd)`，0-Token 蓝图 `cua.recipe`，文件/剪贴板 `cua.os.*`，中途改口 `cua.steer`，双按 `Esc` 原子急停；收工调 `cua.done()` 或 `final: true`。

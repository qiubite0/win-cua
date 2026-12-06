# WinCUA v4.0 OS-Native 自主桌面内核路由规则

当需要读取、启动或自动化操控本机 Windows 桌面软件窗口时：
1. **优先使用 `win-cua` v4.0 MCP 工具**（`cua_run_code` / `cua_status` / `cua_authorize`），全局摸底先用 `cua.desktopDigest()`（`<200 Tokens`），单窗观测用 `win.state({ diffOnly: true })`。
2. **弹窗自治、安全熔断与事件反应堆**：
   - Revit/安装器/Office/浏览器长任务前调用 `cua.autopilot.armPreset("revitSafe" | "installerNext" | "officeSafe" | "browserNoise")`，0 LLM 往返 `<5ms` 静默消解并留存 `history()`；
   - 手动读写弹窗优先 `win.inspectDialog()`（Win32 `<2ms`）与 `win.clickDialogButton(regex)`（非阻塞 `WM_COMMAND`）；
   - 控件级 `DangerGuard` 默认拦截永久删除/转账/支付/格式化/关机等高危按钮（必须经用户确认后显式传 `{ force: true }`）。
3. **GPU 零遮挡抓帧与隐形平行工位**：
   - `win.screenshot({ format: "jpeg" })` / `win.waitVisualStable()` / `win.waitVisualChange()` / `win.findImage()` 默认走原生 WGC + D3D11 零遮挡、零落盘内存管线；
   - 单屏无打扰可用 `win.enterGhostMode()` / `win.exitGhostMode()`，双屏用 `win.moveToMonitor(1)`；终端可用 `wincua studio` 透视实时 GPU 流、`wincua pick` 拾取元素。
4. **自愈执行与四级优先级**：
   - L0 COM 直连 (`cua.com.*`) → L1 8 大适配器 (`cua.apps.*`，微信发消息/文件强制 `confirm: true`) → L2 原生 UIA 3.0 + Chromium 无障碍自动唤醒 + `win.smartClick/smartFill` 自愈 → L3 WGC GPU 视觉与 2x OCR；固定重复流程用 `cua.macro` 固化 0-Token 复跑。
5. **终极模式与收工**：执行期间用户鼠标不打断 CUA，仅点击灵动岛红色 **「⏹ 终止」** 或 `Ctrl+Alt+Pause` 才中止并自动还原所有隐身窗；结束调 `cua.done()`（或 `final: true`）。

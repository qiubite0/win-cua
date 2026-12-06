---
name: win-cua
description: WinCUA v4.0 OS-Native Autonomous Desktop Kernel — WGC + D3D11 60-120 FPS zero-occlusion GPU capture & zero-disk visual diff, zero-VM single-screen Ghost Mode, kernel SetWinEventHook popup push (<1ms) + zero-LLM DialogAutoPilot (revitSafe/installerNext/officeSafe/browserNoise), control-level DangerGuard, native COM UIA 3.0 + Chromium/Electron accessibility wake, four-mode self-healing smartClick, desktop event triggers (window/clipboard/visual), 0-Token macros, desktopDigest(), and built-in Live Studio (`cua_run_code`).
---

# WinCUA v4.0 — OS-Native 自主桌面内核

## 核心铁律
1. **GPU 零遮挡抓帧与零落盘视觉**：`win.screenshot({ format: "jpeg" })`、`win.waitVisualStable()`、`win.waitVisualChange()`、`win.findImage()` 默认走原生 WGC + D3D11 GPU 单窗合成直采（后台被遮挡/隐身照样 60 FPS 无损捕获、0 磁盘落盘）；整屏直采走 `cua.captureMonitor(idx)`。
2. **单屏零 VM 隐形工位 (`Ghost Mode`)**：无副屏时可用 `win.enterGhostMode()` 让目标窗完全隐形且鼠标穿透，WGC GPU 与 UIA3/Win32 照常操作，完成后 `win.exitGhostMode()`（退出或急停自动还原）。
3. **内核事件推送 + 弹窗自动驾驶 + 高危熔断**：
   - 长任务前一键布防 `cua.autopilot.armPreset("revitSafe" | "installerNext" | "officeSafe" | "browserNoise")` 或自定义规则，0 LLM 往返 `<5ms` 消弹窗并写审计日志；
   - 默认启用控件级 `DangerGuard`，自动熔断永久删除/格式化/支付/转账/关机等高危按钮（需显式 `{ force: true }`）。
4. **自愈执行 + Electron 唤醒 + 0-Token 宏**：
   - 不确定控件类型或自绘界面时优先 `win.smartClick(intent)` / `win.smartFill(intent, val)`（自动 UIA3 → Chromium `WM_GETOBJECT` 唤醒 → 2x OCR → GPU 差分后置校验升级）；
   - 全局摸底优先 `cua.desktopDigest()`（`<200 Tokens`），单窗观测优先 `win.state({ diffOnly: true })`；
   - 重复流程用 `cua.macro.save/run` 固化成 0-Token 确定性宏；桌面级实时监听用 `cua.triggers.add(...)`；终端可视化控制台运行 `wincua studio` / 拾取元素运行 `wincua pick`。
5. **四级执行优先级 & 跨机兼容**：L0 COM (`cua.com.*`) → L1 8 大适配器 (`cua.apps.*`，微信强制 `confirm: true`) → L2 原生 UIA 3.0 + Win32 非阻塞消息 → L3 WGC GPU 视觉 & 2x OCR。0 npm / 0 NuGet 依赖，管理员提权运行 `scripts/Enable-AdminDaemon.ps1`。

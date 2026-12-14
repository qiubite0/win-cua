# WinCUA v5.0 OS-Native 闭环自主桌面内核路由规则

当需要读取、启动或自动化操控本机 Windows 桌面软件窗口时：
1. **优先使用 `win-cua` v5.0 MCP 工具**（`cua_run_code` / `cua_status` / `cua_authorize`）：
   - 全局摸底先用 `cua.desktopDigest()`（`<200 Tokens`），单窗观测用 `win.state({ diffOnly: true })`——命中 **Shadow UI Graph** `<1ms` 零脏瞬返，携带 `observationId` + `targetHandle` + 4 级祖先指纹；
   - 密码框在底层 UIA 3.0 / Win32 统一以 `[secure]` 脱敏，绝不泄密。
2. **因果自愈单步闭环 + 路由先知（首选动作入口）**：
   - 高稳定交互首选 `win.act({ op, role, name, automationId, text, verifyEffect: true, selfHeal: true, returnDiff: true })`：单次 RPC 完成「3 级 fail-closed 语义重绑定 → 3 通道因果验真（UIA + 全局/局部 GPU/RAM 亮度网格）→ 静默安全升级自愈 → `RouteOracle` 跨会话路由学习」；
   - 视觉核验优先 `win.screenshot({ roiDiff: true, format: "jpeg" })` 仅回传变化脏区（实测降像素 92.2% / 字节 89.0%）。
3. **弹窗自治、安全熔断与事件反应堆**：
   - Revit/安装器/Office/浏览器长任务前调用 `cua.autopilot.armPreset("revitSafe" | "installerNext" | "officeSafe" | "browserNoise")`，0 LLM 往返 `<5ms` 静默消解并留存 `history()`；
   - 手动读写弹窗优先 `win.inspectDialog()`（Win32 `<2ms`）与 `win.clickDialogButton(regex)`（非阻塞 `WM_COMMAND`）；
   - 控件级 `DangerGuard` 默认拦截永久删除/转账/支付/格式化/关机等高危按钮（必须经用户确认后显式传 `{ force: true }`）。
4. **原生非抢焦 PiP 悬浮窗 + 隐形平行工位 + 0-Token 语义蓝图**：
   - 单屏无打扰后台干活用 `win.enterGhostMode()` + `cua.pip.show(win.hwnd)`（12 FPS 原生非抢焦画中画，支持拖拽/双击缩放/隐身窗实时透视），结束 `win.exitGhostMode()` + `cua.pip.hide()`；
   - 固定高频流程用 `cua.recipe.startRecord(name)` → 正常执行 → `cua.recipe.stopRecord()` 蒸馏为无坐标 `{{var}}` 语义蓝图，`cua.recipe.run(name, vars)` 实现 0-Token 毫秒级自愈复跑（单步断裂时返回精确 `failedStep` 供外科级 LLM 补救）；
   - 终端 CLI 支持 `wincua doctor` / `wincua pip` / `wincua oracle` / `wincua recipe` / `wincua studio` / `wincua pick`。
5. **四级路由优先级与收工**：
   - L0 COM 直连 (`cua.com.*`) → L1 8 大适配器 (`cua.apps.*`，微信发消息/文件强制 `confirm: true`) → L2 `win.act` / UIA 3.0 + `RouteOracle` 自愈 → L3 WGC GPU 视觉与 2x OCR；
   - 执行期间用户鼠标不打断 CUA，仅点击灵动岛红色 **「⏹ 终止」** 或 `Ctrl+Alt+Pause` 才中止并自动还原所有隐身窗与 PiP；结束调 `cua.done()`（或 `final: true`）。

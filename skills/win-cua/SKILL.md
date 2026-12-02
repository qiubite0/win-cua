---
name: win-cua
description: WinCUA v2.0 Ultimate Multi-Agent Desktop Bus — Ultimate Mode default-on (user mouse never interrupts execution until user clicks HUD red Stop or Ctrl+Alt+Pause), shared single-instance WinCuaDaemon_v2 (Named Pipe + FIFO queue for Antigravity/Claude/Codex/Cursor/CLI), zero-mouse COM lane (Excel/AutoCAD/Word), native UIA Patterns, 2x offline Windows Chinese+English OCR, template image matching (findImage/clickImage), frame stability wait, dual-monitor isolation, process lifecycle, and 8 desktop app adapters (`cua_run_code`).
---

# WinCUA v2.0 — 终极多 Agent 桌面总线

## 核心铁律
1. **终极模式默认开启（`humanYieldMode = "ultimate"`）**：用户甩鼠标、在主屏办公打字**绝不打断或拖慢 CUA 执行**；唯一停止条件是用户主动点击灵动岛醒目红色 **「⏹ 终止」**、托盘停止或 `Ctrl+Alt+Pause`（支持 `cua.setMode("soft_pause")` 一键切回柔和让路）。
2. **多 Agent 共享总线防互撞**：Antigravity、Claude Code、Codex、Cursor 与全局 `wincua` CLI 共享同一 `WinCuaDaemon_v2` 命名管道，自动 FIFO 排队不再报 `BUSY_CONCURRENT`；灵动岛实时显示 `[agentId]` 与排队数量。
3. **四级零干扰执行优先级**：
   - **L0 零界面 COM 直连（`cua.com.*`）**：Excel / AutoCAD / Word / WPS 连鼠标与窗口焦点都不碰；
   - **L1 8 大软件实战适配器（`cua.apps.*`）**：`fileDialog` / `cad` / `revit` / `wechat`（**强制 `confirm: true` 防误发锁**）/ `excel` / `explorer` / `browser` / `word`；
   - **L2 原生 UIA 控件树 + 真 Pattern + 零污染剪贴板**：`toggle/select/expand/collapse/setRange/setValue/pasteText/pasteFiles/drag/contextMenu`；
   - **L3 视觉兜底（离线 2x 中英 OCR + 模板找图 + 画面稳定）**：`win.ocr/findText/clickText`、`win.findImage/clickImage`、`win.waitVisualStable/waitVisualChange`。
4. **双屏隔离工位 & 进程掌控**：用 `cua.monitors()` + `win.moveToMonitor(1, "center")` 把 AI 操作窗口放到副屏安静干活；用 `cua.process.launchOrFocus(...)` 自动拉起软件（自动剥离 `ELECTRON_RUN_AS_NODE`）。
5. **穿透管理员窗口（UIPI）**：需操控管理员权限版 Revit/AutoCAD/安装器时，提示用户运行一次 `scripts/Enable-AdminDaemon.ps1` 注册高权限常驻任务。

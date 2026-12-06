---
name: win-cua
description: WinCUA v3.0 Event-Driven UIA 3.0 & Zero-LLM AutoPilot Desktop Bus — Kernel SetWinEventHook popup push (<1ms), O(1) GetLastActivePopup, zero-LLM DialogAutoPilot (<5ms auto-dismiss with audit trail), native COM UIA 3.0 (CUIAutomation8 hard timeouts + FindAllBuildCache) + zero-UIA Win32 dialog bypass, single-call incremental win.state({ diffOnly }), Ultimate Mode default-on, multi-agent FIFO daemon, COM lane, offline OCR, image matching, and 8 app adapters (`cua_run_code`).
---

# WinCUA v3.0 — 事件驱动 UIA 3.0 与零 LLM 弹窗自治桌面总线

## 核心铁律
1. **内核事件推送 + 零 LLM 弹窗自动驾驶仪（`cua.autopilot.*`）**：
   - 守护进程常驻 `SetWinEventHook`（`EVENT_SYSTEM_DIALOGSTART` / `EVENT_OBJECT_SHOW`）+ `GetLastActivePopup` O(1) 直锁，自动过滤离屏/Cloaked 幽灵窗；
   - Revit/CAD 长任务前一键布防 `cua.apps.revit.armSafeAutoDismiss()`（中英双语安全预设，绝不误点保存/删除确认），已知安全弹窗在 **`< 5ms`** 内本地静默消解（**0 LLM 往返**）并留存 `autopilot.history()` 审计日志；通用软件可直接 `cua.autopilot.arm(rules)`。
2. **双引擎极速通道（Win32 `< 2ms` 旁路 + 原生 COM UIA 3.0）**：
   - 弹窗读取/点击优先用 `win.inspectDialog()`（`#32770`/MFC `< 2ms`，TaskDialog/WPF `~15ms`）与 `win.clickDialogButton(regex)`（非阻塞 `PostMessage(WM_COMMAND, BN_CLICKED)`，绝不因 Revit 模态再生卡 500ms）；
   - 状态观测优先单次聚合 `win.state({ diffOnly })`（窗口信息 + 热弹窗 + 增量变化控件，砍 70–85% Token）。
3. **终极模式默认开启（`humanYieldMode = "ultimate"`）**：用户鼠标/打字绝不打断或拖慢 CUA，仅点击灵动岛红色 **「⏹ 终止」** 或 `Ctrl+Alt+Pause` 才中止。
4. **多 Agent 共享总线 + 四级执行优先级**：L0 COM 直连 (`cua.com.*`) → L1 8 大软件适配器 (`cua.apps.*`，微信强制 `confirm: true`) → L2 原生 UIA 3.0 Pattern & Win32 后台消息 → L3 离线 OCR / 找图 / 画面稳定。
5. **跨机器兼容 & UIPI 提权**：原生 UIA 3.0 互操作库已相对路径内置于 `driver/lib/Interop.UIAutomationClient.dll`（无需额外安装 SDK/NuGet）；需穿透管理员版 Revit/AutoCAD 时运行 `scripts/Enable-AdminDaemon.ps1`。

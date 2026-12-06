# WinCUA v3.0 事件驱动 UIA 3.0 与弹窗自治桌面总线路由规则

当需要读取、启动或自动化操控本机 Windows 桌面软件窗口时：
1. **优先使用 `win-cua` v3.0 MCP 工具**（`cua_run_code` / `cua_status` / `cua_authorize`），基于原生 COM UIA 3.0（`CUIAutomation8`）+ 内核 `SetWinEventHook` 弹窗推送 + 多 Agent 共享 FIFO 队列。
2. **弹窗自治与极速处理**：
   - 执行可能连续弹警告框的 Revit/CAD/办公长任务前，先调用 `cua.apps.revit.armSafeAutoDismiss()` 或 `cua.autopilot.arm(rules)`，实现 **0 LLM 往返、`< 5ms` 静默消解 + 审计日志**（绝不碰保存/删除确认）；
   - 手动读取/关闭弹窗优先用 `win.inspectDialog()`（Win32 `< 2ms`）与 `win.clickDialogButton(regex)`（非阻塞 `WM_COMMAND`）；
   - 窗口观测优先单次聚合 `win.state({ diffOnly: true })` 减少 Token 消耗。
3. **默认终极模式（鼠标零干扰）**：执行期间用户鼠标与主屏办公不受影响亦不打断 CUA，仅用户点击灵动岛红色 **「⏹ 终止」** 或 `Ctrl+Alt+Pause` 才立即中止；适合双屏协作时用 `win.moveToMonitor(1)` 将目标窗移至副屏安静执行。
4. **四级精准操控优先级**：
   - **L0 COM 直连**：操作已打开的 Excel/AutoCAD/Word/WPS 优先走 `cua.com.*` 零鼠标通道；
   - **L1 内置 8 大适配器**：`cua.apps.{fileDialog,cad,revit,wechat,excel,explorer,browser,word}`（微信发消息/发文件必须经用户确认并显式传 `confirm: true`）；
   - **L2 原生 UIA 3.0 + Win32 非阻塞消息 + 零污染剪贴板**：`win.state()/tree()` + `toggle/select/expand/pasteText/pasteFiles/drag/contextMenu` 合并进单次 `cua_run_code` 批脚本；
   - **L3 视觉兜底**：自绘文字用 `win.ocr/findText/clickText`，纯图标用 `win.findImage/clickImage`，加载等待用 `win.waitVisualStable`。
5. **弹窗续控与收工**：点弹窗按钮用 `win.clickAndFollow(btn)`（事件 `< 1ms` 唤醒）；全部结束时调 `cua.done()`（或 `final: true`）360ms 消散极光流光。

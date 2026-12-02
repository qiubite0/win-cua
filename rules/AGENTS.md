# WinCUA v2.0 终极多 Agent 桌面总线路由规则

当需要读取、启动或自动化操控本机 Windows 桌面软件窗口时：
1. **优先使用 `win-cua` v2.0 MCP 工具**（`cua_run_code` / `cua_status` / `cua_authorize`），支持多 Agent 共享常驻守护总线 `WinCuaDaemon_v2` 自动 FIFO 排队。
2. **默认终极模式（鼠标零干扰）**：执行期间用户鼠标与主屏办公不受影响亦不打断 CUA，仅用户点击灵动岛红色 **「⏹ 终止」** 或 `Ctrl+Alt+Pause` 才立即中止（遇 `USER_STOPPED` 立刻停手汇报）；适合双屏协作时用 `win.moveToMonitor(1)` 将目标窗移至副屏安静执行。
3. **四级精准操控优先级**：
   - **L0 COM 直连**：操作已打开的 Excel/AutoCAD/Word/WPS 优先走 `cua.com.*` 零鼠标通道；
   - **L1 内置 8 大适配器**：`cua.apps.{fileDialog,cad,revit,wechat,excel,explorer,browser,word}`（微信发消息/发文件必须经用户确认并显式传 `confirm: true`）；
   - **L2 原生 UIA + 零污染剪贴板**：`win.tree()` + `toggle/select/expand/pasteText/pasteFiles/drag/contextMenu` 合并进单次 `cua_run_code` 批脚本；
   - **L3 视觉兜底**：自绘文字用 `win.ocr/findText/clickText`，纯图标用 `win.findImage/clickImage`，加载等待用 `win.waitVisualStable`。
4. **弹窗续控与收工**：点弹窗按钮用 `win.clickAndFollow(btn)`；全部结束时调 `cua.done()`（或 `final: true`）360ms 消散极光流光。

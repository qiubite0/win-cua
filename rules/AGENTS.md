# WinCUA 常驻桌面控制路由规则

当需要读取或自动化操作本机 Windows 桌面软件窗口时：
1. **优先使用 `win-cua` MCP 工具**（`cua_run_code` / `cua_status` / `cua_authorize`），不抢物理鼠标、不截全屏。
2. **三步高效范式**：
   - 先读原生 UIA 控件树（`win.tree()`）按 `#id` 或选择器定位，不猜坐标；
   - 把查找、填写、点击、等待、回读校验合并进**单次 `cua_run_code` 本地批量脚本**一次跑完；
   - 点击可能弹出新窗/对话框的按钮时，优先用 `win.clickAndFollow(btn)` 或读取返回的 `appearedWindows` / `activeDialogs` 无缝继续控制新弹窗；
   - 整件任务全部完成后，在最后一步调用 `cua.done()`（或传 `final: true`）让彩色极光流光立即优雅消散（中间轮次默认保持 4.5s 柔和衔接不闪灭）。
3. **人性化视觉与软暂停**：操作期间会在目标窗外沿显示彩色渐变流光、操作涟漪留痕与底部极光灵动岛（支持随时点「暂停 / 继续 / 停止」或按 `Ctrl+Alt+Pause` 急停）；遇到 `USER_STOPPED` 或 `BUSY_CONCURRENT` 时停手并如实汇报。

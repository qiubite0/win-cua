# WinCUA 常驻桌面控制路由规则

当需要读取或自动化操作本机 Windows 桌面软件窗口时：
1. **优先使用 `win-cua` MCP 工具**（`cua_run_code` / `cua_status` / `cua_authorize`），不抢物理鼠标、不截全屏。
2. **三步高效范式**：
   - 先读原生 UIA 控件树（`win.tree()`）按 `#id` 或选择器定位，不猜坐标；
   - 把查找、填写、点击、等待、回读校验合并进**单次 `cua_run_code` 本地批量脚本**一次跑完；
   - 自绘/画布界面调用 `win.screenshot({ attach: true })` 仅裁目标单窗。
3. **人性化视觉与软暂停**：操作期间会自动在目标窗口外沿显示青蓝发光框、控件操作留痕与悬浮状态条（支持随时点击「暂停 / 继续 / 停止」）；遇到 `USER_STOPPED` 或 `BUSY_CONCURRENT` 时停手并如实汇报。

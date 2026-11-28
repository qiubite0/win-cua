# WinCUA 常驻桌面控制路由规则

当需要读取或自动化操作本机 Windows 桌面软件窗口时：
1. **优先使用 `win-cua` MCP 工具**（`cua_run_code` / `cua_status` / `cua_authorize`），而非整屏截图或抢物理鼠标的旧式 GUI 工具。
2. **三步高效范式**：
   - 先读原生 UIA 控件树（`win.tree()`）按节点编号 `#id` 精准定位，不猜坐标；
   - 把查找、填写、点击、等待、回读校验写进**单次 `cua_run_code` 本地批量脚本**一次跑完；
   - 仅在遇到自绘/画布/游戏界面时调用 `win.screenshot({ attach: true })` 单裁目标窗口，绝不抓全屏。
3. **尊重安全护栏**：遇到 `AUTH_REQUIRED` 时向用户确认或调用 `cua_authorize` 授权；遇到 `HUMAN_INTERVENTION`、`LOCKED_SCREEN` 或 `BUSY_CONCURRENT` 时立即停手并如实汇报。

---
name: win-cua
description: Windows-native persistent Computer Use via UI Automation control trees, background cursor-free actions, single-window cropped screenshots, and local batch scripts (`cua_run_code`). Use whenever controlling or inspecting local Windows desktop applications without stealing the user's mouse or capturing the full screen.
---

# WinCUA — Windows 原生无感桌面自动化

本技能由常驻插件 `win-cua` 提供，对标 DeepSeek Harness 0.2.3 `cua-mcp` 工程架构，针对 Windows 原生实现：
- **不瞎猜坐标**：优先读取 Windows 原生 UI Automation 控件树，按 `#id` 零误差定位。
- **全程不抢鼠标**：优先调用 UIA Patterns（`Invoke` / `Value` / `Toggle` / `SelectionItem` / `Scroll`），次选 Win32 后台窗口消息（`PostMessage` / `SendMessage`），物理光标不移动，用户可在其他窗口照常工作。
- **不截全屏**：遇到自绘/Canvas 界面时，用 `win.screenshot({ attach: true })` 仅裁剪目标窗口。
- **本地批量提速**：把「找窗口 → 查节点 → 填写 → 点击 → 等待 → 读回校验」合并为一次 `cua_run_code` 调用。
- **四重安全限制**：进程白名单授权（+ 高危黑名单）、锁屏停手、禁止并发、人手触碰目标窗立刻暂停让路。

## 标准工作流

1. 首次使用或忘记方法签名时，先调用 `cua_get_api_reference` 获取完整 `cua` API 文档。
2. 若目标进程尚未授权写操作（或 `cua_run_code` 返回 `AUTH_REQUIRED`），确认目标无风险后调用 `cua_authorize(processName, scope)`。
3. 在一次 `cua_run_code` 中完成批量探查与操作：

```js
// 示例：后台查找窗口 -> 读交互控件树 -> 按 #id 静默写入并回读验证
const win = await cua.findWindow({ process: "notepad" });
const tree = await win.tree({ interactiveOnly: true });
const input = (await win.find({ role: "Document" }))[0] || (await win.find({ role: "Edit" }))[0];
await win.setValue(input.id, "由 WinCUA 静默写入，未移动鼠标");
const check = await win.getText(input.id);
return { hwnd: win.hwnd, nodeId: input.id, verifiedText: check.text };
```

4. 若出现以下错误码，按约定处理：
   - `AUTH_REQUIRED`：调用 `cua_authorize` 授权该进程后再试（`session` 或 `persistent`）。
   - `HUMAN_INTERVENTION`：用户在目标窗口动了鼠标或敲了键盘，AI 已让路；等用户示意继续后调用 `cua_reset()` 解除暂停。
   - `LOCKED_SCREEN`：Windows 已锁屏，必须停止并通知用户。
   - `BUSY_CONCURRENT`：另一个 CUA 批量任务正在运行，等待其结束再试。
   - `BLOCKED_PROCESS`：目标为系统安全/密码管理器硬黑名单进程，拒绝自动化。

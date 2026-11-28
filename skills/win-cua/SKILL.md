---
name: win-cua
description: Windows-native persistent Computer Use via UI Automation control trees, background cursor-free actions, aurora rainbow glow HUD & bottom island, automatic popup/new-window handoff, soft-pause human yield, Set-of-Mark annotated screenshots, and local batch scripts (`cua_run_code`).
---

# WinCUA v1.2.1 — Windows 原生无感桌面自动化

## 核心范式
1. **原生控件树优先**：`await win.tree({ interactiveOnly: true })`，按 `#id` 或选择器（`{ role, nameContains, automationId }`）精准定位。
2. **弹窗与新窗口无缝续控**：
   - 点击可能弹出新窗/独立窗/模态框的按钮时，直接用 `const f = await win.clickAndFollow(btn)`，自动捕获新窗、把彩色流光切过去并抓树；
   - 跨轮操作时，留意每轮 `cua_run_code` 自动返回的 `appearedWindows` / `activeDialogs`，或调用 `await win.resolveActive()` 一键切到当前活跃弹窗。
3. **柔和衔接 + 显式收工**：
   - 中间轮次结束时，彩色流光默认柔和保持 **4.5 秒衔接态**（不闪灭、无后续指令自动淡出）；
   - 确定整件任务全部做完时，在最后一步调用 `cua.done()`（或传参数 `final: true`），360ms 立刻优雅收工取消发光。
4. **视觉辅助与单窗截图**：遇复杂/自绘界面用 `await win.screenshot({ annotate: true, attach: true })` 获取带 `#id` 编号的单窗标注图。

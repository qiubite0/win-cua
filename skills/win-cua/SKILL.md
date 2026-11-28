---
name: win-cua
description: Windows-native persistent Computer Use via UI Automation control trees, background cursor-free actions, glowing visual action trace HUD, soft-pause human yield, single-window cropped screenshots, and local batch scripts (`cua_run_code`). Use whenever controlling or inspecting local Windows desktop applications without stealing the user's mouse or capturing the full screen.
---

# WinCUA v1.1 — Windows 原生无感桌面自动化

本技能由常驻插件 `win-cua` 提供，专为 Windows 原生打造：
- **不瞎猜坐标**：通过 UIA `CacheRequest` 批量读取原生控件树，按 `#id` 或选择器零误差定位。
- **全程不抢鼠标**：L0 Win32 原生消息（`WM_SETTEXT`/`BM_CLICK`/`LB_SETCURSEL`）+ L1 UIA Patterns 静默后台执行，物理光标不移动。
- **视觉发光留痕与人性化交互**：操作时自动在目标窗外沿显示青蓝呼吸发光框、控件荧光操作留痕与不抢焦点悬浮状态条（支持随时点「暂停 / 继续 / 停止」）。
- **柔和让路不卡死**：检测到人手操作目标窗时自动进入琥珀色软暂停提示，离开 2.5 秒自动恢复续跑；远程/锁屏默认不停手。
- **本地批量提速**：把「找窗 → 读树 → 填写 → 勾选 → 点击 → 等待 → 校验」合并为一次 `cua_run_code`。

## 标准范例
```js
const win = await cua.findWindow({ titleContains: "报销单" });
await win.tree({ interactiveOnly: true });
await win.setValue({ automationId: "ProjectName" }, "苏州配电深化项目");
await win.click({ role: "Button", nameContains: "提交" });
const st = await win.waitFor({ automationId: "StatusOut", nameContains: "已保存" }, 3000);
return { verified: st.name };
```

## 常见错误码
- `USER_STOPPED`：用户点击了悬浮状态条上的「停止」按钮，必须立刻停止并汇报。
- `HUMAN_PAUSE_TIMEOUT`：软暂停等待超时（默认 60 秒），告知用户并在需要时继续。
- `BUSY_CONCURRENT`：另一个 CUA 批处理正在运行，等待其结束再试。

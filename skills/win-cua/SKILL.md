---
name: win-cua
description: WinCUA v4.5 OS-Native Autonomous Desktop Kernel — WGC + D3D11 60-120 FPS zero-occlusion GPU capture & zero-disk visual diff, zero-VM single-screen Ghost Mode, kernel SetWinEventHook popup push (<1ms) + zero-LLM DialogAutoPilot, immutable startup-locked bounded Capability Manifests + JSONL audit log, control-level DangerGuard (node + coordinate + autopilot), declarative run_steps + timeout-safe cua_run_code, zero-dep Python/TS SDKs, independent synthetic virtual cursor + WDA_EXCLUDEFROMCAPTURE HUD, and XSS-hardened Live Studio.
---

# WinCUA v4.5 — OS-Native 自主桌面内核

## 核心铁律
1. **GPU 零遮挡抓帧与零落盘视觉**：`win.screenshot({ format: "jpeg" })`、`win.waitVisualStable()`、`win.waitVisualChange()`、`win.findImage()` 默认走原生 WGC + D3D11 GPU 单窗合成直采（后台被遮挡/隐身照样 60 FPS 无损捕获、0 磁盘落盘，截图目录自动 LRU+配额收敛）；整屏直采走 `cua.captureMonitor(idx)`。
2. **单屏零 VM 隐形工位 (`Ghost Mode`) + 无污染合成虚拟光标**：无副屏时可用 `win.enterGhostMode()` 让目标窗完全隐形且鼠标穿透，WGC GPU 与 UIA3/Win32 照常操作，完成后 `win.exitGhostMode()`；所有 HUD 与微型合成虚拟光标默认启用 `WDA_EXCLUDEFROMCAPTURE`，绝不污染截图/OCR。
3. **双层安全护栏（启动期不可变 `bounded` 清单 + 运行期 `DangerGuard`）**：
   - 无人值守场景用 `wincua serve --permission-mode bounded --manifest manifests/revit-bim-bounded.json --approve-manifest` 启动不可篡改权限边界（支持 JSON 与 `cua-driver` 兼容 YAML，锁死 `allow.tools` / `resources.apps` / `desktop.display` / `clipboard` / `expires_after` / `idle_timeout`，自动写 `state/audit.jsonl`）；
   - `bounded` 模式下自动禁用 `cua_run_code`（杜绝 `node:vm` 逃逸），改用内核级声明式 `cua_run_steps`；
   - 默认启用控件级 + 坐标级 + AutoPilot `DangerGuard`，自动熔断永久删除/格式化/支付/转账/关机等高危按钮。
4. **内核事件推送 + 弹窗自动驾驶 + 0-Token 宏**：
   - 长任务前一键布防 `cua.autopilot.armPreset("revitSafe" | "installerNext" | "officeSafe" | "browserNoise")`；
   - 全局摸底优先 `cua.desktopDigest()`（`<200 Tokens`），单窗观测优先 `win.state({ diffOnly: true })`；
   - 重复流程用 `cua.macro.save/run` 固化成 0-Token 确定性宏；桌面级实时监听用 `cua.triggers.add(...)`。
5. **全生态运维与零依赖 SDK**：
   - 诊断与直调：`wincua doctor`、`wincua call <method> [json]`、`wincua gc`、`wincua studio`（一次性 30s 票据鉴权，零明文 Token 泄露）、`wincua pick`；
   - 外部自动化工作流直接引用零依赖 `sdk/python/wincua`（`WinCuaClient` / `AsyncWinCuaClient`）或 `sdk/ts`（`@wincua/sdk`，含 `X-WinCua-Session` 租约与看门狗防死锁）。
6. **四级执行优先级 & 跨机兼容**：L0 COM (`cua.com.*`) → L1 8 大适配器 (`cua.apps.*`，微信强制 `confirm: true`) → L2 原生 UIA 3.0 + Win32 非阻塞消息 → L3 WGC GPU 视觉 & 2x OCR。0 npm / 0 NuGet 依赖，管理员提权运行 `scripts/Enable-AdminDaemon.ps1`。

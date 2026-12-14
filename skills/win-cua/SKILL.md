---
name: win-cua
description: WinCUA v5.0 OS-Native Closed-Loop Autonomous Desktop Kernel — Causal 3-channel self-healing execution + RouteOracle, Shadow UI Graph (<2ms zero-dirty hit) + 3-tier deterministic rebind, GPU Dirty-ROI Delta Vision (-70~90% tokens), 0-Token Auto-Distilled Semantic Recipes with surgical LLM fallback, WGC 12 FPS native non-activating PiP mirror (Ghost-capable) + trapezoidal physics virtual cursor, [secure] root password redaction, WGC+D3D11 63.5 FPS, SetWinEventHook DialogAutoPilot, and 0 npm/NuGet deps.
---

# WinCUA v5.0 — OS-Native 端侧闭环桌面内核

## 核心铁律
1. **因果闭环自愈 + `RouteOracle` 自学习路由**：
   - `win.act({ op: "click", role, name, verifyEffect: true, selfHeal: true, returnDiff: true })` 单次 RPC 闭环完成「三阶解析 → 执行 → 32×32 GPU亮度/Event/UIA 三通道验真 → 假点击原地升级（L1.5 `LegacyIAccessible` / L2 叶子子窗完整鼠标链）→ 稳态后置增量树返回」；
   - `cua.oracle.status()` 查看按 `(process, windowClass, role)` 自学习的路由表；危险/提交语义自动禁止重试，杜绝重复提交。
2. **常驻 Shadow UI 图 + 三阶确定性回绑 + `[secure]` 密码根脱敏**：
   - `win.state()` 利用 `SetWinEventHook` 脏版本 + GPU 32×32 亮度零变化实现 `<2 ms` 热命中，返回 `observationId` + 不透明 `targetHandle` + `untrusted: true`；
   - 传 `observationId` 时自动防过期（`STALE_OBSERVATION`），`allowRebind: true` 严格在同 PID + 同 HWND 内按 `exact-locator → native-identifier → 4级祖先指纹 semantic-rebind` 回绑，多候选 fail-closed 抛 `AMBIGUOUS_TARGET`；
   - 密码框在 `Uia3Engine` 根部直接脱敏为 `[secure]`，绝不进入模型上下文、HUD 胶囊或日志。
3. **GPU 脏块 ROI 差分视觉 + WGC 63.5 FPS 零遮挡 + Ghost Mode**：
   - `win.screenshot({ format: "jpeg", roiDiff: true })` 基于内存 BGRA 帧 `<0.3 ms` 裁剪变化区域原分辨率切片，省 70–90% 视觉 Token；
   - `win.enterGhostMode()` 实现单屏零 VM 隐身并行工位，WGC 与 UIA3 照常运作。
4. **0-Token 语义蓝图自动蒸馏飞轮 (`cua.recipe`)**：
   - `cua.recipe.startRecording("id")` → 正常跑通一次 → `cua.recipe.stopRecording()` 自动沉淀去坐标、去 `#nodeId` 的语义配方；
   - 第 2 次起 `cua.recipe.run("id", { key: "val" })` / `wincua recipe run id key=val` 纯 C# 本地秒跑（0 LLM Token），单步失效时返回精确失败步 + ROI 截图做外科手术回退。
5. **原生 WGC 12 FPS 非抢焦悬浮 PiP 小窗 + 梯形物理虚拟光标**：
   - `cua.pip.show(hwnd, { zoom: 1 })` / `wincua pip <hwnd>` 呼出右上角置顶、永不抢焦（`WS_EX_NOACTIVATE`）、不污染截屏（`WDA_EXCLUDEFROMCAPTURE`）的原生预览窗，连 Ghost 隐身窗也能 12 FPS 实时看清（双击切 1×/2×/3×，点 `×` 5s 冷却）；
   - `VirtualCursorSpriteForm` 默认梯形加减速平滑滑行 + 点击脉冲波纹。
6. **四级执行优先级 + 零依赖全生态**：L0 COM (`cua.com.*`) → L1 8 大适配器 (`cua.apps.*`) → L1.5/L2 UIA 3.0 + `LegacyIAccessible` + 叶子子窗消息链 → L3 WGC GPU 视觉 & 2x OCR。0 npm / 0 NuGet，提供零依赖 `sdk/python` 与 `sdk/ts`。

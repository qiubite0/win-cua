<div align="center">

<img src="assets/logo.svg" width="88" height="88" alt="WinCUA Logo" />

# WinCUA v5.0

**端侧闭环 Windows 桌面 AI 外骨骼：不抢鼠标 · 63.5 FPS 隔墙透视 · 因果自愈闭环 · Shadow UI 图 <1ms 热命中 · GPU 脏块 ROI 省 92% 像素 · 0-Token 语义蓝图飞轮 · WGC 12 FPS 原生悬浮 PiP**
*<sub>底层内核：Causal 3-Channel Self-Healing + RouteOracle · Shadow UI Graph（SetWinEvent + 32×32×3 RGB 双脏检测）+ 三阶确定性回绑 · 色彩感知 GPU ROI 切片 · 0-Token 自动蒸馏语义蓝图 · WGC 12 FPS 非抢焦 PiP + 梯形物理光标 · [secure] 密码根脱敏 · Ghost Mode 隐身 · Bounded 不可变权限清单 + Py/TS SDK · 0 npm / 0 NuGet 跨机直跑</sub>*

[![Version](https://img.shields.io/badge/Release-v5.0.0%20Closed--Loop%20Kernel-10B981?style=flat-square)](https://github.com/qiubite0/win-cua/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?style=flat-square&logo=windows)](https://github.com/qiubite0/win-cua)
[![Runtime](https://img.shields.io/badge/.NET-9.0%20WGC%20%2B%20COM%20UIA%203.0-512BD4?style=flat-square&logo=dotnet)](https://github.com/qiubite0/win-cua)
[![Node](https://img.shields.io/badge/Node.js-18%2B%20Zero%20Deps-339933?style=flat-square&logo=nodedotjs)](https://github.com/qiubite0/win-cua)
[![Agents](https://img.shields.io/badge/Multi--Agent-Antigravity%20%7C%20Claude%20%7C%20Codex%20%7C%20DSH%20%7C%20CLI-0EA5E9?style=flat-square)](https://github.com/qiubite0/win-cua)
[![License](https://img.shields.io/badge/License-MIT-A855F7?style=flat-square)](LICENSE)

[**项目宣传主页**](https://qiubite0.github.io/win-cua/) · [**下载 v5.0.0 一键安装包**](https://github.com/qiubite0/win-cua/releases/latest) · [**v5.0 五大破圈内核**](#-v50-五大破圈内核从开环木偶到端侧闭环-os-代理) · [**对比 DSH / Codex / trycua**](#-深度对比wincua-v50-vs-dsh-computer-use--codex--trycua) · [**真机 15 项实测**](#-真机实测基准--15-项不变量全量验收) · [**30 秒安装**](#-30-秒全生态一键安装)

<br />

<img src="assets/summary-v5.0.png" width="100%" alt="WinCUA v5.0 一图流总结大图：五大破圈内核、真机实测指标与 15/15 不变量验收总览" />

<br />

<img src="assets/hero-v5.0.png" width="100%" alt="WinCUA v5.0 端侧闭环桌面外骨骼架构总览" />

</div>

---

## 🚀 v5.0 五大破圈内核（从「开环木偶」到「端侧闭环 OS 代理」）

1. **⚡ 因果闭环自愈引擎 + `RouteOracle` 自学习路由**：
   - 动作前 `<0.25 ms` 采样三通道基线（UIA 状态/文本 + `SetWinEventHook` 事件代号 + **`32×32×3` 色彩感知 GPU 全局/局部 RGB 网格**）；
   - 在 L0（`WM_COMMAND`/COM）与 L1（`UIA3`）之间补齐 **L1.5 `LegacyIAccessible.DoDefaultAction()`** 与 **L2 递归叶子子窗完整鼠标消息链**（`WM_NCHITTEST → WM_SETCURSOR → WM_MOUSEMOVE → WM_LBUTTONDOWN/UP`）；
   - 遇 Electron / 微信 / WebView2 / Revit 静默假点击时**驱动内原地自动升级（0 LLM 往返）**，并按 `(process, windowClass, role)` 落盘 `state/route-oracle.json`；危险语义自动禁重试防重复提交。
2. **🧠 常驻 Shadow UI 图（`<1 ms` 热命中）+ 三阶确定性回绑**：
   - 复用 `SetWinEventHook` 记按 HWND 的 `DirtyGen` + GPU 零变化检测，静态窗口复查 **`<1 ms` 热命中（实测 `123 ms → 0.0 ms`，246× 提速）**；
   - 每次观测颁发 `observationId` + 不透明 `targetHandle` + `untrusted: true`，过期硬拒 `STALE_OBSERVATION`，允许回绑时严格限定**同 PID + 同 HWND** 按 `exact-locator (1.0) → 唯一 AutomationId (0.95) → 4 级祖先指纹 semantic-rebind (0.85)` 回绑，同名多候选 fail-closed 抛 `AMBIGUOUS_TARGET`；
   - 新增单 RPC 闭环动词 **`win.act({ op, role, name, automationId, verifyEffect, selfHeal, returnDiff })`**，把「扫树→点击→等稳→再扫」4 轮交互压成 1 次调用。
3. **👁️ 色彩感知 GPU 脏块 ROI 差分视觉（像素 `-92.2%` / 体积 `-89.0%`）**：
   - 相比仅算灰度的 `32×32` 网格（对等亮度彩色高亮天生色盲），WinCUA v5.0 升级为 **`32×32×3` RGB 色彩网格（仅 3 KB L1 缓存）**，连 `Lime → DeepSkyBlue` 等亮度色变也能毫秒抓出；
   - `win.screenshot({ format: "jpeg", roiDiff: true })` 仅裁剪变化区域原分辨率切片 + 窗口坐标映射，视觉 Token 直降 70–92%，小图标/小字清晰度反升 2–3×；真机走 WGC GPU，RDP/VM/沙箱自动切换零落盘内存 `PrintWindow`。
4. **🔄 0-Token 语义蓝图自动蒸馏飞轮（`cua.recipe`）**：
   - `cua.recipe.startRecording("id")` 跑通一次后自动蒸馏为**去坐标、去 `#nodeId` 的语义配方**（保存 4 级祖先指纹 + AutomationId + Role/Name + `RouteOracle` 通道 + `{{var}}` 动态变量槽）；
   - 第 2 次起 C# Daemon 纯本地 **`0 LLM Token` 秒跑（实测 2 步填表导出 `403 ms`）**，控件重排也能三阶自愈；单步彻底缺失时精准停在 `failedStep`，附带该步预期描述与 ROI 截图做外科手术式回退 LLM。
5. **🪟 WGC 12 FPS 原生悬浮 PiP 小窗 + 梯形物理光标 + `[secure]` 密码根脱敏**：
   - `cua.pip.show(hwnd)` / `wincua pip <hwnd>` 呼出右上角无边框置顶小窗（`WS_EX_NOACTIVATE` 永不抢焦、`WDA_EXCLUDEFROMCAPTURE` 不污染截图），直连内存帧（**~11–12 FPS、0 磁盘、<1% CPU**），连 **Ghost Mode 隐身窗**也能实时清晰监看；支持拖拽、双击 `1×/2×/3×` 缩放、点 `×` 5s 冷却；
   - `VirtualCursorSpriteForm` 升级梯形加减速物理轨迹（`1600 px/s`）+ 到达波纹；
   - `Uia3Engine` 根部拦截 `UIA_IsPasswordPropertyId` / `ES_PASSWORD`，密码框强制脱敏为 `[secure]`，绝不泄露到模型上下文、HUD 或日志。

<div align="center">
<img src="assets/features-deep-v5.0.png" width="100%" alt="WinCUA v5.0 五大破圈内核全拆解" />
</div>

---

## ⚔️ 深度对比：WinCUA v5.0 vs DSH Computer Use / Codex / trycua / Windows-MCP

> WinCUA v5.0 精准吸收并超越了 **DSH Computer Use.app**（观测防过期、三阶确定性回绑、色彩升级版 `32×32×3` 视觉因果、物理光标、`[secure]` 根脱敏与原生悬浮 PiP）及 **trycua/cua-driver**（不可变 Bounded YAML/JSON 权限清单、`run_steps`、零依赖 SDK），同时牢牢握住 Windows 独有的 **63.5 FPS WGC 隔墙透视、Ghost 单屏隐身、0–16 ms 本地弹窗自治、COM L0 直连与 0-Token 蓝图自动蒸馏飞轮**。

<div align="center">
<img src="assets/comparison-v5.0-16x9.png" width="100%" alt="WinCUA v5.0 vs DSH Computer Use / Codex / trycua / Windows-MCP 全景对比" />
</div>

---

## 📊 真机实测基准 & 15 项不变量全量验收（`v4.5 8/8 + v5.0 7/7 = 15/15 PASS`）

<div align="center">
<img src="assets/benchmark-v5.0.png" width="100%" alt="WinCUA v5.0 真机实测基准与 15 项不变量全量验收" />
</div>

| 实测场景（Windows 11 x64 真机） | 传统方案 / 旧版 | **WinCUA v5.0 实测** | 核心突破 |
| :--- | ---: | ---: | :--- |
| **Shadow UI 图零脏热命中（重复观测）** | `123 ms`（冷扫） | **`0.0 ms` (`<1 ms` 均值)** | **246× 提速 · 事件+RGB 双脏检测** |
| **色彩感知 GPU 脏块 ROI 差分截图** | `25,316 B` (`760×500`) | **`2,792 B` (`207×143`)** | **像素 `-92.2%` · 体积 `-89.0%`** |
| **因果三通道验真 + RouteOracle 自学习** | 开环盲点靠 LLM 重试 | **3 通道全触发 + 0 LLM 自愈** | **`uia_name` + `gpu_luma_global/local`** |
| **0-Token 语义蓝图复跑（2 步变量填表导出）** | `8–15 s`（2 轮 LLM） | **`403 ms`（0 LLM Token）** | **UI 重排自愈 + 断步外科回退** |
| **原生非抢焦 PiP 透视 Ghost 隐身窗** | 需开浏览器 / 4 FPS | **450ms 渲染 5 帧 (~11.1 FPS)** | **0 磁盘 · 不抢焦点 · 防截屏污染** |
| **被遮挡 Revit 2018 逐窗截帧（`1780×1190`）** | `8.3 FPS` (`120.64 ms`) | **`63.5 FPS` (`15.75 ms/帧`)** | **7.7× 提速 · WGC+D3D11 零遮挡** |
| **连续 5 个真实 `#32770` 模态弹窗消解** | `~100,000 ms`（多轮 LLM） | **`316 ms` 总计（`0–16 ms`/个）** | **0 次 LLM 往返 · 100% 审计** |
| **密码框脱敏 + 高危误触防线** | 易泄密 / 易误删 | **`100%` `[secure]` + 硬拦截** | **根脱敏 + DangerGuard + Bounded** |

---

## 🧩 8 大内置桌面软件实战适配器（`cua.apps.*`）

| 适配器 | 覆盖软件 / 窗口 | 核心开箱即用能力 |
| :--- | :--- | :--- |
| **`cua.apps.revit`** | Autodesk Revit 2018–2026 | `armSafeAutoDismiss()` 双语弹窗护航、`inspectDialog()`（`2ms`）、`dismissAllWarnings()`、`clickRibbonTab()` |
| **`cua.apps.fileDialog`** | 全软件 `#32770` 打开/保存框 | `selectFile(path)` / `saveAs(path)`：直填完整路径 + 自动确认覆盖 |
| **`cua.apps.cad`** | AutoCAD / 浩辰 / 中望 CAD | COM 零鼠标优先 + UIA/OCR 兜底：`info()`、`sendCommand()`、`runCommands()`、`readHistory()`、`openDwg()`、`saveAs()` |
| **`cua.apps.wechat`** | 微信 3.x/4.x & 企业微信 | `searchChat()`、`readMessages()`、`sendText(..., { confirm })`、`sendFile(..., { confirm })`（**强制 `confirm: true` 防误发锁**） |
| **`cua.apps.excel`** | Microsoft Excel / WPS 表格 | COM 零鼠标优先 + TSV 剪贴板回退：`info()`、`gotoCell()`、`writeRange()`、`readRange()`、`exportPdf()`、`saveAs()` |
| **`cua.apps.word`** | Microsoft Word / WPS 文字 | COM 直连读写：`info()`、`readText()`、`appendText()`、`exportPdf()`、`saveAs()` |
| **`cua.apps.explorer`** | Windows 资源管理器 | `navigate(folder)`、`getCurrentPath()`、`newFolder(name)` |
| **`cua.apps.browser`** | 已登录本机 Edge / Chrome | `navigate(url)`、`newTab()`、`closeTab()`、`nextTab()`、`ocrPage()`、`saveDialog()` |

---

## ⚡ 30 秒全生态一键安装

### 环境要求
- Windows 10 (1903+) / Windows 11 (x64)（旧系统/RDP/VM 自动无缝降级零落盘内存 `PrintWindow`）
- **Node.js 18+**（推荐 Node 20 / 22 / 24）
- **.NET 9 Desktop Runtime**（或本机任意 .NET 6/8/9/10 SDK 自动编译；`winget install Microsoft.DotNet.DesktopRuntime.9`）

### 方式一：下载 Release 一键安装（推荐）
1. 前往 [Releases](https://github.com/qiubite0/win-cua/releases/latest) 下载 `win-cua-v5.0.0.zip` 并解压；
2. 双击 **`一键安装.bat`**，回车即可一键接入 **Antigravity + Claude Code + Codex + 全局 `wincua` CLI** 并自动运行 `wincua doctor` 自检。

### 方式二：源码克隆安装
```powershell
git clone https://github.com/qiubite0/win-cua.git
cd win-cua
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

---

## 💻 v5.0 实战代码示例

### 示例 1：单 RPC 因果闭环 `win.act()` + 色彩感知 GPU 脏块 ROI 视觉
```js
const win = await cua.findWindow({ process: "revit" });
// Shadow UI 图零脏 <1ms 热命中，自动带 observationId + targetHandle + 密码 [secure] 脱敏
const st = await win.state();

// 单次 RPC 闭环：三阶解析 → 执行 → 3通道因果验真(假点击原地升级) → 返回稳态后置 diff
const res = await win.act({
  op: "click",
  role: "Button",
  name: "导出明细表",
  verifyEffect: true,
  selfHeal: true,
  returnDiff: true
});

// 仅截取变化区域的原分辨率 ROI 切片（实测省 92.2% 像素 / 89.0% 体积）
const roi = await win.screenshot({ format: "jpeg", roiDiff: true, attach: true });
cua.done();
return { res, roi, oracle: await cua.oracle.status() };
```

### 示例 2：0-Token 语义蓝图自动蒸馏飞轮 + WGC 12 FPS 原生 PiP 监看 Ghost 隐身窗
```js
const win = await cua.findWindow({ process: "notepad" });
await win.enterGhostMode({ alpha: 1, clickThrough: true });
await cua.pip.show(win.hwnd, { title: "Ghost 后台监看", zoom: 1 }); // 右上角置顶不抢焦，双击切 1×/2×/3×

// 第 1 次录制并自动蒸馏去坐标语义配方（支持 {{var}} 槽位）
await cua.recipe.startRecording("export_bom", "填写项目名并导出");
const st = await win.state();
await win.setValue({ automationId: "txtProject" }, "{{projectName}}");
await win.click({ automationId: "btnExport" }, { verifyEffect: true, selfHeal: true });
await cua.recipe.stopRecording(true);

// 第 2 次起纯 C# 本地 0-Token 秒跑（UI 控件重排自动三阶回绑）
const replay = await cua.recipe.run("export_bom", { projectName: "MEP-B12" }, { hwnd: win.hwnd });
await cua.pip.hide();
await win.exitGhostMode();
cua.done();
return replay;
```

### 示例 3：全局 `wincua` v5.0 CLI 一行直控
```powershell
wincua doctor                     # 全链路体检（.NET 9 / Node / UIA3 / WGC GPU / 安全模式）
wincua pip 459944 1               # 呼出原生 WGC 12 FPS 非抢焦悬浮 PiP 小窗（传 off 关闭）
wincua oracle                     # 查看 RouteOracle 自学习路由亲和表（wincua oracle reset 重置）
wincua recipe list                # 列出已蒸馏的 0-Token 语义蓝图
wincua recipe run export_bom projectName=B12  # 纯本地 0-Token 秒跑语义蓝图
wincua studio                     # 一次性票据鉴权打开 Live Studio 实时监控台
wincua serve --permission-mode bounded --manifest manifests\revit-bim-bounded.json --approve-manifest
wincua stop                       # 紧急终止当前及所有排队任务（同步还原全部幽灵窗）
```

### 示例 4：零依赖 Python / TypeScript SDK
```python
from wincua import WinCuaClient

client = WinCuaClient(agent_id="bim-v5")
with client.session() as s:
    res = s.act(hwnd, op="click", role="Button", name="导出清单", verify_effect=True, self_heal=True)
    replay = s.recipe_run("export_bom", {"projectName": "Tower-A"}, hwnd=hwnd)
```

---

## 📄 License

本项目采用 [MIT License](LICENSE) 开源，欢迎 Star、Issue 与 PR。

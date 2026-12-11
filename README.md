<div align="center">

<img src="assets/logo.svg" width="88" height="88" alt="WinCUA Logo" />

# WinCUA v4.5

**不抢鼠标、不怕遮挡、永不误删、支持不可变权限白名单与零依赖 Py/TS SDK 的 Windows 桌面 AI 外骨骼（MCP + CLI + SDK + Live Studio）**
*<sub>底层内核：WGC+D3D11 63.5 FPS 零遮挡 GPU 捕获 · Ghost Mode 幽灵隐身 · 内核 SetWinEventHook + DialogAutoPilot 0–16 ms · 启动期不可变 Bounded Manifest（JSON/YAML）+ JSONL 审计 · DangerGuard 三端硬拦截 · 零依赖 Python/TypeScript SDK · 合成虚拟光标 + WDA_EXCLUDEFROMCAPTURE · 0 npm / 0 NuGet 跨机直跑</sub>*

[![Version](https://img.shields.io/badge/Release-v4.5.0%20OS--Kernel-10B981?style=flat-square)](https://github.com/qiubite0/win-cua/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?style=flat-square&logo=windows)](https://github.com/qiubite0/win-cua)
[![Runtime](https://img.shields.io/badge/.NET-9.0%20WGC%20%2B%20COM%20UIA%203.0-512BD4?style=flat-square&logo=dotnet)](https://github.com/qiubite0/win-cua)
[![Node](https://img.shields.io/badge/Node.js-18%2B%20Zero%20Deps-339933?style=flat-square&logo=nodedotjs)](https://github.com/qiubite0/win-cua)
[![Agents](https://img.shields.io/badge/Multi--Agent-Antigravity%20%7C%20Claude%20%7C%20Codex%20%7C%20Cursor%20%7C%20CLI-0EA5E9?style=flat-square)](https://github.com/qiubite0/win-cua)
[![License](https://img.shields.io/badge/License-MIT-A855F7?style=flat-square)](LICENSE)

[**项目宣传主页**](https://qiubite0.github.io/win-cua/) · [**下载 v4.5.0 一键安装包**](https://github.com/qiubite0/win-cua/releases/latest) · [**v4.5 新特性**](#-v45-新增核心能力安全边界--零依赖-sdk--内核加固) · [**真正解决什么**](#-它真正解决了什么大白话--专业底层) · [**对比 Codex Computer Use**](#-深度对比codex-原生-computer-use-vs-wincua-v40) · [**30 秒安装**](#-30-秒全生态一键安装)

<br />

<img src="assets/hero-v4.5.png" width="100%" alt="WinCUA v4.5 OS 级自治桌面内核架构总览" />

</div>

---

## 🚀 v4.5 新增核心能力（安全边界 + 零依赖 SDK + 内核加固）

1. **启动期不可变 `bounded` Capability Manifest（兼容 JSON & `cua-driver` YAML）**：
   - `wincua serve --permission-mode bounded --manifest manifests/revit-bim-bounded.json --approve-manifest` 锁定进程/窗口/工具/显示器/剪贴板/文件根白名单与 `expires_after`/`idle_timeout`；
   - 运行期硬禁用 `set_policy` / `authorize` / `shutdown` / `cua_run_code`（杜绝 `node:vm` 逃逸），自动切至内核级声明式 **`cua_run_steps`**，全部拦截落盘 `state/audit.jsonl`。
2. **零外部依赖 Python & TypeScript/ESM SDK**：
   - Python（`sdk/python/wincua`）：`WinCuaClient` + `AsyncWinCuaClient`，纯标准库零依赖，支持 `with client.session():`（`X-WinCua-Session` 租约 + 服务端看门狗防死锁）与 `run_steps()`；
   - TypeScript/ESM（`sdk/ts`，`@wincua/sdk`）：纯 Node 18+ 内置 `fetch` + 完整 `index.d.ts` 类型声明。
3. **独立轻量合成虚拟光标 + 全 HUD 抗截图污染**：
   - 独立 `<45 KB` 分层精灵窗（`VirtualCursorSpriteForm`，支持高 DPI 动态缩放与负坐标多屏），后台操作时显示非抢占虚拟指针与 `[agentId]` 徽章；
   - 全 HUD 启用 `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)`，绝不污染 `capture_monitor` / OCR / VLM 截图。
4. **工程稳定性与安全深度加固（8 项实机不变量自动回归 `tests/test_v45_invariants.py`）**：
   - 修复 `UiaEngine._windowCaches` 多线程竞态与 COM RCW 泄漏；
   - `AsyncLocalStorage` + `batchToken` 彻底阻断 `cua_run_code` 超时后的幽灵点击；
   - Live Studio 改为一次性 30s 票据换 `HttpOnly; SameSite=Strict` Cookie + 全 DOM 转义（零明文 Token 暴露、防窗口标题 XSS）；
   - 新增 `wincua doctor` / `wincua call` / `wincua serve` / `wincua gc`（截图目录自动 `.png/.jpg` 配额收敛）。

---

## 🎯 它真正解决了什么？（大白话 + 专业底层）

市面上的 AI 控电脑工具（包括大模型自带的 Computer Use）在演示视频里很酷，但一放到真实 Windows 办公与工程现场，往往有 **4 个致命痛点**：

1. **一让 AI 干活，你自己就没法用电脑了**
   - **传统做法**：AI 疯狂抢鼠标、必须把软件摆在最前面，一遮挡就失明。
   - **WinCUA 怎么解决**：**隔墙透视 + 幽灵隐身平行工位**——哪怕窗口被盖在最底下，AI 也能以 **63.5 FPS** 看清；开启隐身模式后窗口对你完全透明且鼠标穿透，你照常办公、AI 在背后干活。
   - <sub>底层机制：`WGC + D3D11` 纯 COM vtable 逐窗零遮挡捕获（`15.75 ms/帧`，比 `PrintWindow` 快 `7.7×`）+ `WS_EX_LAYERED(alpha=1) | WS_EX_TRANSPARENT` 隐身穿透（WGC 仍 `35 ms` 捕获原画）+ 终极模式仅点灵动岛急停才停。</sub>
2. **Revit / CAD / 安装器随便弹个框，AI 傻等半分钟还狂烧 Token**
   - **传统做法**：每弹一个框就要截图上传 → 等云端大模型看图思考 5–15 秒 → 回来点一下，5 个弹窗卡 100 秒。
   - **WinCUA 怎么解决**：**0 毫秒本地弹窗老司机**——常见安全弹窗本地规则当场毫秒秒杀，**不花一分钱大模型费用**，事后给你完整处理审计记录。
   - <sub>底层机制：常驻 Windows 内核 `SetWinEventHook(<1ms)` + `DialogAutoPilot` 规则引擎 + 纯 Win32 `2ms` 读框与异步 `PostMessage(WM_COMMAND)`，实测 5 连真实 `#32770` 模态弹窗总计 **`316 ms`（0 LLM 往返）**；内置 `revitSafe / installerNext / officeSafe / browserNoise` 四大双语预设。</sub>
3. **最怕 AI 出现幻觉，手滑点掉「永久删除 / 确认付款 / 微信群发」**
   - **传统做法**：只能靠写 Prompt 祈祷大模型别乱点。
   - **WinCUA 怎么解决**：**驱动层物理防误触死锁**——高危按钮在底层直接锁死，没有你显式放行根本按不下去。
   - <sub>底层机制：`DangerGuard` 中英文高危语义硬拦截（命中即抛 `DANGER_ACTION_BLOCKED`，必须显式 `{ force: true }`）+ 微信发消息/文件强制 `confirm: true` 双锁。</sub>
4. **装起来一堆环境报错、固定重复操作每次重烧 Token、后台黑盒干活不放心**
   - **WinCUA 怎么解决**：**0 依赖双击 30 秒装完**，固定动作存成参数化宏 **0 费用复跑**，浏览器自带 **Live Studio 实时直播监控台** 随时看 AI 干活、一键拾取控件代码。
   - <sub>底层机制：`0 npm` + `0 NuGet`；GPU BGRA 内存直算帧差分 `0` 磁盘落盘；`cua.macro`（`{{var}}` 模板）；三源事件触发器（`window` / `clipboard <1ms` / `visual`）；守护进程内嵌 `GET /studio` + `GET /stream`（MJPEG 实时流）与 `wincua pick`。</sub>

<div align="center">
<img src="assets/features-deep-v4.5.png" width="100%" alt="WinCUA v4.5 核心功能深度解析：8 大痛点到专业底层全拆解" />
</div>

---

## ⚔️ 深度对比：Codex Computer Use / trycua vs WinCUA v4.5

> **先说清楚大家最常问的问题：对比里说的 Codex，是指 Codex 的 Computer Use 吗？**
> **是的！** OpenAI Codex 桌面端（及 Responses API）已原生内置 **Computer Use**；同时开源社区也有跨平台的 `trycua/cua-driver`。WinCUA v4.5 已精准吸收 `cua-driver` 的不可变 Bounded 清单（JSON/YAML）、零依赖 Python/TS SDK、`run_steps` 与虚拟光标优势，同时保留 Windows 独有的 63.5 FPS 隔墙透视、Ghost 隐身、0ms 弹窗自治与 COM 直连。
>
> **两者不是二选一，而是「大脑 + OS 级机械外骨骼」的合体关系**：把 WinCUA v4.5 接进 Antigravity / Codex / Claude Code 后，**大模型专心规划，WinCUA 负责后台零干扰极速执行与双层安全锁**，立省 80% 视觉 Token 且绝不抢你鼠标！

<div align="center">
<img src="assets/comparison-v4.5-16x9.png" width="100%" alt="WinCUA v4.5 vs trycua / Codex Computer Use / Windows-MCP / CLI-Anything / 进程内 MCP 16:9 深度对比图" />
</div>

---

## 📊 真机实测基准 & 8 项不变量验收（Windows 11 · 活体非前台 Revit 2018）

<div align="center">
<img src="assets/benchmark-v4.5.png" width="100%" alt="WinCUA v4.5 真机实测基准与 8 项不变量验收（Windows 11 + 活体 Revit 2018）" />
</div>

| 实测场景（Windows 11 · 活体非前台 Revit 2018） | 传统方案 / 旧版 | **WinCUA v4.5 实测** | 核心突破 |
| :--- | ---: | ---: | :--- |
| **被遮挡 Revit 逐窗连续截帧（`1780×1190`）** | `8.3 FPS` (`120.64 ms`) | **`63.5 FPS` (`15.75 ms/帧`)** | **7.7× 提速 · WGC+D3D11 零遮挡无黄框** |
| **Ghost Mode 隐身窗（`alpha=1` 穿透）捕获** | 不可见 / 被遮挡失明 | **`35 ms` 全清晰原画** | **人眼 0 感知 · WGC GPU 穿透捕获** |
| **视觉稳态检测（`waitVisualStable` 6 帧）** | 每帧写磁盘 PNG | **`0` 磁盘文件写入** | **GPU BGRA 内存直算差分（`<0.3 ms`）** |
| **连续 5 个真实 `#32770` 模态弹窗消解** | `~100,000 ms`（多轮 LLM） | **`316 ms` 总计（`0–16 ms`/个）** | **0 次 LLM 往返 · 100% 审计日志** |
| **DangerGuard 中英文破坏性按钮拦截** | 易被 AI 幻觉误点 | **`100%` 硬拦截 / `1 ms` force 放行** | **中英双语高危语义内核锁** |
| **内嵌 Live Studio + 实时视频流** | 需额外推流工具 | **HTTP 200 · 8 帧连续 MJPEG 推流** | **浏览器直看 AI 干活 + 一键急停** |
| **活体 Revit 2018 主窗交互控件扫描** | `15,115 ms`（UIA 2.0） | **`2,837 ms`** | **5.3× 提速 · `budgetMs` 防卡死** |
| **核心 6 步表单写入/勾选/点击合计** | `12,172 ms` | **`23 ms`** | **529× 提速 · 光标移动 `0 px`** |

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
- Windows 10 (1903+) / Windows 11 (x64)（旧版 Win10 自动无缝降级 `PrintWindow`）
- **Node.js 18+**（推荐 Node 20 / 22 / 24）
- **.NET 9 Desktop Runtime**（若本机已装 .NET 6/8/9/10 SDK 会自动编译适配；否则运行 `winget install Microsoft.DotNet.DesktopRuntime.9`）

### 方式一：下载 Release 一键安装（推荐）
1. 前往 [Releases](https://github.com/qiubite0/win-cua/releases/latest) 下载 `win-cua-v4.5.0.zip` 并解压；
2. 双击 **`一键安装.bat`**，回车即可一键接入 **Antigravity + Claude Code + Codex + 全局 `wincua` CLI** 并自动运行 `wincua doctor` 自检。

### 方式二：源码克隆安装
```powershell
git clone https://github.com/qiubite0/win-cua.git
cd win-cua
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

### 开启管理员高权限模式（可选，穿透 UIPI 操控管理员版 Revit / AutoCAD / 安装器）
```powershell
powershell -ExecutionPolicy Bypass -File "$env:USERPROFILE\.gemini\config\plugins\win-cua\scripts\Enable-AdminDaemon.ps1"
# 如需切回普通用户权限：运行 Disable-AdminDaemon.ps1
```

---

## 💻 v4.5 实战代码示例

### 示例 1：WGC 零遮挡 GPU 截帧 + Ghost 隐身窗 + 零落盘等待
```js
const revit = await cua.findWindow({ process: "revit" });
const bench = await revit.benchmarkCapture(30);                  // WGC 63.5 FPS vs PrintWindow 8.3 FPS
const stable = await revit.waitVisualStable({ stableMs: 400 });  // 0 磁盘文件写入

// Ghost Mode：窗口对人眼完全透明且鼠标穿透，但 WGC GPU 照常 35ms 清晰截屏
const note = await cua.findWindow({ process: "notepad" });
await note.enterGhostMode({ alpha: 1, clickThrough: true });
const shot = await note.screenshot({ format: "jpeg", quality: 85, useGpu: true });
await note.exitGhostMode();

cua.done();
return { speedup: bench.speedupFactor, zeroDisk: stable.zeroDisk, shot: shot.method };
```

### 示例 2：4 大弹窗预设 + 零 LLM 参数化宏 + 三源事件触发器
```js
await cua.autopilot.armPreset("revitSafe"); // revitSafe / installerNext / officeSafe / browserNoise

cua.macro.save("wait_revit_ready", [
  { op: "findWindow", process: "{{proc}}" },
  { op: "waitVisualStable", opts: { stableMs: 300, intervalMs: 60 } }
], { description: "等待 Revit 视图渲染稳定" });
const runRes = await cua.macro.run("wait_revit_ready", { proc: "revit" });

await cua.triggers.add({ id: "watch-clip", kind: "clipboard", pattern: "https://" });
cua.done();
return { runRes, studioUrl: cua.studioUrl() };
```

### 示例 3：全局 `wincua` v4.5 CLI 一行直控
```powershell
wincua doctor                 # 全链路体检（.NET 9 / Node / UIA3 / WGC GPU / 安全模式 / 截图占用）
wincua call desktop_digest    # 零冷启直调任意驱动 RPC
wincua serve --permission-mode bounded --manifest manifests\revit-bim-bounded.json --approve-manifest
wincua gc --keep 80 --max-mb 30  # 立即按配额清理 state/captures
wincua status                 # 查看版本、WGC GPU 引擎、UIA 3.0、UIPI 提权与队列
wincua digest                 # <200 Token 全局桌面摘要（多屏/窗口/光标/剪贴板）
wincua pick 2000              # 2 秒后拾取鼠标下控件并直接输出可粘贴代码
wincua bench 459944 30        # 对指定窗口跑 WGC GPU vs PrintWindow 30 帧基准
wincua studio                 # 一次性票据鉴权打开 XSS 加固版 Live Studio 实时视频控制台
wincua ghost-restore          # 一键复原全部 Ghost Mode 隐身窗口
wincua macro list             # 列出已保存的零 LLM 参数化宏
wincua stop                   # 紧急终止当前及所有排队任务（同步还原全部幽灵窗）
```

### 示例 4：零依赖 Python / TypeScript SDK（无需 MCP 直接编排工作流）
```python
# Python 3.9+（零第三方依赖：pip install -e sdk/python）
from wincua import WinCuaClient

client = WinCuaClient(agent_id="bim-batch")
with client.session() as s:
    res = s.run_steps([
        {"op": "find_window", "process": "revit"},
        {"op": "get_window_state", "diffOnly": True}
    ])
```
```ts
// Node 18+ / TypeScript（零第三方依赖：import from "./sdk/ts/index.mjs"）
import { WinCuaClient } from "@wincua/sdk";

const client = new WinCuaClient({ agentId: "ts-flow" });
const doc = await client.doctor();
const res = await client.runSteps([{ op: "desktop_digest" }]);
```

---

## 📄 License

本项目采用 [MIT License](LICENSE) 开源，欢迎 Star、Issue 与 PR。

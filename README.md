<div align="center">

<img src="assets/logo.svg" width="88" height="88" alt="WinCUA Logo" />

# WinCUA v3.0

**事件驱动 · 原生 COM UIA 3.0 · 零 LLM 弹窗自动驾驶的 Windows 桌面总线（MCP + CLI）**
*内核 `SetWinEventHook` 毫秒推送 · `DialogAutoPilot` 0–16 ms 自动消弹窗 · `CUIAutomation8` 硬超时防卡死 · 零第三方依赖跨机直跑*

[![Version](https://img.shields.io/badge/Release-v3.0.0%20Event--Driven-10B981?style=flat-square)](https://github.com/qiubite0/win-cua/releases/latest)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?style=flat-square&logo=windows)](https://github.com/qiubite0/win-cua)
[![Runtime](https://img.shields.io/badge/.NET-9.0%20COM%20UIA%203.0-512BD4?style=flat-square&logo=dotnet)](https://github.com/qiubite0/win-cua)
[![Node](https://img.shields.io/badge/Node.js-18%2B%20Zero%20Deps-339933?style=flat-square&logo=nodedotjs)](https://github.com/qiubite0/win-cua)
[![Agents](https://img.shields.io/badge/Multi--Agent-Antigravity%20%7C%20Claude%20%7C%20Codex%20%7C%20Cursor%20%7C%20CLI-0EA5E9?style=flat-square)](https://github.com/qiubite0/win-cua)
[![License](https://img.shields.io/badge/License-MIT-A855F7?style=flat-square)](LICENSE)

[**项目宣传主页**](https://qiubite0.github.io/win-cua/) · [**下载 v3.0.0 一键安装包**](https://github.com/qiubite0/win-cua/releases/latest) · [**30 秒全生态安装**](#-30-秒全生态一键安装) · [**v3.0 API 文档**](server/api-reference.mjs)

<br />

<img src="assets/hero-v3.0.png" width="100%" alt="WinCUA v3.0 事件驱动 UIA 3.0 与零 LLM 弹窗自动驾驶架构总览" />

</div>

---

## 🔥 WinCUA v3.0 五大跨代突破

传统 Computer Use（含轮询式 UIA 工具）在真实工程与办公场景下之所以慢，根源在于 **「80ms 轮询发现延迟 + 旧版 UIA 2.0 无边界扫树卡 15 秒 + 每次弹窗都要 LLM 往返思考 10–30 秒」**。

**WinCUA v3.0** 从内核层、协议层到智能体自治层全面重构，保持 **0 npm 包 + 0 NuGet 包**，让任意 Windows 10/11 用户开箱即用：

### 1. ⚡ 内核 `SetWinEventHook` 零轮询推送 + O(1) `GetLastActivePopup`
- 守护进程常驻 Windows 内核窗口事件监听（`EVENT_SYSTEM_DIALOGSTART` / `EVENT_OBJECT_SHOW` / `EVENT_OBJECT_DESTROY`，空闲 0% CPU），`waitDialog()` 与 `clickAndFollow()` 在弹窗创建同一毫秒（**`< 1 ms`**）唤醒，彻底告别 `80ms` 睡眠轮询。
- 检测模态弹窗优先调 O(1) 内核 API `GetLastActivePopup`，叠加虚拟桌面边界校验与 `DWMWA_CLOAKED` 过滤，**100% 免疫 Revit `(10000, 10000)` 离屏 `"族"` 等幽灵窗劫持**。

### 2. 🤖 零 LLM 往返「弹窗自动驾驶仪 `DialogAutoPilot`」（25 秒 → 0–16 ms）
- 通用本地规则引擎 `cua.autopilot.{arm, disarm, status, history}` 支持任意 Windows 软件（Revit / AutoCAD / Excel / 安装器 / ERP / 浏览器），按进程、标题正则、正文正则、按钮正则在本地 **0–16 ms** 静默消解弹窗，**0 次 LLM 往返、0 鼠标移动、0 焦点抢占**，并记录完整环形审计日志。
- 内置中英双语安全护航预设 **`cua.apps.revit.armSafeAutoDismiss()`**（覆盖 1E9、无法保持连接、族覆盖、模型升级、重命名视图→否等非破坏性弹窗，**绝不误点保存/删除确认**），长耗时任务期间全程后台护航不卡死。

### 3. 🚀 全面升维原生 COM UIA 3.0（`CUIAutomation8`）+ 零 UIA Win32 旁路
- 弃用 2006 年旧版 `.NET System.Windows.Automation`（UIA 2.0），通过内置相对路径互操作库 [`driver/lib/Interop.UIAutomationClient.dll`](driver/lib/Interop.UIAutomationClient.dll) 零依赖直连系统原生 `UIAutomationCore.dll`（`CUIAutomation8` / `IUIAutomation2`），启用硬超时防死锁（`ConnectionTimeout=250ms`、`TransactionTimeout=1000ms`），无需安装 VS/SDK，其他用户开箱编译运行。
- **双引擎分层**：`#32770` / MFC / WinForms 弹窗直走纯 Win32 `EnumChildWindows`（**`2 ms`** 读完全部提示正文与按钮）；`TaskDialog (DirectUIHWND)` / WPF 弹窗与巨型主窗走剪枝单包 `FindAllBuildCache` + 预算控制 `budgetMs`。

### 4. 🎯 真·后台非阻塞点击梯队（彻底消除 500ms 模态超时）
- 原生按钮点击改用异步 **`PostMessage(parent, WM_COMMAND, (BN_CLICKED << 16) | ctrlId, btnHwnd)`**（驱动实测 **`2 ms`**），后台无需激活窗口，绝不因 Revit/CAD 模态再生卡满 500ms 超时或误点后方界面。

### 5. 📊 单次增量聚合观测（`win.state({ diffOnly: true })`）+ 终极多 Agent 共享总线
- 借鉴并超越 `trycua/cua` 的 `get_window_state`：一次 RPC 返回窗口元数据 + 热弹窗 + 可交互控件树（开启 `diffOnly: true` 仅吐变化/新增控件，未变帧返回 **`0` 节点**，省 70–85% Token）。
- 延续 v2.0 全部王牌能力：**终极模式默认开启**（鼠标绝不打断，仅点底部极光灵动岛大号红色 **「⏹ 终止」** 或 `Ctrl+Alt+Pause` 才停）、多 Agent 共享 `WinCuaDaemon_v2` FIFO 排队、UIPI 提权穿透、COM 零鼠标直连、2x 离线中文 OCR、纯 C# `LockBits` 找图与零污染剪贴板。

---

## 📊 v3.0 实测性能突破（Windows 11 · 活体 Revit 2018）

<div align="center">
<img src="assets/benchmark-v3.0.png" width="100%" alt="WinCUA v3.0 实测性能与 Revit 弹窗专项突破对比" />
</div>

| 实测场景 | 改造前 (v2.0 / 传统轮询) | **WinCUA v3.0 实测** | 突破亮点 |
| :--- | ---: | ---: | :--- |
| **连续 5 个真实 `#32770` 模态弹窗消解** | `~100,000 ms`（多轮 LLM） | **`316 ms` 总计（`0–16 ms`/个）** | **0 次 LLM 往返 · 100% 审计日志** |
| **单弹窗读取 + 点击（`inspect` + `click`）** | `500–3,000+ ms`（全树+阻塞） | **`2 ms` 读 + `2 ms` 点** | **纯 Win32 旁路 + 异步 `WM_COMMAND`** |
| **活体 Revit 2018 主窗交互控件扫描** | `15,115 ms`（UIA 2.0） | **`2,837 ms`** | **5.3× 提速 · 支持 `budgetMs` 控时** |
| **Revit 离屏幽灵窗 `"族"` `(10000,10000)`** | 100% 劫持 `dialogs()` | **`0` 误报（`4 ms`）** | **虚拟桌面边界 + Cloaked 净化** |
| **核心 6 步表单写入/勾选/点击合计** | `12,172 ms` | **`23 ms`** | **529× 提速 · 光标移动 `0 px`** |
| **双 Agent 并发执行（Claude + Codex）** | 报错 `BUSY_CONCURRENT` | **`724 ms` FIFO 平滑串行** | **单实例共享守护总线 0 冲突** |

---

## 🧩 8 大内置桌面软件实战适配器（`cua.apps.*`）

| 适配器 | 覆盖软件 / 窗口 | 核心开箱即用能力 |
| :--- | :--- | :--- |
| **`cua.apps.revit`** | Autodesk Revit 2018–2026 | **v3.0 全面升级**：`armSafeAutoDismiss()` 中英双语弹窗护航、`inspectDialog()`（`2ms`）、`dismissWarning()`、`dismissAllWarnings()`、`clickRibbonTab()` |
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
- Windows 10 / 11 (x64)
- **Node.js 18+**（推荐 Node 20 / 22 / 24）
- **.NET 9 Desktop Runtime**（若本机已装 .NET 6/8/9/10 SDK 会自动编译适配；否则运行 `winget install Microsoft.DotNet.DesktopRuntime.9`）

### 方式一：下载 Release 一键安装（推荐）
1. 前往 [Releases](https://github.com/qiubite0/win-cua/releases/latest) 下载 `win-cua-v3.0.0.zip` 并解压；
2. 双击 **`一键安装.bat`**，回车即可一键接入 **Antigravity + Claude Code + Codex + 全局 `wincua` CLI** 并完成自检。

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

## 💻 实战代码示例

### 示例 1：Revit 零 LLM 弹窗自动驾驶 + 增量观测（v3.0 新特性）
```js
// 1. 一键布防 Revit 中英双语安全弹窗护航（本地 <5ms 静默消解，不碰保存/删除）
await cua.apps.revit.armSafeAutoDismiss({ ttlMs: 600000 });

// 2. 任意自定义软件规则（如 AutoCAD / 安装器 / ERP）
await cua.autopilot.arm([
  { id: "cad-ok", process: "acad", bodyRegex: "继续|Continue", buttonRegex: "^(确定|OK)$" }
]);

// 3. 单次增量观测：窗口元信息 + 实时弹窗 + 仅变化的交互控件
const revit = await cua.apps.revit.attach();
const st = await revit.win.state({ diffOnly: true, budgetMs: 800 });

// 4. 事后查询完整自动消弹窗审计记录
const audit = await cua.apps.revit.autoDismissHistory();
cua.done();
return { returnedNodes: st.returnedNodes, dismissedCount: audit.entries.length, audit };
```

### 示例 2：双屏隔离 + 零鼠标 COM 直连 Excel & AutoCAD
```js
const xl = await cua.com.excel.writeRange("A1", [["项目", "管径", "数量"], ["冷冻水主干管", "DN150", 48]]);
const cad = await cua.apps.cad.attach();
await cad.win.moveToMonitor(1, "center"); // 把 CAD 安静放到副屏
const cadInfo = await cad.info();
await cad.runCommands(["_ZOOM", "E", "_QSAVE"]);
cua.done();
return { xl, cadInfo };
```

### 示例 3：全局 `wincua` CLI 一行直控
```powershell
wincua status                        # 查看共享总线状态、uia3Active、isElevated、AutoPilot 与排队数
wincua monitors                      # 查看多屏分辨率与工作区坐标
wincua mode ultimate                 # 开启终极模式（鼠标零干扰，仅点终止才停）
wincua stop                          # 紧急终止当前及所有排队任务
wincua run "return await cua.autopilot.status()"
```

---

## 📄 License

本项目采用 [MIT License](LICENSE) 开源，欢迎 Star、Issue 与 PR。

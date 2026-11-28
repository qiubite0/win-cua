<div align="center">

<img src="assets/logo.svg" width="96" height="96" alt="WinCUA Logo" />

# WinCUA

**Windows 原生常驻 Computer Use MCP 插件**
*不瞎猜坐标 · 全程不抢鼠标 · 绝不截全屏 · 本地批量提速 529×*

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11-0078D6?style=flat-square&logo=windows)](https://github.com/qiubite0/win-cua)
[![Runtime](https://img.shields.io/badge/.NET-9.0%20Native%20UIA-512BD4?style=flat-square&logo=dotnet)](https://github.com/qiubite0/win-cua)
[![Node](https://img.shields.io/badge/Node.js-18%2B%20Zero%20Deps-339933?style=flat-square&logo=nodedotjs)](https://github.com/qiubite0/win-cua)
[![MCP](https://img.shields.io/badge/Protocol-MCP%20Stdio-0EA5E9?style=flat-square)](https://github.com/qiubite0/win-cua)
[![License](https://img.shields.io/badge/License-MIT-10B981?style=flat-square)](LICENSE)

[**项目介绍页**](https://qiubite0.github.io/win-cua/) · [**下载 v1.2.0 一键安装包**](https://github.com/qiubite0/win-cua/releases/latest) · [**快速上手**](#-30-秒一键安装) · [**API 文档**](server/api-reference.mjs)

</div>

<p align="center">
  <img src="assets/infographic-v1.2.png" alt="WinCUA v1.2.0 一图看懂科普介绍图" width="100%" />
</p>

---

## ✨ 为什么做 WinCUA？

传统截图点坐标派 Computer Use 在 Windows 上普遍存在四大痛点：**慢（走一步截一次全屏问云端）、费 Token、点不准（DPI/挪窗失效）、抢鼠标（AI 干活时人只能干看着）**。

受 DeepSeek Harness `cua-mcp` 工程思路启发，**WinCUA v1.2** 专为 Windows 10/11 从零构建了一套**零第三方依赖（零 npm 包、零 NuGet 包）**的原生常驻引擎：

1. **原生控件树零误差定位**：通过 .NET 原生 Windows UI Automation + `CacheRequest` 单次 IPC 批量预取控件树，按短编号 `#1`, `#2` 或查询选择器 `{ role, nameContains, automationId }` 精准命中，不猜屏幕坐标。
2. **全程不抢鼠标，左右屏互不干扰**：L0 原生 Win32 后台消息（`WM_SETTEXT` / `BM_CLICK` / `LB_SETCURSEL`）+ L1 UIA Control Patterns 静默直发目标窗口 `HWND`；**物理光标一像素不动**，你左屏照常回微信画图，右窗 AI 静默跑完。
3. **彩色流光渐变 HUD + 底部极光灵动岛（v1.2 全面重塑）**：
   - 独立 UI 线程 32-bit Per-Pixel Alpha 穿透绘制，0 挡点击、0 抢焦点、0 拖累主线程；
   - **60fps 彩色流动霓虹边框**（电光青 → 极光蓝 → 霓虹紫 → 玫红粉 → 落日橙），最大化窗口自动内缩贴边；
   - **控件操作涟漪留痕**：每次写入/点击/勾选在控件处绽放彩虹框 + 扩散涟漪圆环 + 动作气泡；
   - **底部避让极光灵动岛 + 任务完成 320ms 自动消散**：停靠目标窗口底部绝不挡 Revit/CAD/Office 顶部 Ribbon，内置 **`⏸` / `▶` / `⏹`** 与彩色进度条；任务完成瞬间丝滑消散 + 2.6s 防残留看门狗，**100% 零黑框残留**；
   - **托盘右键控制 + 全局急停热键**：托盘一键切策略，`Ctrl+Alt+Pause` 硬件级秒停。
4. **Set-of-Mark 编号打标截图 + 模态弹窗自动接管（v1.2 新增）**：
   - `win.screenshot({ annotate: true, attach: true })` 在单窗图上自动标注 `#1` `#2` `#14` 彩框，视觉盲区零点偏；
   - `await win.waitDialog(3000)` 一行自动接管「另存为 / 确认」等模态子弹窗。
5. **柔和软暂停 + 远程锁屏不停手 + 最大权限**：碰目标窗切换琥珀呼吸光并倒计时（离开 2.5s 自动续跑）；默认 `stopOnLockScreen: false` 适配 RDP 远程挂机，零硬黑名单局限。

---

## ⚔️ 与传统截图派 Computer Use 对比

| 对比维度 | 传统截图点坐标派（`windows-mcp` 等） | **WinCUA** |
| :--- | :--- | :--- |
| **控件定位方式** | 截整屏发云端看图猜坐标 | 原生 UIA 控件树 `#id` / 选择器零误差定位 |
| **物理鼠标占用** | 强占光标和焦点，人机互斥 | 后台直发目标 `HWND`，**物理光标零移动** |
| **执行效率** | 每步往返云端，6 步耗时 20~40 秒 | 本地批量脚本一次闭环，**6 步核心交互仅 23ms** |
| **自绘/画布截图** | 截取整块桌面，暴露隐私且费 Token | `PrintWindow` **单窗裁剪**，默认最大宽 1280px |
| **人手接管体验** | 和 AI 抢鼠标打架 | 监测到人手碰目标窗 **66ms 内自动停手让路** |
| **外部依赖** | Python venv / Playwright / 大量依赖 | **0 npm 包 + 0 NuGet 包**，整个发布包仅 167 KB |
| **多端共用** | 易并发冲突 | Antigravity / Codex / Claude Desktop 共用 + 跨进程互斥锁 |

---

## 🚀 实测性能基准（Windows 11，45 控件真实表单）

同一套 14 步端到端任务（找窗 → 冷/热抓树 → 查找 6 控件 → 写 2 个中文字段 → 勾 2 个复选框 → 选列表项 → 点提交 → 轮询等待状态更新 → 单窗裁剪截图）：

| 测试指标 | 初始版本（UIA 2.0 同步调用） | **优化后（WinCUA v1.0.0）** | 提速倍数 |
| :--- | ---: | ---: | ---: |
| **全流程 14 步总耗时**（含发光 HUD） | `13,082 ms` | **`667 ms`** | **19.6×** |
| **核心 6 步写入/勾选/点击合计** | `12,172 ms` | **`23 ms`** | **529×** |
| 文本写入 `setValue`（含回读校验） | `2,010 ms` | **`0 ~ 3 ms`** | **670×+** |
| 复选框切换 `toggle` | `2,035 ms` | **`1 ~ 4 ms`** | **508×+** |
| 列表项选择 `select` | `2,033 ms` | **`3 ms`** | **677×** |
| 按钮点击 `click` | `2,041 ms` | **`12 ms`** | **170×** |
| 状态等待 `waitFor` | `411 ms` | **`147 ms`** | **2.8×** |
| 单窗口 `PrintWindow` 截图 | `47 ms` | **`31 ms`** | **1.5×** |
| 全桌窗口枚举（16 应用 / 25 窗） | — | **`49 ms`** | — |

---

## 🏗️ 架构总览

```mermaid
flowchart LR
    A["AI Client<br/>Antigravity / Codex / Claude"] -->|MCP Stdio JSON-RPC| B["Node 24 MCP Server<br/>mcp-server.mjs (零依赖)"]
    B -->|持久 VM 沙箱| C["cua_run_code REPL<br/>单次本地批量执行"]
    C -->|本地 JSON Pipe| D["WinCuaDriver.exe<br/>.NET 9 MTA 常驻驱动"]
    D --> E["L0 Win32 原生直通<br/>WM_SETTEXT / BM_CLICK / LB_SETCURSEL"]
    D --> F["L1 UIA CacheRequest<br/>Pattern + 实时回读竞速"]
    D --> G["L2/L3 兜底<br/>PostMessage / SendInput 光标复原"]
    D --> H["PrintWindow 单窗裁剪"]
    D --> I["四重安全护栏<br/>授权 · 锁屏 · 互斥锁 · 人手让路"]
```

---

## ⚡ 30 秒一键安装

### 环境要求
- Windows 10 / 11 (x64)
- **Node.js 18+**（推荐 Node 20 / 22 / 24）
- **.NET 9 Desktop Runtime**（若已安装 .NET 6 / 8 / 10 SDK，安装脚本会自动编译适配；否则执行 `winget install Microsoft.DotNet.DesktopRuntime.9`）

### 方式一：下载 Release 一键安装（推荐）
1. 前往 [Releases](https://github.com/qiubite0/win-cua/releases/latest) 下载 `win-cua-v1.2.0.zip` 并解压；
2. 双击 **`一键安装.bat`**，回车即可自动安装到 **Antigravity（全局常驻）** 与 **Codex / GPT** 并完成握手自检。

### 方式二：源码克隆安装
```powershell
git clone https://github.com/qiubite0/win-cua.git
cd win-cua
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

### 手动接入其他 MCP 客户端（Claude Desktop / Cursor / Codex）

**JSON 格式（Claude Desktop / Cursor / Antigravity）：**
```json
{
  "mcpServers": {
    "win-cua": {
      "command": "node",
      "args": [
        "C:/Users/<你的用户名>/.gemini/config/plugins/win-cua/server/mcp-server.mjs"
      ]
    }
  }
}
```

**TOML 格式（OpenAI Codex `~/.codex/config.toml`）：**
```toml
[mcp_servers.win-cua]
command = 'C:\Program Files\nodejs\node.exe'
args = ['C:\Users\<你的用户名>\.gemini\config\plugins\win-cua\server\mcp-server.mjs']
startup_timeout_sec = 30.0
tool_timeout_sec = 150.0
```

---

## 💻 使用示例

### 暴露的 5 个精简 MCP 工具
- `cua_run_code` — 在持久 REPL 沙箱中执行本地 `async` JS 批处理脚本
- `cua_get_api_reference` — 按需返回完整 `cua` API 参考文档
- `cua_status` — 查看常驻驱动 PID、线程模式、锁屏/并发/人手让路状态与权限策略
- `cua_authorize` — 动态授予或撤销指定进程的写操作权限（`session` / `persistent`）
- `cua_reset` — 重置 REPL 持久 `state`、清空控件树缓存并解除人手暂停标记

### 一次本地批量脚本完成整套操作
```js
// 一次 cua_run_code 调用：找窗 -> 读树 -> 填表 -> 勾选 -> 选列表 -> 提交 -> 等结果 -> 单窗截图
const win = await cua.findWindow({ titleContains: "报销单" });
await win.tree({ interactiveOnly: true });

await win.setValue({ automationId: "ProjectName" }, "苏州配电深化项目");
await win.setValue({ automationId: "AmountBox" }, "¥128,500");
await win.toggle({ nameContains: "加急" });
await win.select({ role: "ListItem", name: "电气组" });
await win.click({ role: "Button", nameContains: "提交" });

const status = await win.waitFor({ automationId: "StatusOut", nameContains: "已保存" }, 3000);
const shot = await win.screenshot({ attach: true }); // 仅截目标窗口并回传模型

return { verified: status.name, screenshot: `${shot.width}x${shot.height}` };
```

---

## 🛡️ 权限、视觉 HUD 与远程策略 (`state/policy.json`)

```json
{
  "requireAuthForWrite": false,
  "allowPhysicalFallback": true,
  "stopOnLockScreen": false,
  "humanYieldMode": "soft_pause",
  "humanResumeIdleMs": 2500,
  "humanPauseMaxWaitMs": 60000,
  "overlayEnabled": true,
  "allowedProcesses": [],
  "blockedProcesses": []
}
```

- **最大权限 + 远程友好（默认）**：`requireAuthForWrite: false`、`stopOnLockScreen: false`、`blockedProcesses: []`，锁屏/远程桌面断开不停手，全应用无障碍直通。
- **人手介入模式 (`humanYieldMode`)**：
  - `"soft_pause"`（默认）：碰目标窗柔和暂停并弹出琥珀色提示条，离开 2.5s 自动继续，也可点「继续 / 停止」按钮；
  - `"off"`：全速挂机不暂停；
  - `"hard_stop"`：严格模式，碰窗立即中止报错。
- **视觉发光留痕 (`overlayEnabled`)**：默认 `true`，随时可通过 `await cua.setPolicy({ overlayEnabled: false })` 静默关闭。

---

## 📄 License

本项目采用 [MIT License](LICENSE) 开源，欢迎 Star、Issue 与 PR。

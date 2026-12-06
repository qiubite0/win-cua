export const CUA_API_REFERENCE = `# WinCUA v3.0.0 API Reference — Event-Driven UIA 3.0 & Zero-LLM AutoPilot Desktop Bus

\`cua_run_code\` executes async JavaScript against the shared **WinCuaDaemon_v2** (Named Pipe \`\\\\.\\pipe\\WinCuaDaemon_v2\` + loopback HTTP \`127.0.0.1:17892\`). Multiple agents (Antigravity, Claude Code, Codex, Cursor, \`wincua\` CLI) connect simultaneously and queue smoothly in FIFO order.

## Core Pillars (v3.0 Breakthroughs)
1. **Kernel \`SetWinEventHook\` Push Bus & O(1) \`GetLastActivePopup\`**: Zero-polling popup wake (<1ms), automatic offscreen/cloaked ghost window filtering (immune to Revit \`(10000,10000)\` ghost windows).
2. **Zero-LLM-Roundtrip Dialog AutoPilot (\`cua.autopilot.*\`)**: Daemon-local rule engine dismisses known non-destructive popups in **<5ms** with **0 LLM calls**, full audit log, and zero cursor/focus theft.
3. **Dual-Engine Native COM UIA 3.0 (\`CUIAutomation8\`) + Zero-UIA Win32 Bypass**:
   - \`#32770\` / MFC / WinForms dialogs: pure Win32 \`EnumChildWindows\` (<1ms) + non-blocking \`PostMessage(WM_COMMAND, BN_CLICKED)\` (<0.1ms).
   - Revit \`TaskDialog (DirectUIHWND)\` / WPF dialogs: single-packet UIA 3.0 \`FindAllBuildCache\` (~10-20ms).
   - Giant windows (Revit/CAD): depth/budget-bounded UIA 3.0 BFS with hard COM timeouts (250ms/800ms).
4. **Single-Call Aggregated State + Incremental Diff (\`win.state({ diffOnly })\`)**: Window info + active dialogs + interactive tree (+ optional screenshot) in 1 RPC.
5. **Ultimate Mode (Default)**: \`humanYieldMode = "ultimate"\` — user mouse/keyboard NEVER interrupts execution until clicking red HUD **「⏹ 终止」** or \`Ctrl+Alt+Pause\`.

## \`cua\` Top-Level Methods
- \`await cua.status()\` / \`await cua.monitors()\` / \`await cua.listApps()\` / \`await cua.listWindows(filter?)\` / \`await cua.findWindow(filter)\` / \`cua.getWindow(hwnd)\`
- **Dialog AutoPilot**:
  - \`await cua.autopilot.arm(rules, { replace?, sweepExisting=true, ttlMs=300000 })\` — rule: \`{ id?, process?, titleRegex?, bodyRegex?, buttonRegex?, action: "clickButton"|"close"|"keys", keys?, maxHits=50, ttlMs? }\`
  - \`await cua.autopilot.disarm(ruleId?)\` / \`await cua.autopilot.status()\` / \`await cua.autopilot.history(clear?)\`
- \`await cua.setMode("ultimate" | "soft_pause" | "off" | "hard_stop", persist = true)\` / \`await cua.setPolicy({...})\` / \`await cua.emergencyStop(reason?)\`
- \`await cua.process.launch(exe, args?, opts?)\` / \`launchOrFocus(...)\` / \`list(filter?)\` / \`kill(pidOrName)\`
- \`await cua.clipboard.getText()\` / \`setText(text)\` / \`setFiles(paths)\`
- \`await cua.snapshotWindows()\` / \`await cua.waitNewWindow(opts?)\` / \`await cua.authorize(proc, scope?, allow?)\`
- \`await cua.reloadDriver()\` / \`cua.done()\` / \`await cua.progress(text, ratio?, hwnd?)\` / \`await cua.sleep(ms)\` / \`cua.attachImage(pathOrB64)\`

## \`WinHandle\` Methods
- **Fast Observe**: \`state({ maxDepth=6, maxNodes=250, interactiveOnly=true, budgetMs=1500, includeDialogs=true, includeScreenshot=false, diffOnly=false })\`, \`inspectDialog({ useCache=true })\`, \`info()\`, \`tree({ maxDepth=6, maxNodes=300, interactiveOnly=false, budgetMs=1800 })\`, \`find(query)\`, \`findOne(query)\`, \`waitFor(query, timeoutMs?)\`, \`dialogs()\`, \`waitDialog(timeoutMs?)\`, \`resolveActive()\`
- **Fast Act**: \`clickDialogButton(buttonRegex?, { fallbackFirst=false })\`, \`click\`, \`rightClick\`, \`doubleClick\`, \`contextMenu\`, \`toggle\`, \`select\`, \`expand\`, \`collapse\`, \`setRange\`, \`setValue\`, \`type\`, \`pasteText\`, \`pasteFiles\`, \`drag\`, \`keys\`, \`scroll\`, \`clickAndFollow\`
- **Window & Multi-Monitor**: \`windowAction("minimize"|"maximize"|"restore"|"focus"|"close")\`, \`move(x, y, w, h)\`, \`moveToMonitor(index, snap)\`
- **Vision**: \`screenshot({ attach?, annotate? })\`, \`ocr(opts?)\`, \`findText(query)\`, \`clickText(query)\`, \`findImage(tplPng)\`, \`clickImage(tplPng)\`, \`waitVisualStable()\`, \`waitVisualChange()\`

## Zero-Mouse COM Lane (\`cua.com.*\`)
- \`cua.com.excel\` / \`cua.com.cad\` / \`cua.com.word\`

## 8 Built-In Desktop App Adapters (\`cua.apps.*\`)
1. **\`cua.apps.fileDialog\`**: \`selectFile(path)\` / \`saveAs(path)\`
2. **\`cua.apps.cad\`**: AutoCAD / GstarCAD / ZWCAD (\`info\`, \`sendCommand\`, \`runCommands\`, \`readHistory\`, \`openDwg\`, \`saveAs\`)
3. **\`cua.apps.revit\`**: Revit 2018-2026 (\`armSafeAutoDismiss(opts?)\`, \`disarmAutoDismiss()\`, \`autoDismissHistory()\`, \`inspectDialog()\`, \`dismissWarning()\`, \`dismissAllWarnings()\`, \`getDialogs\`, \`openFile\`, \`clickRibbonTab\`)
4. **\`cua.apps.wechat\`**: WeChat & WeCom (\`searchChat\`, \`readMessages\`, \`sendText(..., { confirm: true })\`, \`sendFile(..., { confirm: true })\`)
5. **\`cua.apps.excel\`** / 6. **\`cua.apps.explorer\`** / 7. **\`cua.apps.browser\`** / 8. **\`cua.apps.word\`**
`;

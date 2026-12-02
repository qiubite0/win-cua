export const CUA_API_REFERENCE = `# WinCUA v2.0.0 API Reference — Ultimate Multi-Agent Desktop Bus

\`cua_run_code\` executes async JavaScript against the shared **WinCuaDaemon_v2** (Named Pipe \`\\\\.\\pipe\\WinCuaDaemon_v2\` + loopback HTTP \`127.0.0.1:17892\`). Multiple agents (Antigravity, Claude Code, Codex, Cursor, \`wincua\` CLI) connect simultaneously and queue smoothly in FIFO order.

## Core Pillars
1. **Ultimate Mode (Default)**: \`humanYieldMode = "ultimate"\` — user mouse/keyboard NEVER interrupts or slows down CUA execution. ONLY clicking the prominent red **「⏹ 终止」** button on the bottom Aurora Island, Tray stop, or \`Ctrl+Alt+Pause\` stops execution & clears queued agents.
2. **Zero-Mouse Lanes First**:
   - **COM Direct (\`cua.com.*\`)**: Excel / AutoCAD / Word / WPS with zero UI clicks & zero cursor motion.
   - **Native UIA Patterns & Win32 Messages**: \`toggle\`, \`select\`, \`expand\`, \`collapse\`, \`setRange\`, \`setValue\`, \`pasteText\`, \`pasteFiles\`, \`drag\`.
   - **Dual-Monitor Isolation**: \`await win.moveToMonitor(1, "center")\` puts AI windows onto your secondary screen while leaving your primary screen untouched.
3. **4-Layer Visual Targeting**: UIA Control Tree → 2x Offline Windows Chinese+English OCR (\`win.ocr/findText/clickText\`) → Pure C# Template Image Matching (\`win.findImage/clickImage\`) → Frame Stability (\`win.waitVisualStable/waitVisualChange\`).

## \`cua\` Top-Level Methods
- \`await cua.status()\` / \`await cua.monitors()\` / \`await cua.listApps()\` / \`await cua.listWindows(filter?)\` / \`await cua.findWindow(filter)\` / \`cua.getWindow(hwnd)\`
- \`await cua.setMode("ultimate" | "soft_pause" | "off" | "hard_stop", persist = true)\` / \`await cua.setPolicy({...})\`
- \`await cua.emergencyStop(reason?)\` -> immediately stops active batch and cancels all queued agents
- \`await cua.process.launch(exe, args?, { waitWindowMs?, stripElectron=true })\`
- \`await cua.process.launchOrFocus(filter, exe, args?, opts?)\` / \`await cua.process.list(filter?)\` / \`await cua.process.kill(pidOrName)\`
- \`await cua.clipboard.getText()\` / \`setText(text)\` / \`setFiles(paths)\` (native Win32 OpenClipboard + OleFlushClipboard, zero clobber)
- \`await cua.snapshotWindows()\` / \`await cua.waitNewWindow(opts?)\` / \`await cua.authorize(proc, scope?, allow?)\`
- \`await cua.reloadDriver()\` / \`cua.done()\` / \`await cua.progress(text, ratio?, hwnd?)\` / \`await cua.sleep(ms)\` / \`cua.attachImage(pathOrB64)\`

## \`WinHandle\` Methods
- **Inspect**: \`info()\`, \`tree(opts?)\`, \`find(query)\`, \`findOne(query)\`, \`waitFor(query, timeoutMs?)\`, \`dialogs()\`, \`waitDialog()\`, \`resolveActive()\`
- **Act**: \`click\`, \`rightClick\`, \`doubleClick\`, \`contextMenu(target, itemName)\`, \`toggle(node, desiredBool?)\`, \`select\`, \`expand\`, \`collapse\`, \`setRange(node, val)\`, \`setValue\`, \`type\`, \`pasteText\`, \`pasteFiles\`, \`drag(from, to)\`, \`keys\`, \`scroll\`, \`clickAndFollow\`
- **Window & Multi-Monitor**: \`windowAction("minimize"|"maximize"|"restore"|"focus"|"close")\`, \`move(x, y, w, h)\`, \`moveToMonitor(index, "center"|"left"|"right"|"maximize"|"keep")\`
- **Vision**: \`screenshot({ attach?, annotate?, x?, y?, width?, height? })\`, \`ocr(opts?)\`, \`findText(query)\`, \`clickText(query)\`, \`findImage(tplPng, { threshold=0.86 })\`, \`clickImage(tplPng)\`, \`waitVisualStable({ quietMs=600 })\`, \`waitVisualChange()\`

## Zero-Mouse COM Lane (\`cua.com.*\`)
- \`cua.com.excel\`: \`info()\`, \`readRange(range, sheet?)\`, \`writeRange(startCell, rows2D, sheet?)\`, \`exportPdf(path)\`
- \`cua.com.cad\`: \`info()\`, \`sendCommand(cmd)\`, \`save(outPath?)\`
- \`cua.com.word\`: \`info()\`, \`readText(maxChars?)\`, \`appendText(text)\`, \`exportPdf(path)\`

## 8 Built-In Desktop App Adapters (\`cua.apps.*\`)
1. **\`cua.apps.fileDialog\`**: \`selectFile(path)\` / \`saveAs(path)\` (universal Windows \`#32770\`)
2. **\`cua.apps.cad\`**: AutoCAD / GstarCAD / ZWCAD (COM first + UI fallback: \`info\`, \`sendCommand\`, \`runCommands\`, \`readHistory\`, \`openDwg\`, \`saveAs\`)
3. **\`cua.apps.revit\`**: Revit 2018-2024 external dialogs & Ribbon (\`getDialogs\`, \`dismissWarning\`, \`openFile\`, \`clickRibbonTab\`)
4. **\`cua.apps.wechat\`**: WeChat 3.x/4.x & WeCom (\`searchChat\`, \`readMessages\`, \`sendText(..., { confirm: true })\`, \`sendFile(..., { confirm: true })\` — **strict \`confirm: true\` anti-misdelivery guard**)
5. **\`cua.apps.excel\`**: Excel / WPS Spreadsheets (COM first + UI fallback: \`info\`, \`gotoCell\`, \`writeRange\`, \`readRange\`, \`exportPdf\`, \`saveAs\`)
6. **\`cua.apps.explorer\`**: Windows File Explorer (\`navigate\`, \`getCurrentPath\`, \`newFolder\`)
7. **\`cua.apps.browser\`**: Logged-in desktop Edge / Chrome (\`navigate\`, \`newTab\`, \`closeTab\`, \`nextTab\`, \`prevTab\`, \`refresh\`, \`ocrPage\`, \`saveDialog\`)
8. **\`cua.apps.word\`**: Word / WPS Writer (\`info\`, \`readText\`, \`appendText\`, \`exportPdf\`, \`saveAs\`)
`;

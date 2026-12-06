export const CUA_API_REFERENCE = `# WinCUA v4.0.0 API Reference — OS-Native Autonomous Desktop Kernel

\`cua_run_code\` executes async JavaScript against the shared **WinCuaDaemon_v2** (Named Pipe + Loopback HTTP \`127.0.0.1:17892\` + Live Studio \`/studio\` + MJPEG GPU \`/stream\`). Zero npm / zero NuGet dependencies.

## 8 Core Pillars (v4.0)
1. **Native WGC + D3D11 GPU 60-120 FPS Zero-Occlusion Capture**: Per-HWND DWM GPU surface capture (works even when 100% covered or in Ghost Mode!), zero-disk in-memory \`waitVisualStable\` / \`waitVisualChange\` / \`findImage\`, fast JPEG screenshots, plus \`cua.captureMonitor(idx)\`.
2. **Zero-VM Single-Screen Ghost Mode (\`win.enterGhostMode()\`)**: Makes target window invisible (\`alpha=1\`) & click-through while WGC GPU + UIA3/Win32 keep controlling it; auto-restored on exit or panic stop.
3. **Kernel \`SetWinEventHook\` Push + Zero-LLM \`DialogAutoPilot\`**: \`0-16ms\` local popup dismissal with audit log + 4 presets (\`revitSafe\`, \`installerNext\`, \`officeSafe\`, \`browserNoise\`).
4. **Control-Level \`DangerGuard\`**: Blocks destructive buttons (permanent delete, format, payment, shutdown) in \`<0.05ms\` unless \`{ force: true }\` is passed.
5. **Four-Mode Self-Healing Actions (\`win.smartClick\` / \`win.smartFill\`)**: UIA3 → Chromium/Electron \`WM_GETOBJECT\` wake → 2x OCR → post-click WGC GPU visual verify + auto physical upgrade.
6. **Desktop Event Triggers (\`cua.triggers\`)**: Window, native clipboard (\`AddClipboardFormatListener\`), and WGC visual region reactive watchers.
7. **0-Token Deterministic Macros (\`cua.macro\`) + Element Picker (\`cua.elementAtPoint\` / \`wincua pick\`)**: Save validated workflows with \`{{var}}\` variables and replay with 0 LLM tokens.
8. **Built-in Live Studio (\`wincua studio\` / \`cua.studioUrl()\`)**: Real-time WGC MJPEG stream, click-to-pick selectors, Ghost restore, and live AutoPilot audit view.

## \`cua\` Top-Level API
- **Global Observe**: \`desktopDigest()\`, \`status()\`, \`monitors()\`, \`listApps()\`, \`listWindows(filter?)\`, \`findWindow(filter)\`, \`getWindow(hwnd)\`, \`elementAtPoint(x?, y?)\`, \`captureMonitor(index, { format="jpeg", attach? })\`, \`studioUrl()\`
- **AutoPilot & Triggers**:
  - \`cua.autopilot.arm(rules, opts?)\` / \`armPreset("revitSafe"|"installerNext"|"officeSafe"|"browserNoise")\` / \`disarm(id?)\` / \`status()\` / \`history(clear?)\`
  - \`cua.triggers.add({ kind: "window"|"clipboard"|"visual", ... })\` / \`remove(id?)\` / \`list()\` / \`events(clear?)\`
- **Macros & Workspace**:
  - \`cua.macro.save(name, steps, meta?)\` / \`list()\` / \`get(name)\` / \`delete(name)\` / \`run(name, vars?)\`
  - \`cua.workspace.restoreAllGhostWindows()\`
- **Policy / Process / Clipboard**: \`setMode(...)\`, \`setPolicy({ dangerGuardEnabled?, ... })\`, \`emergencyStop()\`, \`process.launch(exe, args?, { enableAccessibility? })\`, \`process.launchOrFocus(...)\`, \`clipboard.{getText,setText,setFiles}\`, \`reloadDriver()\`, \`done()\`

## \`WinHandle\` API
- **Observe**: \`state({ diffOnly?, includeDialogs?, includeScreenshot?, budgetMs? })\`, \`inspectDialog()\`, \`info()\`, \`tree(opts?)\`, \`find(q)\`, \`findOne(q)\`, \`waitFor(q)\`, \`dialogs()\`, \`waitDialog(ms?)\`, \`resolveActive()\`, \`wakeAccessibility()\`
- **Act & Self-Heal**: \`smartClick(intent, { expectChange=true, force=false })\`, \`smartFill(intent, val)\`, \`clickDialogButton(regex, { force? })\`, \`click(t, { force? })\`, \`toggle\`, \`select\`, \`expand\`, \`collapse\`, \`setRange\`, \`setValue\`, \`type\`, \`pasteText\`, \`pasteFiles\`, \`drag\`, \`keys\`, \`scroll\`, \`clickAndFollow\`
- **Ghost & Layout**: \`enterGhostMode({ alpha=1, clickThrough=true })\`, \`exitGhostMode()\`, \`windowAction(...)\`, \`move(...)\`, \`moveToMonitor(idx, snap)\`
- **GPU Vision**: \`screenshot({ format="png"|"jpeg", quality=82, useGpu=true, attach?, annotate? })\`, \`benchmarkCapture({ frames=30 })\`, \`waitVisualStable({ quietMs=500 })\`, \`waitVisualChange({ minDiff=0.012 })\`, \`ocr()\`, \`findText()\`, \`clickText()\`, \`findImage()\`, \`clickImage()\`

## COM Lane & 8 App Adapters
- \`cua.com.{excel, cad, word}\`
- \`cua.apps.{revit, fileDialog, cad, wechat, excel, word, explorer, browser}\`
`;
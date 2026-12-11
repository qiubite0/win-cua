export const CUA_API_REFERENCE = `# WinCUA v4.5.0 API Reference — OS-Native Autonomous Desktop Kernel

\`cua_run_code\` (standard/unrestricted) and \`cua_run_steps\` (all modes including immutable \`bounded\` manifests) execute against the shared **WinCuaDaemon_v2** (Named Pipe + Loopback HTTP \`127.0.0.1:17892\` with \`X-WinCua-Session\` leases + XSS-hardened Live Studio \`/studio\` + MJPEG GPU \`/stream\`). Zero npm / zero NuGet dependencies.

## Core Pillars (v4.5)
1. **Native WGC + D3D11 GPU 60-120 FPS Zero-Occlusion Capture**: Per-HWND DWM GPU surface capture (works even when 100% covered or in Ghost Mode!), zero-disk in-memory \`waitVisualStable\` / \`waitVisualChange\` / \`findImage\`, auto-pruned capture quota, plus \`cua.captureMonitor(idx)\`.
2. **Zero-VM Single-Screen Ghost Mode + Capture-Excluded Virtual Cursor**: \`win.enterGhostMode()\` makes target windows invisible (\`alpha=1\`) & click-through; independent \`<45 KB\` synthetic virtual cursor + Aurora HUD use \`WDA_EXCLUDEFROMCAPTURE\` so screenshots/OCR stay 100% clean.
3. **Immutable Bounded Capability Manifests + JSONL Audit**: Start with \`wincua serve --permission-mode bounded --manifest <json|yaml> --approve-manifest\` to enforce startup-locked tool/app/desktop/file ceilings, \`expires_after\`/\`idle_timeout\`, and \`state/audit.jsonl\`. Automatically locks out \`node:vm\` (\`cua_run_code\`) in favor of declarative \`cua_run_steps\`.
4. **Kernel \`SetWinEventHook\` Push + Zero-LLM \`DialogAutoPilot\`**: \`0-16ms\` local popup dismissal with audit log + 4 presets (\`revitSafe\`, \`installerNext\`, \`officeSafe\`, \`browserNoise\`).
5. **Control + Coordinate + AutoPilot \`DangerGuard\`**: Blocks destructive buttons (permanent delete, format, payment, shutdown) across UIA nodes, coordinate clicks, and AutoPilot actions.
6. **Zero-Dependency Python & TypeScript SDKs + \`wincua doctor/call/gc\`**: \`sdk/python/wincua\` (\`WinCuaClient\` / \`AsyncWinCuaClient\`) and \`sdk/ts\` (\`@wincua/sdk\`) with HTTP session leases, watchdog recovery, and atomic \`runSteps()\`.
7. **Timeout-Safe Execution**: Per-batch \`batchToken\` + \`AsyncLocalStorage\` abort immediately rejects orphaned async calls after \`BATCH_TIMEOUT\`.
8. **XSS-Hardened Live Studio (\`wincua studio\` / \`cua.studioUrl()\`)**: One-time 30s ticket auth → \`HttpOnly; SameSite=Strict\` session cookie, zero raw Bearer tokens in URLs or \`daemon.json\`.

## \`cua\` Top-Level API
- **Global Observe**: \`desktopDigest()\`, \`status()\`, \`doctor()\`, \`monitors()\`, \`listApps()\`, \`listWindows(filter?)\`, \`findWindow(filter)\`, \`getWindow(hwnd)\`, \`elementAtPoint(x?, y?)\`, \`captureMonitor(index, { format="jpeg", attach? })\`, \`studioUrl()\`
- **Declarative Batch**: \`runSteps(steps, { targetHwnd?, stopOnError?, final? })\`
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

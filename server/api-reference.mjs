export const CUA_API_REFERENCE = `# WinCUA v5.0.0 API Reference — OS-Native Closed-Loop Autonomous Desktop Kernel

\`cua_run_code\` (standard/unrestricted) and \`cua_run_steps\` (all modes including immutable \`bounded\` manifests) execute against the shared **WinCuaDaemon_v2** (Named Pipe + Loopback HTTP \`127.0.0.1:17892\` with \`X-WinCua-Session\` leases + XSS-hardened Live Studio \`/studio\` + MJPEG GPU \`/stream\`). Zero npm / zero NuGet dependencies.

## Core Pillars (v5.0 Breakthrough)
1. **Causal Action Loop + Self-Learning \`RouteOracle\`**: 3-channel in-kernel causal verification (\`32×32\` GPU global+local luma diff + \`SetWinEventHook\` + UIA state) with automatic in-place escalation across L0 \`WM_COMMAND\` → L1 \`UIA3\` → L1.5 \`LegacyIAccessible.DoDefaultAction()\` → L2 recursive leaf-HWND full mouse chain. Remembers per-\`(process, windowClass, role)\` winning channels in \`state/route-oracle.json\`.
2. **Persistent Shadow UI Graph (\`<2ms\` Zero-Dirty Hit) + 3-Tier Deterministic Rebind**: Reuses \`SetWinEventHook\` dirty generations + GPU \`32×32\` clean validation for sub-millisecond hot hits. Emits \`observationId\`, opaque \`targetHandle\`, \`untrusted: true\`, and enforces fail-closed \`STALE_OBSERVATION\` / \`AMBIGUOUS_TARGET\` + 4-level ancestor-fingerprint rebinding.
3. **GPU Dirty-ROI Delta Vision**: \`win.screenshot({ roiDiff: true })\` computes exact changed bounding box in \`<0.3ms\` in RAM and transmits native-res changed crop + coordinate map, reducing visual tokens by 70–90%.
4. **0-Token Auto-Distilled Semantic Recipes (\`cua.recipe\`)**: Automatically records coordinate-free, ID-free semantic workflows (with \`{{var}}\` slots) and replays them natively in C# in \`<200ms\` with 0 LLM tokens, yielding exact surgical fallback context (failed step + ROI crop) only on unrecoverable drift.
5. **WGC 12 FPS Native Non-Activating PiP Mirror + Trapezoidal Physics Cursor**: \`cua.pip.show(hwnd)\` / \`wincua pip <hwnd>\` opens a frameless TopMost \`WS_EX_NOACTIVATE\` + \`WDA_EXCLUDEFROMCAPTURE\` floating preview driven directly from GPU RAM (even mirrors Ghost Mode invisible windows; double-click 1×/2×/3×, close \`×\` 5s cooldown).
6. **Root \`[secure]\` Password Redaction + Host-Owned Policies**: \`UIA_IsPasswordPropertyId\` / \`ES_PASSWORD\` fields are redacted to \`[secure]\` at the driver root (never leaked to LLM, HUD, logs, or recipes). Host owns \`focusPolicy\`, \`keyboardPolicy\`, \`pointerInputPolicy\`.
7. **Native WGC + D3D11 63.5 FPS Zero-Occlusion + Ghost Mode + \`DialogAutoPilot\` + \`DangerGuard\`**: Full v4.5 foundation preserved with 0 npm / 0 NuGet dependencies.

## \`cua\` Top-Level API
- **Global Observe**: \`desktopDigest()\`, \`status()\`, \`doctor()\`, \`monitors()\`, \`listApps()\`, \`listWindows(filter?)\`, \`findWindow(filter)\`, \`getWindow(hwnd)\`, \`elementAtPoint(x?, y?)\`, \`captureMonitor(index, { format="jpeg", attach? })\`, \`studioUrl()\`
- **v5.0 Closed-Loop / PiP / Oracle / Recipes**:
  - \`cua.pip.show(hwnd, { title?, zoom=1 })\` / \`hide()\` / \`status()\`
  - \`cua.oracle.status()\` / \`reset()\`
  - \`cua.recipe.startRecording(id, desc?, proc?)\` / \`stopRecording(save=true)\` / \`save(id, steps, opts?)\` / \`list()\` / \`get(id)\` / \`delete(id)\` / \`run(id, vars?, opts?)\`
- **Declarative Batch**: \`runSteps(steps, { targetHwnd?, stopOnError?, final? })\`
- **AutoPilot & Triggers**: \`cua.autopilot.{arm, armPreset, disarm, status, history}\`, \`cua.triggers.{add, remove, list, events}\`
- **Macros & Workspace**: \`cua.macro.{save, list, get, delete, run}\`, \`cua.workspace.restoreAllGhostWindows()\`
- **Policy / Process / Clipboard**: \`setMode(...)\`, \`setPolicy({ dangerGuardEnabled?, focusPolicy?, keyboardPolicy?, pointerInputPolicy?, ... })\`, \`emergencyStop()\`, \`process.{launch, launchOrFocus}\`, \`clipboard.{getText, setText, setFiles}\`, \`reloadDriver()\`, \`done()\`

## \`WinHandle\` API
- **Observe**: \`state({ diffOnly?, forceRefresh?, roiDiff?, includeDialogs?, includeScreenshot?, budgetMs? })\`, \`inspectDialog()\`, \`info()\`, \`tree(opts?)\`, \`find(q)\`, \`findOne(q)\`, \`waitFor(q)\`, \`dialogs()\`, \`waitDialog(ms?)\`, \`resolveActive()\`, \`wakeAccessibility()\`
- **Single-RPC Closed-Loop Act**: \`act({ op="click"|"set_value"|"type"|"send_keys", role?, name?, automationId?, text?, verifyEffect=true, selfHeal=true, settleMs=80, returnDiff=true })\`
- **Act & Self-Heal**: \`click(t, { targetHandle?, observationId?, allowRebind=true, verifyEffect?, selfHeal?, settleMs?, returnDiff?, force? })\`, \`setValue(n, text, opts?)\`, \`type(n, text, opts?)\`, \`smartClick\`, \`smartFill\`, \`clickDialogButton\`, \`toggle\`, \`select\`, \`expand\`, \`collapse\`, \`setRange\`, \`pasteText\`, \`pasteFiles\`, \`drag\`, \`keys\`, \`scroll\`
- **Ghost & GPU Vision**: \`enterGhostMode\`, \`exitGhostMode\`, \`screenshot({ format="png"|"jpeg", quality=82, useGpu=true, roiDiff=false, attach?, annotate? })\`, \`benchmarkCapture\`, \`waitVisualStable\`, \`waitVisualChange\`, \`ocr\`, \`findText\`, \`clickText\`, \`findImage\`, \`clickImage\`

## COM Lane & 8 App Adapters
- \`cua.com.{excel, cad, word}\`
- \`cua.apps.{revit, fileDialog, cad, wechat, excel, word, explorer, browser}\`
`;

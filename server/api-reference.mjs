export const CUA_API_REFERENCE = `# win-cua API Reference (Windows Native UIA + Background Batch REPL)

\`cua_run_code\` executes an async JavaScript snippet inside a persistent local VM sandbox with a pre-bound \`cua\` object and persistent \`state\` bag. Write multi-step workflows in ONE \`cua_run_code\` call so inspect -> act -> wait -> verify runs locally in milliseconds instead of round-tripping full-screen screenshots.

## Core Principles
1. **Native Control Tree First**: Call \`await win.tree()\` to get numbered UIA nodes (\`#1\`, \`#2\`, ...). Target controls by node ID, not guessed screen coordinates.
2. **Never Hijack Mouse**: \`click\`, \`setValue\`, \`type\`, \`keys\`, \`scroll\` use UIA Patterns first and Win32 window messages second — physical cursor never moves and user keeps working in other windows.
3. **Window-Only Crop**: For canvas/game/custom-drawn UIs, call \`await win.screenshot({ attach: true })\` — captures ONLY that window via \`PrintWindow\`, never the full desktop.
4. **Safety Guards**: Write ops check (a) process authorization (\`cua_authorize\`), (b) Windows lock-screen (\`LOCKED_SCREEN\`), (c) single-task concurrency lock (\`BUSY_CONCURRENT\`), and (d) human-touch yield (\`HUMAN_INTERVENTION\` if the user moves mouse into or types in the target window).

## Global Objects in \`cua_run_code\`
- \`cua\`: Desktop automation API
- \`state\`: Plain JS object persisted across \`cua_run_code\` calls until \`cua_reset\`
- \`console.log(...args)\`: Captured and returned in tool output

## \`cua\` Methods
- \`await cua.listApps()\` -> \`Array<{ processName, writeAuthorized, windowCount, windows }>\`
- \`await cua.listWindows(filter?)\` -> \`Array<{ hwnd, pid, processName, title, className, isForeground, isMinimized, writeAuthorized, rect }>\`
  - \`filter\`: string (matches process or title) OR \`{ process?, titleContains?, includeMinimized? }\`
- \`cua.getWindow(hwnd)\` -> \`WinHandle\`
- \`await cua.findWindow(filter)\` -> \`WinHandle\` (first matching window, throws if none)
- \`await cua.authorize(processName, scope = "session", allow = true)\` -> \`scope\`: \`"session"\` | \`"persistent"\`
- \`await cua.setPolicy({ requireAuthForWrite?, allowPhysicalFallback?, stopOnLockScreen?, humanYieldMode?, humanResumeIdleMs?, standbyAfterBatchMs?, overlayEnabled?, persist? })\` -> live-update permission, HUD overlay, standby glow, lock-screen, and soft-pause policy
- \`await cua.snapshotWindows()\` / \`await cua.waitNewWindow({ process?, ownerHwnd?, timeoutMs? })\` -> capture visible window baseline and wait for any newly spawned app/popup window
- \`cua.done()\` -> mark this batch as the final step of the workflow so the aurora HUD fades out cleanly immediately instead of entering 4.5s standby
- \`await cua.status()\` -> driver PID, apartment state, lock state, human-yield state, allowed/blocked lists
- \`await cua.sleep(ms)\` -> pause inside local batch script
- \`cua.attachImage(pathOrBase64)\` -> attach a PNG image to the MCP tool result

## \`WinHandle\` Methods (\`const win = await cua.findWindow(...)\`)
*(All \`node\` parameters accept a numeric ID \`14\`, \`"#14"\`, a node object, OR a direct query selector like \`{ role: "Button", nameContains: "保存" }\`!)*
- \`await win.info()\` -> live window metadata & bounds
- \`await win.tree(opts?)\` -> \`{ hwnd, title, processName, nodeCount, truncated, subtreeCached, textTree, nodes }\`
  - \`opts\`: \`{ maxDepth = 8, maxNodes = 400, interactiveOnly = false }\`
- \`await win.find(query)\` -> \`Array<Node>\` matching \`{ role?, name?, nameContains?, automationId?, valueContains?, refresh? }\`
- \`await win.findOne(query)\` -> first matching \`Node\` (throws \`NODE_NOT_FOUND\` if empty)
- \`await win.waitFor(query, timeoutMs = 5000, intervalMs = 60)\` -> fast native UIA lookup loop until a node matches
- \`await win.click(target, opts?)\` -> \`target\`: node ID / selector / \`{ x, y }\`; auto-routes UIA Pattern -> Win32 \`BM_CLICK\` -> \`PostMessage\` -> optional \`physical\`
- \`await win.setValue(node, text, opts?)\` -> silent write via UIA \`ValuePattern\` (with read-back verify by default) -> \`WM_SETTEXT\` -> \`SendInput\` fallback
- \`await win.type(node, text, opts?)\` -> \`{ clearFirst = false, mode = "auto" | "physical" }\`
- \`await win.getText(node)\` -> \`{ nodeId, source, text }\`
- \`await win.toggle(node)\` / \`await win.select(node)\` -> invoke toggle/selection pattern
- \`await win.keys(keySpec, node?)\` -> e.g. \`"Enter"\`, \`"Ctrl+S"\`, \`"Alt+F4"\`, \`"Tab"\` (auto \`SendInput\` with focus restore for modifier hotkeys)
- \`await win.scroll(direction, amount = 3, node?)\` -> \`direction\`: \`"up" | "down" | "left" | "right"\`
- \`await win.windowAction(action)\` -> \`"minimize" | "maximize" | "restore" | "focus" | "close"\`
- \`await win.screenshot(opts?)\` -> \`{ path, width, height, windowWidth, windowHeight, method, annotated, annotatedNodes, bytes }\`
  - \`opts\`: \`{ x?, y?, width?, height?, maxWidth = 1280, attach = false, annotate = false }\` (\`annotate: true\` draws numbered Set-of-Mark \`#id\` boxes onto the single-window image)
- \`await win.dialogs()\` / \`await win.waitDialog(timeoutMs = 5000)\` -> detect & auto-attach to modal/owned/newly-spawned popup dialogs and return a \`WinHandle\`
- \`await win.clickAndFollow(target, { waitMs = 1800, scanTree = true })\` -> click a button and automatically detect/follow any popup or new window (moving the aurora glow and returning \`{ clicked, switched, activeWindow, popupInfo, tree }\`)
- \`await win.resolveActive()\` -> check if the window is modal-locked or replaced by a popup and return the currently active \`WinHandle\`
- \`await win.progress(text, ratio?)\` / \`await cua.progress(text, ratio?)\` -> update the bottom-docked Aurora Island text and optional \`0.0..1.0\` rainbow progress line

## Example: One-Shot Local Batch Script
\`\`\`js
const win = await cua.findWindow({ process: "notepad" });
const tree = await win.tree({ interactiveOnly: true });
const edit = (await win.find({ role: "Document" }))[0] || (await win.find({ role: "Edit" }))[0];
await win.setValue(edit.id, "报销金额: ¥1,280");
const readBack = await win.getText(edit.id);
return { hwnd: win.hwnd, nodeId: edit.id, text: readBack.text };
\`\`\`
`;

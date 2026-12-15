export const CUA_API_REFERENCE = `# WinCUA v6.0.0 OmniStream API Reference — Unrestricted Real-Time Windows OS Kernel

All operations execute inside \`cua_run_code\` against global \`cua\` and persistent \`state\`.
Zero npm / Zero NuGet dependencies. Unrestricted by default (DangerGuard OFF, Focus/Keyboard/Pointer open, 600s batch timeout, Double-Esc <800ms atomic abort).

## 10 Core Pillars (v6.0 OmniStream)
1. **Always-Warm \`cua.stream\` (<1ms Hot Frame) + WebSocket \`/live\` & SSE \`/stream/events\`**: WGC/RAM ring-buffer with change-only delta keyframes & auto-idle 0% CPU.
2. **Native \`cua.audio\` (16kHz PCM + RMS VAD) + \`cua.live.run(goal, { voice })\`**: Pure \`winmm.dll\` microphone capture + Windows-native Skydive multimodal live pilot (0 static-frame quota burn).
3. **In-Process Zero-Disk RAM WinRT OCR (\`win.ocr\` / \`win.clickText\` / \`win.waitText\`) + \`act\` Tier-4**: ~32–46ms pure RAM OCR (0 PowerShell, 0 disk PNG) for WeChat 4.0 Qt, AutoCAD, Canvas, RDP.
4. **HyperExecutor \`cua.burst\` + 4-Tier \`cua.setSpeed('demo'|'normal'|'fast'|'hyper')\` + \`cua.parallel\`**: Sub-millisecond zero-IPC burst (20 real clicks in 0.68ms) + concurrent multi-window execution.
5. **Continuous Physical Gestures**: \`win.hover\`, \`win.drag\`, \`win.dragPath\`, \`win.mouseDown/Up\`, \`cua.keyDown/Up\`, \`cua.holdKey\`, \`win.zoom\` + Per-Monitor DPI accuracy.
6. **Zero-Dep CDP Direct DOM Bridge (\`cua.cdp.*\`)**: Native WebSocket \`<5ms\` DOM control for Edge, Chrome, Electron (VS Code/Cursor/Feishu/DingTalk), and WebView2.
7. **Semantic-Locked On-Screen Teaching (\`win.coach\` / \`cua.coach\`)**: Click-through \`circle\`/\`box\`/\`arrow\`/\`spotlight\` + step badges + custom colors + 30Hz HWND tracking + \`WDA_EXCLUDEFROMCAPTURE\` + \`win.coachWaitClick\`.
8. **Double-Esc (<800ms) Atomic Hard-Abort + \`cua.steer\` Live Mailbox**: Zero leaked in-flight actions; mid-flight \`redirect\`/\`pause\`/\`resume\`/\`skip\`/\`speed\`/\`abort\`.
9. **Visual SoM/Grid Hybrid (\`annotateMode: 'som'|'grid'|'hybrid'\`) + Ephemeral Zero-Disk (\`ephemeral: true\`) + \`cua.os\` File/Clipboard Reactor**.
10. **Full v5.0 Foundation**: Causal 3-channel self-healing \`win.act\` + \`cua.oracle\` + Shadow UI Graph (<1ms) + \`roiDiff\` (-92.2% pixels) + 0-Token \`cua.recipe\` + 12 FPS \`cua.pip\` + Ghost Mode + \`cua.com.*\` + Unrestricted \`cua.apps.*\`.

## Quick Reference
- **Discovery**: \`cua.desktopDigest()\`, \`cua.windows()\`, \`cua.findWindow({ process, titleContains })\`, \`cua.monitors()\`, \`cua.doctor()\`
- **State & Vision**: \`win.state({ diffOnly, forceRefresh })\`, \`win.screenshot({ format, roiDiff, annotateMode, ephemeral, attach })\`, \`win.ocr()\`, \`win.clickText(query)\`, \`win.waitText(query)\`
- **Actions & Gestures**: \`win.act({ op, role, name, automationId, text, verifyEffect, selfHeal, returnDiff })\`, \`win.click(...)\`, \`win.hover(...)\`, \`win.drag(x1,y1,x2,y2)\`, \`win.dragPath(points)\`, \`win.zoom(x,y,delta)\`, \`cua.holdKey(key, ms)\`
- **Speed, Burst & Parallel**: \`cua.setSpeed('demo'|'normal'|'fast'|'hyper')\`, \`win.burst(actions, { speed })\`, \`cua.parallel([{ hwnd, actions }, ...])\`
- **Realtime Stream & Live Pilot**: \`cua.stream.start(hwnd, { fps })\`, \`cua.stream.poll()\`, \`cua.audio.start()\`, \`cua.live.run(goal, { hwnd, voice })\`
- **Browser/WebView2 CDP**: \`cua.cdp.discover()\`, \`cua.cdp.launch({ port, url })\`, \`const page = await cua.cdp.attach({ port }); await page.click('#submit'); await page.fill('input', 'val');\`
- **On-Screen Coaching**: \`win.coach([{ role, name, shape: 'circle'|'box'|'arrow'|'spotlight', label, stepBadge, accentColor, bgColor, textColor }])\`, \`win.coachWaitClick(rect)\`, \`cua.coach.clear()\`
- **Live Steer & OS Reactor**: \`cua.steer.push('redirect'|'pause'|'resume'|'speed'|'abort', text)\`, \`cua.os.watchFile(dir, { filter })\`, \`cua.os.waitFile(dir, { filter })\`, \`cua.os.watchClipboard(true)\`
- **PiP, Ghost, Recipes, Oracle**: \`cua.pip.show(hwnd, { zoom })\`, \`win.enterGhostMode()\`, \`cua.recipe.startRecording(id)\`, \`cua.recipe.run(id, vars)\`, \`cua.oracle.status()\`
- **COM & Unrestricted Apps**: \`cua.com.excel / word / powerpoint / autocad / revit\`, \`cua.apps.wechat / browser / notepad / fileDialog / ...\`
- **Finish**: \`cua.done()\` or pass \`final: true\`
`;

export const CUA_API_REFERENCE = `# WinCUA v7.0.0 FlashCore API Reference — Real-Time Hybrid-RIL Windows OS Kernel

All operations execute inside \`cua_run_code\` (global \`cua\` + persistent \`state\`) or ultra-compact \`cua_run_ril\`.
Zero npm / Zero NuGet dependencies. Unrestricted by default (DangerGuard OFF, Focus/Keyboard/Pointer open, 600s batch timeout, Double-Esc <800ms atomic abort).

## v7.0 FlashCore 6 Real-Time Breakthroughs (CMU FlashCUA Paradigms + Windows OS Superpowers)
1. **Hybrid RIL (\`cua_run_ril\` / \`cua.ril\` / \`win.ril\`)**: Compresses 50–120 token JSON tool calls into 4–9 token commands while fusing pixels, SoM badges, UIA3 semantics, and 35ms RAM OCR:
   - \`«c!511,413»\` / \`«c2!511,413»\` / \`«rc!511,413»\` (0..1000 norm or pixel coords)
   - \`«c!#14»\` (SoM badge #14 click — zero coordinate drift)
   - \`«a!导出»\` / \`«a!Button:确定»\` (4-channel UIA/Shadow/Win32/OCR semantic click)
   - \`«o!确定»\` (direct 35ms zero-disk RAM WinRT OCR click)
   - \`«t!"hello"»\` / \`«t+!#5,"replace"»\` (stream-type text) | \`«k!Ctrl+S»\` | \`«d!100,200>480,200»\` | \`«s!-3»\` | \`«w!250»\` | \`«done!summary»\`
2. **Streaming Actions (\`cua.rilStream.open/push/close\` + SSE Live Pilot)**: Executes each RIL command as soon as \`»\` arrives and streams characters inside \`«t!"...»\` live token-by-token into the target window (0 leaked chars on Double-Esc abort).
3. **Multi-Tile Delta Atlas (\`win.deltaTiles\` / \`cua.tileDelta\`)**: 8-connected 32×32 chroma clustering (max K=4 disjoint clusters) packed into a single coordinate-labeled JPEG Atlas (or \`tiles\` list), with automatic \`>45%\` full-frame fallback — eliminates single-ROI degeneration on disjoint updates.
4. **2D Pipelined Overlapping Turns (\`cua.pipelinePrefetch\` / \`win.pipelineNextFrame\`)**: Immediately launches event-driven background capture + Multi-Tile Delta encoding after every action so the next turn consumes the hot delta frame in \`<1ms\`.
5. **Ahead-of-Time Context Compaction (\`server/context-compactor.mjs\`)**: Async background folding of older turns into single-line anchors + immutable System Prefix for Prompt/KV Cache hits and zero compaction stalls.
6. **Behavior Temporal Guard (\`win.temporalState\` + \`dedupWindowMs\`)**: Injects \`[t+142ms | last=... | uiΔ=0 | pxΔ=0.001 | settling=true]\` per frame + optional OS-lag duplicate-click dedup so ultra-fast agents never double-click slow OS animations.

## Full v6.0 OmniStream + v5.0 Foundation Retained (100% Backward Compatible)
- **Warm Video & Audio**: \`cua.stream.start/stop/poll/status\`, \`cua.audio.start/stop/poll/status\`, \`cua.live.run(goal, { provider: 'gemini'|'openai', format: 'ril'|'json', deltaMode: 'atlas'|'tiles'|'full', streaming: true })\`
- **Zero-Disk RAM WinRT OCR**: \`win.ocr()\`, \`win.clickText(query)\`, \`win.waitText(query)\` (~32–46ms)
- **HyperExecutor & Gestures**: \`cua.setSpeed('demo'|'normal'|'fast'|'hyper')\`, \`cua.burst\`, \`cua.parallel\`, \`win.hover\`, \`win.drag\`, \`win.dragPath\`, \`win.zoom\`, \`cua.holdKey\`
- **Browser/WebView2 CDP**: \`cua.cdp.discover()\`, \`cua.cdp.launch()\`, \`cua.cdp.attach()\` (<5ms DOM)
- **Coaching, Steer & OS Reactor**: \`win.coach\`, \`win.coachWaitClick\`, \`cua.steer.push\`, \`cua.os.watchFile/waitFile/watchClipboard\`
- **Shadow UI Graph, Recipes, PiP, Ghost, COM & 8 App Adapters**: \`win.state({ diffOnly })\`, \`win.act\`, \`cua.recipe\`, \`cua.pip\`, \`win.enterGhostMode\`, \`cua.com.*\`, \`cua.apps.*\`
- **Finish**: \`cua.done()\` or pass \`final: true\`
`;

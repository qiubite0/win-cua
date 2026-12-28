export const CUA_API_REFERENCE = `# WinCUA v8.0.0 HyperMind API Reference — Dual-Brain Self-Evolving Real-Time Windows OS Kernel

All operations execute inside \`cua_run_code\` (global \`cua\` + persistent \`state\`) or ultra-compact \`cua_run_ril\`.
Zero npm / Zero NuGet dependencies. Unrestricted by default (DangerGuard OFF, Focus/Keyboard/Pointer open, 600s batch timeout, Double-Esc <800ms atomic abort).

## v8.0 HyperMind 5 Breakthroughs (Anthropic Zoom + MiniSkydive Dual-Brain + Agent S4 + GUI-Actor + OSWorld 2.0 Guard)
1. **Lossless High-Res ZoomInspect (\`win.zoomInspect(x1,y1,x2,y2)\` / \`«z!x1,y1,x2,y2»\`)**: Crops directly from native-resolution WGC/RAM BGRA frames with 1–4× bicubic upscale & mapped window sub-grid — eliminates 2K/4K small-icon/tiny-text blur.
2. **System 1 / System 2 Dual-Brain Live Pilot (\`cua.live.run(goal, { dualBrain: true, system2: {...} })\`)**: System 1 executes compact SSE RIL at low latency while System 2 asynchronously plans, audits stalls, and steers via \`SteerMailbox\` without blocking execution.
3. **Bounded Cold Archive + On-Demand Recall (\`«recall!step»\`) + LoopGuard (\`win.loopStatus()\`) + Prompt Injection Shield (\`cua.sanitizeScreenText()\`)**: Recall any prior archived frame/UIA snapshot on demand; automatic 3-repeat stagnant-state circuit breaker; <1ms \`<untrusted_screen_data>\` sanitization with zero-width strip & RIL spoof neutralization.
4. **Self-Evolving Software Interfaces (\`cua.interfaces.learn / list / invoke / delete\` / \`win.invokeInterface\`)**: Agent-S4-style persistent per-process capability library (\`state/interfaces/<proc>.json\`) with \`{{var}}\` templates and auto-tracked success rate / latency.
5. **Pluggable Tier-5 Local Visual Grounder (\`cua.grounder.configure / status / ground\` / \`«g!IconDesc»\`)**: Optional zero-VRAM-when-idle HTTP bridge to local Ollama/vLLM running \`GUI-Actor-7B\` or \`UI-TARS-2-7B\` as Tier-5 fallback in \`win.act\` for pure-icon canvas controls.

## Full v7.0 FlashCore + v6.0 OmniStream + v5.0 Foundation Retained (100% Backward Compatible)
- **Hybrid RIL & Streaming**: \`cua_run_ril\`, \`win.ril\`, \`cua.rilStream.open/push/close\` (4–9 tok/step, -88.5% tokens, 3ms TTFA)
- **Multi-Tile Delta Atlas & 2D Prefetch**: \`win.deltaTiles({ mode: 'atlas'|'tiles'|'full' })\`, \`win.pipelineNextFrame()\`, \`win.temporalState()\`
- **Warm Video/Audio, RAM OCR, HyperExecutor, CDP, Coaching, Steer, Recipes, PiP, Ghost, COM & 8 App Adapters**.
- **Finish**: \`cua.done()\` or pass \`final: true\`
`;

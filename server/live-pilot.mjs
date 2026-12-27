import { execFileSync } from "node:child_process";
import { createContextCompactor } from "./context-compactor.mjs";
import { parseRil, estimateRilSavings } from "./ril-parser.mjs";

/**
 * WinCUA v7.0 FlashCore Real-Time Multimodal Live Pilot.
 * Upgrades v6.0's blocking JSON loop with all 6 FlashCUA system engineering paradigms:
 *   1. Hybrid RIL compact output («c!#14», «a!Export», «o!OK», «t!"..."», «k!Ctrl+S») — 75-85% fewer tokens.
 *   2. Token-by-token SSE Streaming Actions (Gemini streamGenerateContent & OpenAI-compatible stream:true)
 *      piped directly into driver ril_stream_push so long typing begins on the very first token.
 *   3. Multi-Tile Delta Atlas (first turn full SoM/hybrid, subsequent turns changed-tile Atlas with 45% auto-full fallback).
 *   4. 2D Pipelined Overlapping Turns (post-action speculative prefetch + <1ms pipeline_next_frame hot consume).
 *   5. Ahead-of-Time Context Compaction (async background folding + immutable Prompt-Cache-friendly system prefix).
 *   6. Behavior Temporal Guard ([t+142ms | uiΔ=0 | settling=true] header + optional OS-lag click dedup).
 */

export function resolveGeminiApiKey() {
  if (process.env.GEMINI_API_KEY) return process.env.GEMINI_API_KEY.trim();
  try {
    const out = execFileSync(
      "powershell.exe",
      ["-NoProfile", "-Command", "(Get-ItemProperty -Path 'HKCU:\\Environment' -Name 'GEMINI_API_KEY' -ErrorAction SilentlyContinue).GEMINI_API_KEY"],
      { encoding: "utf8", timeout: 2500, windowsHide: true }
    ).trim();
    return out || "";
  } catch {
    return "";
  }
}

const FLASHCORE_RIL_SYSTEM_PROMPT = [
  "You are WinCUA v7.0 FlashCore controlling a live Windows window via ultra-compact Hybrid RIL.",
  "Output ONLY compact RIL commands (zero markdown, zero JSON wrapper):",
  "  «c!x,y» left-click (0..1000 norm coords) | «c!#14» click SoM badge #14 | «c2!x,y» double-click | «rc!x,y» right-click",
  "  «a!Name» or «a!Role:Name» semantic UIA/OCR click | «o!Text» direct 35ms RAM OCR click",
  "  «t!\"text\"» stream-type text | «t+!#5,\"text\"» clear & type into #5 | «k!Ctrl+S» hotkey",
  "  «d!x1,y1>x2,y2» drag | «s!-3» scroll down 3 | «w!250» wait 250ms | «done!summary» when finished",
  "Behavior rule (OS-lag guard): Check the [t+...ms | uiΔ=... | settling=...] header before acting.",
  "If elapsed < 700ms after your last launch/click and uiΔ=0 or settling=true, emit «w!250» instead of double-clicking.",
  "Multi-Tile Atlas: When image kind is 'atlas', each tile header 'T# [x,y,w,h]' gives its 0..1000 window region."
].join("\n");

async function readSseTokens(resp, provider, onDeltaText) {
  if (!resp.body) {
    const txt = await resp.text();
    if (txt) await onDeltaText(txt);
    return txt;
  }
  const reader = resp.body.getReader();
  const decoder = new TextDecoder("utf-8");
  let buf = "";
  let full = "";

  while (true) {
    const { done, value } = await reader.read();
    if (done) break;
    buf += decoder.decode(value, { stream: true });
    let nl;
    while ((nl = buf.indexOf("\n")) >= 0) {
      const line = buf.slice(0, nl).trim();
      buf = buf.slice(nl + 1);
      if (!line.startsWith("data:")) continue;
      const dataStr = line.slice(5).trim();
      if (!dataStr || dataStr === "[DONE]") continue;
      try {
        const obj = JSON.parse(dataStr);
        let delta = "";
        if (provider === "openai") {
          delta = obj?.choices?.[0]?.delta?.content || obj?.choices?.[0]?.message?.content || "";
        } else {
          const parts = obj?.candidates?.[0]?.content?.parts || [];
          for (const pt of parts) {
            if (typeof pt?.text === "string") delta += pt.text;
          }
        }
        if (delta) {
          full += delta;
          await onDeltaText(delta);
        }
      } catch {
        // Ignore partial / heartbeat SSE lines
      }
    }
  }
  return full;
}

export async function runLivePilot(driver, opts = {}) {
  const goal = String(opts.goal || "").trim();
  if (!goal) throw new Error("live-pilot requires a non-empty 'goal'.");

  const hwnd = Number(opts.hwnd || 0);
  const maxSteps = Math.max(1, Math.min(Number(opts.maxSteps) || 30, 200));
  const provider = String(opts.provider || process.env.WINCUA_LIVE_PROVIDER || "gemini").toLowerCase(); // "gemini" | "openai"
  const format = String(opts.format || "ril").toLowerCase(); // "ril" | "json"
  const deltaMode = String(opts.deltaMode || "atlas").toLowerCase(); // "atlas" | "tiles" | "full"
  const streaming = opts.streaming !== false;
  const dedupWindowMs = opts.dedupWindowMs !== undefined ? Math.max(0, Number(opts.dedupWindowMs)) : 180;
  const model = opts.model || process.env.WINCUA_LIVE_MODEL || (provider === "openai" ? "qwen4-35b-a3b" : "gemini-2.5-flash");
  const apiKey = opts.apiKey || (provider === "openai" ? (process.env.OPENAI_API_KEY || "local-no-key") : resolveGeminiApiKey());
  const baseUrl = (
    opts.baseUrl ||
    process.env.WINCUA_LIVE_BASE_URL ||
    (provider === "openai" ? "http://127.0.0.1:8000/v1" : "https://generativelanguage.googleapis.com/v1beta")
  ).replace(/\/+$/, "");
  const speed = opts.speed || "fast";

  if (!apiKey && !opts.dryRun && provider !== "openai") {
    throw new Error("No GEMINI_API_KEY found in environment or HKCU\\Environment. Set GEMINI_API_KEY or pass { apiKey }.");
  }

  await driver.call("set_speed_profile", { preset: speed });
  if (hwnd > 0) {
    await driver.call("stream_start", { hwnd, fps: 15, idleTimeoutMs: 60000, includeJpeg: true, quality: 72, deltaMode });
  }
  if (opts.voice === true) {
    await driver.call("audio_start", { sampleRate: 16000, vadThreshold: 0.015 }).catch(() => null);
  }

  const compactor = createContextCompactor({
    systemPrompt: format === "ril" ? FLASHCORE_RIL_SYSTEM_PROMPT : "Return compact JSON actions.",
    keepRecentVisualTurns: Number(opts.keepRecentVisualTurns) || 2
  });

  const history = [];
  const started = Date.now();
  let currentGoal = goal;
  let completed = false;
  let finalSummary = "";
  let totalRilChars = 0;
  let totalCommands = 0;
  let prefetchHits = 0;

  try {
    for (let step = 1; step <= maxSteps; step++) {
      // 1. Live mid-flight steering check
      const steerRes = await driver.call("steer_poll", { consume: true }).catch(() => ({ directives: [] }));
      const dirs = Array.isArray(steerRes?.directives) ? steerRes.directives : [];
      for (const d of dirs) {
        if (d.kind === "abort" || d.kind === "stop") {
          return { ok: false, aborted: true, reason: d.text || "Steered abort", steps: history.length, elapsedMs: Date.now() - started, history };
        }
        if ((d.kind === "redirect" || d.kind === "message") && d.text) {
          currentGoal = `${currentGoal}\n[LIVE USER STEER]: ${d.text}`;
        }
      }

      const targetHwnd = hwnd > 0 ? hwnd : ((await driver.call("list_windows", { includeMinimized: false }))?.[0]?.hwnd || 0);
      if (!targetHwnd) throw new Error("No visible target window available for live-pilot.");

      // 2. 2D Pipelined Frame + Shadow UIA Diff (Step 1: Full Hybrid SoM; Step 2+: <1ms Prefetched Multi-Tile Delta Atlas!)
      let state;
      let imageBase64 = null;
      let imageBytes = 0;
      let frameDeltaKind = "full";
      let temporalHeader = "[t=init]";
      let somMarks = [];
      let tileMeta = [];
      let prefetchHit = false;
      let consumeMs = 0;

      if (step === 1 || deltaMode === "full") {
        const [st, shot, temp] = await Promise.all([
          driver.call("get_window_state", { hwnd: targetHwnd, interactiveOnly: true, maxDepth: 6, maxNodes: 120, diffOnly: step > 1 }),
          driver.call("screenshot", { hwnd: targetHwnd, format: "jpeg", quality: 72, maxWidth: 1024, includeBase64: true, ephemeral: true, annotateMode: "hybrid" }),
          driver.call("temporal_state", { hwnd: targetHwnd }).catch(() => null)
        ]);
        // Seed pipeline baseline asynchronously so Step 2 produces a true Multi-Tile Delta
        driver.call("pipeline_prefetch", { hwnd: targetHwnd, deltaMode, maxWidth: 1024, quality: 72, waitChangeMs: 1 }).catch(() => null);
        state = st;
        imageBase64 = shot?.base64 || null;
        imageBytes = shot?.bytes || 0;
        somMarks = Array.isArray(shot?.somMarks) ? shot.somMarks : [];
        temporalHeader = temp?.headerLine || "[t=init]";
      } else {
        const [st, pipe] = await Promise.all([
          driver.call("get_window_state", { hwnd: targetHwnd, interactiveOnly: true, maxDepth: 6, maxNodes: 120, diffOnly: true }),
          driver.call("pipeline_next_frame", { hwnd: targetHwnd, deltaMode, maxWidth: 1024, quality: 72, maxAgeMs: 1200 })
        ]);
        state = st;
        prefetchHit = Boolean(pipe?.prefetchHit);
        if (prefetchHit) prefetchHits++;
        consumeMs = Number(pipe?.consumeMs) || 0;
        temporalHeader = pipe?.temporal?.headerLine || "[t=pipelined]";
        const d = pipe?.delta || {};
        frameDeltaKind = d.kind || "full";
        imageBase64 = d.atlasBase64 || d.tiles?.[0]?.base64 || null;
        imageBytes = d.totalBytes || 0;
        tileMeta = Array.isArray(d.tiles) ? d.tiles : [];
      }

      if (opts.dryRun) {
        return {
          ok: true,
          dryRun: true,
          version: "7.0.0-flashcore",
          provider,
          format,
          deltaMode,
          streaming,
          hwnd: targetHwnd,
          goal: currentGoal,
          warmFrameReady: true,
          deltaKind: frameDeltaKind,
          shotBytes: imageBytes,
          somMarkCount: somMarks.length,
          shadowCacheHit: Boolean(state?.shadowCacheHit),
          temporalHeader,
          compactor: compactor.getStats(),
          elapsedMs: Date.now() - started
        };
      }

      const compactUserText = [
        `Goal: ${currentGoal}`,
        `Step ${step}/${maxSteps} ${temporalHeader} frame=${frameDeltaKind}(${imageBytes}B)`,
        tileMeta.length ? `Tiles: ${JSON.stringify(tileMeta.map((t) => ({ i: t.index, n: t.norm })))}` : "",
        `UIA: ${JSON.stringify(state?.added || state?.nodes || []).slice(0, 2600)}`,
        somMarks.length ? `SoM: ${JSON.stringify(somMarks.slice(0, 40)).slice(0, 1400)}` : ""
      ].filter(Boolean).join("\n");

      // 3. Zero-stall AoT Compacted Prompt Assembly + Streaming VLM Call
      const stepStart = performance.now();
      let rawModelText = "";
      let firstTokenMs = null;
      let firstActionMs = null;
      let streamSessionId = null;
      let stepExecutedCount = 0;
      let stepStreamedChars = 0;

      if (format === "ril" && streaming) {
        const opened = await driver.call("ril_stream_open", {
          hwnd: targetHwnd,
          coordSpace: "norm1000",
          speed,
          stopOnError: false,
          dedupWindowMs,
          prefetchAfter: true
        });
        streamSessionId = opened.sessionId;
      }

      try {
        let resp;
        if (provider === "openai") {
          const built = await compactor.buildOpenAiMessages(compactUserText, imageBase64);
          resp = await fetch(`${baseUrl}/chat/completions`, {
            method: "POST",
            headers: {
              "Content-Type": "application/json",
              ...(apiKey ? { Authorization: `Bearer ${apiKey}` } : {})
            },
            body: JSON.stringify({
              model,
              temperature: 0.1,
              stream: streaming,
              messages: built.messages
            })
          });
        } else {
          const built = await compactor.buildGeminiRequest(compactUserText, imageBase64);
          const actionPath = streaming ? ":streamGenerateContent?alt=sse&" : ":generateContent?";
          const endpoint = `${baseUrl}/models/${encodeURIComponent(model)}${actionPath}key=${encodeURIComponent(apiKey)}`;
          resp = await fetch(endpoint, {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({
              systemInstruction: built.systemInstruction,
              contents: built.contents,
              generationConfig: {
                temperature: 0.1,
                ...(format === "json" ? { responseMimeType: "application/json" } : {})
              }
            })
          });
        }

        if (!resp.ok) {
          const errTxt = await resp.text().catch(() => "");
          throw new Error(`Live Pilot VLM HTTP ${resp.status}: ${errTxt.slice(0, 240)}`);
        }

        if (streaming) {
          rawModelText = await readSseTokens(resp, provider, async (delta) => {
            if (firstTokenMs === null) firstTokenMs = Math.round(performance.now() - stepStart);
            if (streamSessionId) {
              const pushRes = await driver.call("ril_stream_push", { sessionId: streamSessionId, chunk: delta });
              if (firstActionMs === null && (pushRes.executedInChunk > 0 || pushRes.typedCharsInChunk > 0)) {
                firstActionMs = Math.round(performance.now() - stepStart);
              }
              if (pushRes.done) {
                completed = true;
                finalSummary = pushRes.summary || "Completed";
              }
            }
          });
        } else {
          const data = await resp.json();
          rawModelText = provider === "openai"
            ? (data?.choices?.[0]?.message?.content || "")
            : (data?.candidates?.[0]?.content?.parts?.[0]?.text || "");
          firstTokenMs = Math.round(performance.now() - stepStart);
        }
      } finally {
        if (streamSessionId) {
          const closed = await driver.call("ril_stream_close", { sessionId: streamSessionId }).catch(() => null);
          if (closed) {
            stepExecutedCount = closed.totalCommandsExecuted || 0;
            stepStreamedChars = closed.totalStreamedChars || 0;
            if (closed.done) {
              completed = true;
              finalSummary = closed.summary || finalSummary || "Completed";
            }
          }
        }
      }

      // 4. Non-streaming RIL execution or automatic JSON fallback for older models
      const parsedRil = parseRil(rawModelText);
      if (format === "ril" && !streaming && parsedRil.length > 0) {
        const execRes = await driver.call("ril_exec", {
          hwnd: targetHwnd,
          ril: rawModelText,
          coordSpace: "norm1000",
          speed,
          stopOnError: false,
          dedupWindowMs,
          prefetchAfter: true
        });
        stepExecutedCount = execRes.executedCount || 0;
        firstActionMs = Math.round(performance.now() - stepStart);
        if (execRes.done) {
          completed = true;
          finalSummary = execRes.summary || "Completed";
        }
      } else if (parsedRil.length === 0 && rawModelText.trim().startsWith("{")) {
        // Automatic fallback to v6.0 JSON schema if model returned JSON instead of RIL
        let plan;
        try { plan = JSON.parse(rawModelText); } catch { plan = { done: false, summary: rawModelText, actions: [] }; }
        if (plan.done) {
          completed = true;
          finalSummary = plan.summary || "Completed";
        } else if (Array.isArray(plan.actions) && plan.actions.length > 0) {
          const burstRes = await driver.call("burst", { hwnd: targetHwnd, actions: plan.actions, stopOnError: false, speed, prefetchAfter: true });
          stepExecutedCount = burstRes?.count || plan.actions.length;
        }
      }

      totalRilChars += rawModelText.length;
      totalCommands += Math.max(stepExecutedCount, parsedRil.length);

      // 5. Ahead-of-Time background compaction overlapped with OS post-action settle
      compactor.recordTurn({
        step,
        userText: compactUserText,
        assistantText: rawModelText,
        imageBase64,
        imageBytes,
        deltaKind: frameDeltaKind,
        temporalHeader
      });
      if (!completed) {
        compactor.scheduleCompaction();
      }

      history.push({
        step,
        deltaKind: frameDeltaKind,
        imageBytes,
        prefetchHit,
        consumeMs,
        firstTokenMs,
        firstActionMs,
        executedCount: stepExecutedCount,
        streamedChars: stepStreamedChars,
        elapsedMs: Math.round(performance.now() - stepStart),
        outputPreview: rawModelText.slice(0, 120)
      });

      if (completed || (stepExecutedCount === 0 && parsedRil.length === 0)) {
        if (!finalSummary) finalSummary = completed ? "Completed" : "No executable actions returned";
        break;
      }
    }
  } finally {
    if (opts.voice === true) await driver.call("audio_stop", {}).catch(() => null);
    if (hwnd > 0) await driver.call("stream_stop", { hwnd }).catch(() => null);
  }

  return {
    ok: true,
    version: "7.0.0-flashcore",
    provider,
    format,
    completed,
    summary: finalSummary,
    steps: history.length,
    prefetchHits,
    tokenStats: estimateRilSavings("x".repeat(totalRilChars), Math.max(1, totalCommands)),
    compactor: compactor.getStats(),
    elapsedMs: Date.now() - started,
    history
  };
}

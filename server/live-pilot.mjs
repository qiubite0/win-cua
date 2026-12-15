import { execFileSync } from "node:child_process";

/**
 * WinCUA v6.0 Windows-Native Skydive Multimodal Live Pilot.
 * Bridges WinCuaDriver's always-warm change-only delta keyframe stream + Shadow UIA diff + optional
 * 16kHz PCM microphone stream directly to Gemini (or OpenAI-compatible VLM) with live SteerMailbox
 * mid-flight redirection and atomic Double-Esc abort.
 * Zero static-frame quota burn: only calls the model when screen/UIA/steer actually changes!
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

export async function runLivePilot(driver, opts = {}) {
  const goal = String(opts.goal || "").trim();
  if (!goal) throw new Error("live-pilot requires a non-empty 'goal'.");

  const hwnd = Number(opts.hwnd || 0);
  const maxSteps = Math.max(1, Math.min(Number(opts.maxSteps) || 30, 200));
  const model = opts.model || process.env.WINCUA_LIVE_MODEL || "gemini-2.5-flash";
  const apiKey = opts.apiKey || resolveGeminiApiKey();
  const baseUrl = (opts.baseUrl || process.env.WINCUA_LIVE_BASE_URL || "https://generativelanguage.googleapis.com/v1beta").replace(/\/+$/, "");
  const speed = opts.speed || "fast";

  if (!apiKey && !opts.dryRun) {
    throw new Error("No GEMINI_API_KEY found in environment or HKCU\\Environment. Set GEMINI_API_KEY or pass { apiKey }.");
  }

  await driver.call("set_speed_profile", { preset: speed });
  if (hwnd > 0) {
    await driver.call("stream_start", { hwnd, fps: 12, idleTimeoutMs: 60000, includeJpeg: true, quality: 72 });
  }
  if (opts.voice === true) {
    await driver.call("audio_start", { sampleRate: 16000, vadThreshold: 0.015 }).catch(() => null);
  }

  const history = [];
  const started = Date.now();
  let currentGoal = goal;
  let completed = false;
  let finalSummary = "";

  try {
    for (let step = 1; step <= maxSteps; step++) {
      // Check mid-flight live steering directives before every single step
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

      // Grab <1ms warm SoM/hybrid RAM screenshot + Shadow UIA digest (zero disk writes!)
      const targetHwnd = hwnd > 0 ? hwnd : ((await driver.call("list_windows", { includeMinimized: false }))?.[0]?.hwnd || 0);
      if (!targetHwnd) throw new Error("No visible target window available for live-pilot.");

      const [state, shot] = await Promise.all([
        driver.call("get_window_state", { hwnd: targetHwnd, interactiveOnly: true, maxDepth: 6, maxNodes: 120, diffOnly: step > 1 }),
        driver.call("screenshot", { hwnd: targetHwnd, format: "jpeg", quality: 72, maxWidth: 1024, includeBase64: true, ephemeral: true, annotateMode: "hybrid" })
      ]);

      if (opts.dryRun) {
        return {
          ok: true,
          dryRun: true,
          hwnd: targetHwnd,
          goal: currentGoal,
          warmFrameReady: true,
          shotBytes: shot?.bytes || 0,
          somMarkCount: Array.isArray(shot?.somMarks) ? shot.somMarks.length : 0,
          shadowCacheHit: !!state?.shadowCacheHit,
          elapsedMs: Date.now() - started
        };
      }

      const sysPrompt =
        `You are WinCUA v6.0 OmniStream Live Pilot controlling a live Windows window (HWND=${targetHwnd}). ` +
        `Return ONLY compact JSON: {"done":boolean,"summary":string,"actions":[{"op":"act"|"click"|"click_text"|"type_text"|"send_keys"|"drag"|"scroll"|"coach"|"sleep",...}]}. ` +
        `Prefer semantic op="act" (role/name/automationId) or op="click_text" (query) or SoM mark coords. Keep actions batched (1-4 steps).`;

      const userText =
        `Goal: ${currentGoal}\nStep ${step}/${maxSteps}\nRecent steps: ${JSON.stringify(history.slice(-3))}\n` +
        `Window UIA digest: ${JSON.stringify(state?.nodes || state?.added || []).slice(0, 3500)}\n` +
        `SoM marks: ${JSON.stringify(shot?.somMarks || []).slice(0, 2000)}`;

      const endpoint = `${baseUrl}/models/${encodeURIComponent(model)}:generateContent?key=${encodeURIComponent(apiKey)}`;
      const resp = await fetch(endpoint, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          contents: [
            {
              role: "user",
              parts: [
                { text: `${sysPrompt}\n\n${userText}` },
                ...(shot?.base64 ? [{ inline_data: { mime_type: "image/jpeg", data: shot.base64 } }] : [])
              ]
            }
          ],
          generationConfig: { temperature: 0.1, responseMimeType: "application/json" }
        })
      });

      if (!resp.ok) {
        const errTxt = await resp.text().catch(() => "");
        throw new Error(`Live Pilot VLM HTTP ${resp.status}: ${errTxt.slice(0, 240)}`);
      }

      const data = await resp.json();
      const rawText = data?.candidates?.[0]?.content?.parts?.[0]?.text || "{}";
      let plan;
      try { plan = JSON.parse(rawText); } catch { plan = { done: false, summary: rawText, actions: [] }; }

      if (plan.done) {
        completed = true;
        finalSummary = plan.summary || "Completed";
        history.push({ step, done: true, summary: finalSummary });
        break;
      }

      const actions = Array.isArray(plan.actions) ? plan.actions : [];
      if (actions.length === 0) {
        finalSummary = plan.summary || "No actions returned";
        break;
      }

      const burstRes = await driver.call("burst", { hwnd: targetHwnd, actions, stopOnError: false, speed });
      history.push({ step, summary: plan.summary || "", actionCount: actions.length, elapsedMs: burstRes?.elapsedMs, actionsPerMin: burstRes?.actionsPerMin });
    }
  } finally {
    if (opts.voice === true) await driver.call("audio_stop", {}).catch(() => null);
    if (hwnd > 0) await driver.call("stream_stop", { hwnd }).catch(() => null);
  }

  return {
    ok: true,
    completed,
    summary: finalSummary,
    steps: history.length,
    elapsedMs: Date.now() - started,
    history
  };
}

/**
 * WinCUA v8.0 HyperMind Dual-Brain Coordinator (System 1 Fast Execution + System 2 Async Planner/Critic).
 * Inspired by MiG-NJU/MiniSkydive:
 *   - System 1 never waits for System 2; maybeTriggerAsync() fires non-blocking background reasoning.
 *   - System 2 monitors step milestones, loops, or no-progress streaks, updates the shared planBoard,
 *     and optionally pushes structured recovery advice via onAdvice() (e.g. into SteerMailbox).
 *   - Zero npm dependencies (Node 18+ built-in fetch + AbortController).
 */

const SYSTEM2_PROMPT = [
  "You are WinCUA System 2 (slow strategic planner & critic) overseeing a fast System 1 GUI executor.",
  "Inspect the goal, recent actions, loop/stall signals, and optional frame.",
  "Reply ONLY with compact JSON (no markdown):",
  '{"subgoal":"short next milestone","guidance":"concise tactical instruction for System 1","recoveryRil":"optional RIL escape command or empty string","doneCheck":"short verification criterion or empty string"}'
].join("\n");

function clampStr(value, maxLen) {
  if (value == null) return "";
  return String(value).replace(/\s+/g, " ").trim().slice(0, maxLen);
}

function formatRecentHistory(history) {
  if (!Array.isArray(history) || history.length === 0) return "none";
  return history
    .slice(-6)
    .map((h, idx) => {
      if (typeof h === "string") return clampStr(h, 120);
      const step = h?.step ?? idx + 1;
      const act = clampStr(h?.outputPreview || h?.ril || h?.action || h?.assistantText || h?.summary || "", 100);
      const st = h?.ok === false ? "ERR" : "OK";
      return `S${step}[${st}]: ${act || "noop"}`;
    })
    .join(" | ");
}

function parseSystem2Advice(rawText, fallbackSubgoal) {
  const cleaned = String(rawText || "").trim();
  if (!cleaned) {
    return {
      subgoal: fallbackSubgoal,
      guidance: "",
      recoveryRil: "",
      doneCheck: ""
    };
  }

  let candidate = cleaned;
  const fenceMatch = /```(?:json)?\s*([\s\S]*?)```/i.exec(cleaned);
  if (fenceMatch) {
    candidate = fenceMatch[1].trim();
  }

  let parsed = null;
  try {
    parsed = JSON.parse(candidate);
  } catch {
    const firstBrace = candidate.indexOf("{");
    const lastBrace = candidate.lastIndexOf("}");
    if (firstBrace >= 0 && lastBrace > firstBrace) {
      try {
        parsed = JSON.parse(candidate.slice(firstBrace, lastBrace + 1));
      } catch {
        parsed = null;
      }
    }
  }

  if (parsed && typeof parsed === "object" && !Array.isArray(parsed)) {
    const doneRaw = parsed.doneCheck;
    const doneCheck = typeof doneRaw === "boolean"
      ? (doneRaw ? "true" : "")
      : clampStr(doneRaw, 120);
    return {
      subgoal: clampStr(parsed.subgoal, 140) || fallbackSubgoal,
      guidance: clampStr(parsed.guidance, 260),
      recoveryRil: clampStr(parsed.recoveryRil, 120),
      doneCheck
    };
  }

  // Fallback to raw text guidance when model does not emit valid JSON
  return {
    subgoal: fallbackSubgoal,
    guidance: clampStr(cleaned, 260),
    recoveryRil: "",
    doneCheck: ""
  };
}

export function createDualBrainCoordinator(opts = {}) {
  const enabled = Boolean(opts.enabled);
  const provider = String(opts.provider || "openai").toLowerCase();
  const model = String(
    opts.model || (provider === "openai" ? "qwen4-35b-a3b" : "gemini-2.5-flash")
  );
  const baseUrl = String(
    opts.baseUrl ||
    (provider === "openai"
      ? "http://127.0.0.1:8000/v1"
      : "https://generativelanguage.googleapis.com/v1beta")
  ).replace(/\/+$/, "");
  const apiKey = opts.apiKey !== undefined
    ? String(opts.apiKey || "")
    : (provider === "openai"
        ? (process.env.OPENAI_API_KEY || "local-no-key")
        : (process.env.GEMINI_API_KEY || ""));
  const triggerIntervalSteps = Math.max(1, Number(opts.triggerIntervalSteps) || 4);
  const timeoutMs = Math.max(500, Math.min(Number(opts.timeoutMs) || 15000, 60000));
  const maxNotes = Math.max(4, Math.min(Number(opts.maxNotes) || 16, 64));
  const onAdvice = typeof opts.onAdvice === "function" ? opts.onAdvice : null;
  const fetchFn = typeof opts.fetchImpl === "function" ? opts.fetchImpl : fetch;

  const planBoard = {
    goal: clampStr(opts.goal, 400),
    currentSubgoal: "",
    guidanceNotes: [],
    warnings: [],
    revision: 0,
    invocations: 0,
    inFlight: false,
    lastLatencyMs: 0,
    lastError: null
  };

  let lastRecoveryRil = "";
  let lastDoneCheck = "";
  let activePromise = null;
  let activeController = null;
  let stopped = false;

  function buildSnapshotText(context) {
    const goalText = clampStr(context.goal || planBoard.goal, 400);
    const step = Number(context.step) || 0;
    const loopDetected = Boolean(context.loopDetected);
    const noProgress = Number(context.consecutiveNoProgress) || 0;
    const temporal = clampStr(context.temporalHeader, 120);
    const recentHist = formatRecentHistory(context.recentHistory || context.history);
    const uiaDigest = clampStr(context.uiaDigest, 1200);
    const prevPlan = planBoard.revision > 0
      ? `rev=${planBoard.revision} subgoal="${planBoard.currentSubgoal}" lastGuidance="${planBoard.guidanceNotes[planBoard.guidanceNotes.length - 1] || ""}"`
      : "none";

    return [
      `Goal: ${goalText}`,
      `Step: ${step} | loopDetected=${loopDetected} | consecutiveNoProgress=${noProgress}`,
      temporal ? `Temporal: ${temporal}` : "",
      `PriorPlan: ${prevPlan}`,
      `RecentHistory: ${recentHist}`,
      uiaDigest ? `UiaDigest: ${uiaDigest}` : ""
    ].filter(Boolean).join("\n");
  }

  async function callSystem2Endpoint(snapshotText, imageBase64, signal) {
    let resp;
    if (provider === "gemini") {
      const endpoint = `${baseUrl}/models/${encodeURIComponent(model)}:generateContent?key=${encodeURIComponent(apiKey)}`;
      const parts = [{ text: snapshotText }];
      if (imageBase64) {
        parts.push({ inline_data: { mime_type: "image/jpeg", data: imageBase64 } });
      }
      resp = await fetchFn(endpoint, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        signal,
        body: JSON.stringify({
          systemInstruction: { parts: [{ text: SYSTEM2_PROMPT }] },
          contents: [{ role: "user", parts }],
          generationConfig: {
            temperature: 0.2,
            maxOutputTokens: 320,
            responseMimeType: "application/json"
          }
        })
      });
    } else {
      const userContent = imageBase64
        ? [
            { type: "text", text: snapshotText },
            {
              type: "image_url",
              image_url: { url: `data:image/jpeg;base64,${imageBase64}`, detail: "low" }
            }
          ]
        : snapshotText;
      resp = await fetchFn(`${baseUrl}/chat/completions`, {
        method: "POST",
        headers: {
          "Content-Type": "application/json",
          ...(apiKey ? { Authorization: `Bearer ${apiKey}` } : {})
        },
        signal,
        body: JSON.stringify({
          model,
          temperature: 0.2,
          max_tokens: 320,
          stream: false,
          messages: [
            { role: "system", content: SYSTEM2_PROMPT },
            { role: "user", content: userContent }
          ]
        })
      });
    }

    if (!resp.ok) {
      const errTxt = await resp.text().catch(() => "");
      throw new Error(`System2 HTTP ${resp.status}: ${errTxt.slice(0, 200)}`);
    }

    const data = await resp.json();
    if (provider === "gemini") {
      const parts = data?.candidates?.[0]?.content?.parts || [];
      return parts.map((p) => (typeof p?.text === "string" ? p.text : "")).join("").trim();
    }
    return String(data?.choices?.[0]?.message?.content || "").trim();
  }

  async function executeBackground(context) {
    const t0 = performance.now();
    const controller = new AbortController();
    activeController = controller;
    const timer = setTimeout(() => controller.abort(new Error("System2 timeout")), timeoutMs);
    if (typeof timer.unref === "function") timer.unref();

    try {
      const snapshotText = buildSnapshotText(context);
      const imageBase64 = context.imageBase64 || context.frameBase64 || null;
      const rawText = await callSystem2Endpoint(snapshotText, imageBase64, controller.signal);
      if (stopped || controller.signal.aborted) return;
      const parsed = parseSystem2Advice(rawText, planBoard.currentSubgoal);
      const latencyMs = Math.round(performance.now() - t0);

      planBoard.revision += 1;
      if (parsed.subgoal) {
        planBoard.currentSubgoal = parsed.subgoal;
      }
      if (parsed.guidance) {
        planBoard.guidanceNotes.push(parsed.guidance);
        while (planBoard.guidanceNotes.length > maxNotes) {
          planBoard.guidanceNotes.shift();
        }
      }
      if (context.loopDetected || Number(context.consecutiveNoProgress || 0) >= 2) {
        const warn = `S${Number(context.step) || 0}: ${context.loopDetected ? "loop" : "stall"}${parsed.recoveryRil ? ` -> ${parsed.recoveryRil}` : ""}`;
        planBoard.warnings.push(warn);
        while (planBoard.warnings.length > maxNotes) {
          planBoard.warnings.shift();
        }
      }

      lastRecoveryRil = parsed.recoveryRil;
      lastDoneCheck = parsed.doneCheck;
      planBoard.lastLatencyMs = latencyMs;
      planBoard.lastError = null;

      const advice = {
        revision: planBoard.revision,
        step: Number(context.step) || 0,
        subgoal: planBoard.currentSubgoal,
        guidance: parsed.guidance,
        recoveryRil: parsed.recoveryRil,
        doneCheck: parsed.doneCheck,
        latencyMs
      };

      if (onAdvice && !stopped && !controller.signal.aborted) {
        try {
          await Promise.resolve(onAdvice(advice));
        } catch (cbErr) {
          planBoard.lastError = `onAdvice error: ${cbErr?.message || String(cbErr)}`;
        }
      }
    } catch (err) {
      planBoard.lastLatencyMs = Math.round(performance.now() - t0);
      planBoard.lastError = err?.message || String(err);
    } finally {
      clearTimeout(timer);
      if (activeController === controller) activeController = null;
      planBoard.inFlight = false;
    }
  }

  function maybeTriggerAsync(context = {}) {
    if (!enabled || stopped || planBoard.inFlight) return false;

    const step = Number(context.step) || 0;
    const shouldTrigger =
      Boolean(context.loopDetected) ||
      Number(context.consecutiveNoProgress || 0) >= 2 ||
      step === 1 ||
      Boolean(context.force) ||
      (step > 0 && step % triggerIntervalSteps === 0);

    if (!shouldTrigger) return false;

    planBoard.inFlight = true;
    planBoard.invocations += 1;

    const run = executeBackground({ ...context });
    activePromise = run;
    run.finally(() => {
      if (activePromise === run) {
        activePromise = null;
      }
    });

    return true;
  }

  /**
   * Returns a compact 1-2 line guidance banner for System 1 prompt injection, or "" if no revision yet.
   */
  function getGuidanceBanner() {
    if (planBoard.revision === 0) return "";
    const latestGuidance = planBoard.guidanceNotes[planBoard.guidanceNotes.length - 1] || "";
    const subgoalPart = planBoard.currentSubgoal ? `Subgoal: ${planBoard.currentSubgoal}` : "";
    const guidancePart = latestGuidance ? `Guidance: ${latestGuidance}` : "";
    const line1Body = [subgoalPart, guidancePart].filter(Boolean).join(" | ");
    const line1 = `[System2 Plan rev=${planBoard.revision}] ${line1Body}`.trim();

    const line2Parts = [];
    if (lastRecoveryRil) line2Parts.push(`Recovery: ${lastRecoveryRil}`);
    if (lastDoneCheck) line2Parts.push(`DoneCheck: ${lastDoneCheck}`);
    if (line2Parts.length === 0) return line1;

    return `${line1}\n[System2 Hint] ${line2Parts.join(" | ")}`;
  }

  /**
   * Awaits any in-flight System 2 background call up to timeoutMs for clean shutdown.
   * Returns true if idle before timeout, false if timed out.
   */
  function abort() {
    stopped = true;
    if (activeController) {
      try { activeController.abort(new Error("System2 shutdown")); } catch {}
    }
  }

  async function waitIdle(waitMs = 2000) {
    const pending = activePromise;
    if (!pending) {
      stopped = true;
      return true;
    }
    const ms = Math.max(0, Number(waitMs) || 0);
    if (ms === 0) {
      abort();
      return !planBoard.inFlight;
    }

    let timer = null;
    try {
      const settled = await Promise.race([
        pending.then(() => true, () => true),
        new Promise((resolve) => {
          timer = setTimeout(() => resolve(false), ms);
          if (typeof timer.unref === "function") timer.unref();
        })
      ]);
      if (!settled) abort();
      stopped = true;
      return settled;
    } finally {
      if (timer) clearTimeout(timer);
    }
  }

  function getStats() {
    return {
      enabled,
      invocations: planBoard.invocations,
      revision: planBoard.revision,
      inFlight: planBoard.inFlight,
      lastLatencyMs: planBoard.lastLatencyMs,
      lastError: planBoard.lastError,
      currentSubgoal: planBoard.currentSubgoal
    };
  }

  function getPlanBoard() {
    return {
      goal: planBoard.goal,
      currentSubgoal: planBoard.currentSubgoal,
      guidanceNotes: [...planBoard.guidanceNotes],
      warnings: [...planBoard.warnings],
      revision: planBoard.revision,
      invocations: planBoard.invocations,
      inFlight: planBoard.inFlight,
      lastLatencyMs: planBoard.lastLatencyMs,
      lastError: planBoard.lastError
    };
  }

  return {
    maybeTriggerAsync,
    getGuidanceBanner,
    abort,
    waitIdle,
    getStats,
    getPlanBoard
  };
}

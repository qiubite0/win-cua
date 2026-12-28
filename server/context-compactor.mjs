/**
 * WinCUA v8.0 HyperMind Ahead-of-Time (AoT) Context Compactor + Bounded Cold Archive Recall.
 * Prevents high-FPS VLM context explosion and synchronous compaction stalls by:
 *   1. Keeping an immutable System Prefix for maximum Prompt Cache / KV-Cache prefix hits.
 *   2. Retaining only the latest K (default 2) high-res Delta Atlas / Keyframe turns verbatim.
 *   3. Asynchronously folding older turns during action-execution / frame-wait idle gaps into
 *      single-line semantic anchors (stripping bulky base64 frames) and pre-assembling the next
 *      request prefix for <1ms zero-stall swap.
 *   4. Preserving a bounded FIFO Cold Archive (default 64 turns) for on-demand historical recall.
 */

export function createContextCompactor(opts = {}) {
  const systemPrompt = String(opts.systemPrompt || "");
  const keepRecentVisualTurns = Math.max(1, Math.min(Number(opts.keepRecentVisualTurns) || 2, 6));
  const maxAnchorLines = Math.max(4, Math.min(Number(opts.maxAnchorLines) || 24, 128));
  const rawMaxArchive = opts.maxArchiveTurns !== undefined ? Number(opts.maxArchiveTurns) : 64;
  const maxArchiveTurns = Number.isFinite(rawMaxArchive)
    ? Math.max(0, Math.min(Math.floor(rawMaxArchive), 1024))
    : 64;
  const maxArchiveBytes = Math.max(1024 * 1024, Math.min(Number(opts.maxArchiveBytes) || 24 * 1024 * 1024, 256 * 1024 * 1024));

  const anchors = [];
  const recentTurns = [];
  const coldArchive = new Map();
  let archivedBase64Bytes = 0;
  let prefixDirty = false;
  let pendingPromise = null;
  let prebuiltPrefix = { gemini: [], openai: [] };
  let compactionsRun = 0;
  let savedBase64Bytes = 0;
  let totalPrepareMs = 0;
  let maxPrepareMs = 0;
  let prepareCalls = 0;
  let recallsServed = 0;
  let fallbackStepSeq = 0;

  function foldTurnToAnchor(turn) {
    if (turn.imageBase64) savedBase64Bytes += turn.imageBase64.length;
    const act = (turn.assistantText || "").replace(/\s+/g, " ").trim().slice(0, 140);
    const meta = turn.temporalHeader || `step=${turn.step}`;
    const deltaInfo = turn.deltaKind ? `${turn.deltaKind}:${turn.imageBytes || 0}B` : "text";
    return `[S${turn.step} ${meta} ${deltaInfo}] -> ${act || "noop"}`;
  }

  function rebuildPrefixSync() {
    const t0 = performance.now();
    while (recentTurns.length > keepRecentVisualTurns) {
      const oldest = recentTurns.shift();
      anchors.push(foldTurnToAnchor(oldest));
      compactionsRun++;
    }
    while (anchors.length > maxAnchorLines) {
      anchors.shift();
    }

    const anchorBlock = anchors.length > 0
      ? `Compacted prior steps (${anchors.length}):\n${anchors.join("\n")}`
      : "";

    const gemini = [];
    if (anchorBlock) {
      gemini.push({ role: "user", parts: [{ text: anchorBlock }] });
      gemini.push({ role: "model", parts: [{ text: "«w!0»" }] });
    }
    for (const t of recentTurns) {
      const userParts = [{ text: t.userText }];
      if (t.imageBase64) {
        userParts.push({ inline_data: { mime_type: "image/jpeg", data: t.imageBase64 } });
      }
      gemini.push({ role: "user", parts: userParts });
      if (t.assistantText) {
        gemini.push({ role: "model", parts: [{ text: t.assistantText }] });
      }
    }

    const openai = [{ role: "system", content: systemPrompt }];
    if (anchorBlock) {
      openai.push({ role: "user", content: anchorBlock });
      openai.push({ role: "assistant", content: "«w!0»" });
    }
    for (const t of recentTurns) {
      const content = [{ type: "text", text: t.userText }];
      if (t.imageBase64) {
        content.push({
          type: "image_url",
          image_url: { url: `data:image/jpeg;base64,${t.imageBase64}`, detail: "low" }
        });
      }
      openai.push({ role: "user", content });
      if (t.assistantText) {
        openai.push({ role: "assistant", content: t.assistantText });
      }
    }

    prebuiltPrefix = { gemini, openai };
    prefixDirty = false;
    const dt = performance.now() - t0;
    totalPrepareMs += dt;
    prepareCalls++;
    if (dt > maxPrepareMs) maxPrepareMs = dt;
  }

  function recordTurn(turn) {
    const rawStep = turn.step;
    const parsedStep = (rawStep === null || rawStep === undefined || rawStep === "") ? NaN : Number(rawStep);
    const stepKey = Number.isFinite(parsedStep) ? parsedStep : ++fallbackStepSeq;
    const userText = String(turn.userText || "");
    const assistantText = String(turn.assistantText || "");
    const imageBase64 = turn.imageBase64 || null;
    const imageBytes = Number(turn.imageBytes) || 0;
    const deltaKind = turn.deltaKind || "full";
    const temporalHeader = turn.temporalHeader || "";
    const uiaDigest = typeof turn.uiaDigest === "string"
      ? turn.uiaDigest
      : (turn.uiaDigest == null ? "" : JSON.stringify(turn.uiaDigest));

    recentTurns.push({
      step: stepKey,
      userText,
      assistantText,
      imageBase64,
      imageBytes,
      deltaKind,
      temporalHeader
    });
    prefixDirty = true;

    if (maxArchiveTurns > 0) {
      if (coldArchive.has(stepKey)) {
        const old = coldArchive.get(stepKey);
        if (old?.imageBase64) archivedBase64Bytes -= old.imageBase64.length;
        coldArchive.delete(stepKey);
      }
      if (imageBase64) archivedBase64Bytes += imageBase64.length;
      coldArchive.set(stepKey, {
        step: stepKey,
        userText,
        assistantText,
        imageBase64,
        imageBytes,
        deltaKind,
        temporalHeader,
        uiaDigest
      });
      while (coldArchive.size > maxArchiveTurns || (archivedBase64Bytes > maxArchiveBytes && coldArchive.size > 1)) {
        const oldestKey = coldArchive.keys().next().value;
        const evicted = coldArchive.get(oldestKey);
        if (evicted?.imageBase64) archivedBase64Bytes -= evicted.imageBase64.length;
        coldArchive.delete(oldestKey);
      }
    }
  }

  /**
   * On-demand historical recall from the bounded cold archive.
   */
  function recallStep(stepNum) {
    const key = Number(stepNum);
    const entry = coldArchive.get(key);
    if (!entry) {
      return {
        found: false,
        step: key,
        availableSteps: Array.from(coldArchive.keys())
      };
    }
    recallsServed++;
    return {
      found: true,
      step: entry.step,
      userText: entry.userText,
      assistantText: entry.assistantText,
      imageBase64: entry.imageBase64,
      imageBytes: entry.imageBytes,
      deltaKind: entry.deltaKind,
      temporalHeader: entry.temporalHeader,
      uiaDigest: entry.uiaDigest
    };
  }

  /**
   * Lists metadata summaries of all steps currently held in the bounded cold archive.
   */
  function listArchivedSteps() {
    const list = [];
    for (const entry of coldArchive.values()) {
      list.push({
        step: entry.step,
        deltaKind: entry.deltaKind,
        imageBytes: entry.imageBytes,
        temporalHeader: entry.temporalHeader,
        assistantPreview: (entry.assistantText || "").replace(/\s+/g, " ").trim().slice(0, 120)
      });
    }
    return list;
  }

  /**
   * Schedules background compaction during action-execution / OS settle idle gap.
   */
  function scheduleCompaction() {
    pendingPromise = new Promise((resolve) => {
      setImmediate(() => {
        rebuildPrefixSync();
        resolve(true);
      });
    });
    return pendingPromise;
  }

  async function buildGeminiRequest(currentUserText, currentImageBase64) {
    const t0 = performance.now();
    if (pendingPromise) {
      await pendingPromise;
      pendingPromise = null;
    }
    if (prefixDirty || recentTurns.length > keepRecentVisualTurns) {
      rebuildPrefixSync();
    }
    const parts = [{ text: currentUserText }];
    if (currentImageBase64) {
      parts.push({ inline_data: { mime_type: "image/jpeg", data: currentImageBase64 } });
    }
    const contents = [
      ...prebuiltPrefix.gemini,
      { role: "user", parts }
    ];
    return {
      systemInstruction: { parts: [{ text: systemPrompt }] },
      contents,
      swapMs: Number((performance.now() - t0).toFixed(3))
    };
  }

  async function buildOpenAiMessages(currentUserText, currentImageBase64) {
    const t0 = performance.now();
    if (pendingPromise) {
      await pendingPromise;
      pendingPromise = null;
    }
    if (prefixDirty || recentTurns.length > keepRecentVisualTurns) {
      rebuildPrefixSync();
    }
    const curContent = [{ type: "text", text: currentUserText }];
    if (currentImageBase64) {
      curContent.push({
        type: "image_url",
        image_url: { url: `data:image/jpeg;base64,${currentImageBase64}` }
      });
    }
    const base = prebuiltPrefix.openai.length > 0
      ? prebuiltPrefix.openai
      : [{ role: "system", content: systemPrompt }];
    return {
      messages: [...base, { role: "user", content: curContent }],
      swapMs: Number((performance.now() - t0).toFixed(3))
    };
  }

  function getStats() {
    return {
      compactionsRun,
      activeAnchors: anchors.length,
      retainedVisualTurns: recentTurns.length,
      savedBase64Bytes,
      archivedTurns: coldArchive.size,
      recallsServed,
      avgPrepareMs: prepareCalls > 0 ? Number((totalPrepareMs / prepareCalls).toFixed(3)) : 0,
      maxPrepareMs: Number(maxPrepareMs.toFixed(3))
    };
  }

  return {
    recordTurn,
    scheduleCompaction,
    buildGeminiRequest,
    buildOpenAiMessages,
    recallStep,
    listArchivedSteps,
    getStats
  };
}

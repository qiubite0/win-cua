/**
 * WinCUA v7.0 FlashCore Ahead-of-Time (AoT) Context Compactor.
 * Prevents high-FPS VLM context explosion and synchronous compaction stalls by:
 *   1. Keeping an immutable System Prefix for maximum Prompt Cache / KV-Cache prefix hits.
 *   2. Retaining only the latest K (default 2) high-res Delta Atlas / Keyframe turns verbatim.
 *   3. Asynchronously folding older turns during action-execution / frame-wait idle gaps into
 *      single-line semantic anchors (stripping bulky base64 frames) and pre-assembling the next
 *      request prefix for <1ms zero-stall swap.
 */

export function createContextCompactor(opts = {}) {
  const systemPrompt = String(opts.systemPrompt || "");
  const keepRecentVisualTurns = Math.max(1, Math.min(Number(opts.keepRecentVisualTurns) || 2, 6));
  const maxAnchorLines = Math.max(4, Math.min(Number(opts.maxAnchorLines) || 24, 128));

  const anchors = [];
  const recentTurns = [];
  let pendingPromise = null;
  let prebuiltPrefix = { gemini: [], openai: [] };
  let compactionsRun = 0;
  let savedBase64Bytes = 0;
  let totalPrepareMs = 0;
  let maxPrepareMs = 0;
  let prepareCalls = 0;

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
    const dt = performance.now() - t0;
    totalPrepareMs += dt;
    prepareCalls++;
    if (dt > maxPrepareMs) maxPrepareMs = dt;
  }

  function recordTurn(turn) {
    recentTurns.push({
      step: turn.step,
      userText: String(turn.userText || ""),
      assistantText: String(turn.assistantText || ""),
      imageBase64: turn.imageBase64 || null,
      imageBytes: Number(turn.imageBytes) || 0,
      deltaKind: turn.deltaKind || "full",
      temporalHeader: turn.temporalHeader || ""
    });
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
    } else if (recentTurns.length > keepRecentVisualTurns) {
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
    } else if (recentTurns.length > keepRecentVisualTurns) {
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
      avgPrepareMs: prepareCalls > 0 ? Number((totalPrepareMs / prepareCalls).toFixed(3)) : 0,
      maxPrepareMs: Number(maxPrepareMs.toFixed(3))
    };
  }

  return {
    recordTurn,
    scheduleCompaction,
    buildGeminiRequest,
    buildOpenAiMessages,
    getStats
  };
}

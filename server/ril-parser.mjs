/**
 * WinCUA v7.0 FlashCore Hybrid RIL (Real-time Interaction Language) Zero-Dep Streaming Parser.
 * Mirrors driver/RilEngine.cs state machine so Node SSE loops and C# driver share 100% identical syntax:
 *   «c!511,413» | «c!#14» | «c2!511,413» | «rc!511,413» | «a!Export» | «o!OK»
 *   «t!"hello"» | «t+!#5,"replace"» | «k!Ctrl+S» | «d!100,200>480,200» | «s!-3» | «w!250» | «done!summary»
 * Also accepts ASCII fallback delimiters <<...>> for models that avoid guillemets.
 */

const TYPE_VERBS = new Set(["t", "type", "t+", "type+"]);

export function estimateRilSavings(rilText, commandCount = 1) {
  const rilChars = typeof rilText === "string" ? rilText.length : 0;
  const estRilTokens = Math.max(1, Math.ceil(rilChars / 3.2));
  const estJsonTokens = Math.max(1, 14 + Math.max(1, commandCount) * 42);
  const tokenSavingsPct = Number(Math.max(0, (1 - estRilTokens / estJsonTokens) * 100).toFixed(1));
  return { rilChars, estimatedRilTokens: estRilTokens, estimatedJsonTokens: estJsonTokens, tokenSavingsPct };
}

export function createRilStreamParser(callbacks = {}) {
  const onCommand = typeof callbacks.onCommand === "function" ? callbacks.onCommand : () => {};
  const onTypeChunk = typeof callbacks.onTypeChunk === "function" ? callbacks.onTypeChunk : () => {};

  let state = 0; // 0=idle, 1=saw'<', 2=verb, 3=args, 4=inString, 5=inEscape, 6=saw'>'
  let verb = "";
  let args = "";
  let raw = "";
  let isTypeCmd = false;
  let clearFirst = false;
  let typeTargetMark = null;
  let typeStarted = false;
  let pendingText = "";
  const commands = [];

  function reset() {
    verb = "";
    args = "";
    raw = "";
    isTypeCmd = false;
    clearFirst = false;
    typeTargetMark = null;
    typeStarted = false;
    pendingText = "";
  }

  function flushText() {
    if (!pendingText.length) return;
    const text = pendingText;
    pendingText = "";
    const clearNow = clearFirst && !typeStarted;
    typeStarted = true;
    onTypeChunk({ text, clearFirst: clearNow, targetMark: typeTargetMark });
  }

  function emitCommand() {
    const cmd = {
      verb: verb.trim(),
      argsRaw: args.trim(),
      rawText: raw,
      streamedText: isTypeCmd && typeStarted
    };
    commands.push(cmd);
    onCommand(cmd);
  }

  function push(chunk) {
    if (!chunk) return;
    for (let i = 0; i < chunk.length; i++) {
      const ch = chunk[i];
      if (state === 0) {
        if (ch === "«") {
          reset();
          raw = ch;
          state = 2;
        } else if (ch === "<") {
          state = 1;
        }
      } else if (state === 1) {
        if (ch === "<") {
          reset();
          raw = "<<";
          state = 2;
        } else if (ch === "«") {
          reset();
          raw = ch;
          state = 2;
        } else {
          state = 0;
        }
      } else if (state === 2) {
        raw += ch;
        if (ch === "!") {
          const v = verb.trim().toLowerCase();
          isTypeCmd = TYPE_VERBS.has(v);
          clearFirst = v === "t+" || v === "type+";
          state = 3;
        } else if (ch === "»") {
          emitCommand();
          state = 0;
        } else if (ch === ">") {
          state = 6;
        } else {
          verb += ch;
        }
      } else if (state === 3) {
        raw += ch;
        if (ch === '"') {
          if (isTypeCmd) {
            const pre = args.trim().replace(/,\s*$/, "").trim();
            if (pre.startsWith("#")) {
              const n = Number(pre.slice(1));
              if (Number.isInteger(n) && n > 0) typeTargetMark = n;
            }
          }
          args += ch;
          state = 4;
        } else if (ch === "»") {
          if (isTypeCmd) flushText();
          emitCommand();
          state = 0;
        } else if (ch === ">") {
          state = 6;
        } else {
          args += ch;
        }
      } else if (state === 4) {
        raw += ch;
        if (ch === "\\") {
          args += ch;
          state = 5;
        } else if (ch === '"') {
          args += ch;
          if (isTypeCmd) flushText();
          state = 3;
        } else {
          args += ch;
          if (isTypeCmd) {
            pendingText += ch;
            if (pendingText.length >= 4) flushText();
          }
        }
      } else if (state === 5) {
        raw += ch;
        args += ch;
        if (isTypeCmd) {
          pendingText += ch === "n" ? "\n" : ch === "r" ? "\r" : ch === "t" ? "\t" : ch;
        }
        state = 4;
      } else if (state === 6) {
        raw += ch;
        if (ch === ">") {
          if (isTypeCmd) flushText();
          emitCommand();
          state = 0;
        } else {
          args += ">" + ch;
          state = 3;
        }
      }
    }
    if (isTypeCmd && pendingText.length > 0) flushText();
  }

  return {
    push,
    flush: () => {
      if (isTypeCmd && pendingText.length > 0) flushText();
    },
    getCommands: () => commands.slice()
  };
}

export function parseRil(text) {
  const parser = createRilStreamParser();
  parser.push(String(text || ""));
  parser.flush();
  return parser.getCommands();
}

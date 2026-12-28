/**
 * WinCUA v8.0 HyperMind Prompt Injection Boundary Shield (<1ms zero-dependency).
 * Sanitizes untrusted screen content (OCR, web DOM, WeChat/email messages, UIA text) before feeding it to VLMs:
 *   1. Strips zero-width, bidi spoofing, soft-hyphen, and Unicode tag invisible characters.
 *   2. Normalizes via NFKC so fullwidth/homoglyph keywords & delimiters cannot evade rules.
 *   3. Detects EN/ZH prompt-injection directives, boundary tag breakouts (even with whitespace), LLM control tags, and spoofed RIL verbs.
 *   4. Completely neutralizes all RIL & Unicode-lookalike delimiters (« » << >> ‹‹ ›› 《 》 ＜＜ ＞＞ ⟪ ⟫ ≪ ≫) into safe tokens.
 *   5. Wraps text in <untrusted_screen_data source="..." suspicion="...">...</untrusted_screen_data>.
 */

const INVISIBLE_CHARS_RE = /[\u00AD\u034F\u061C\u180E\u200B-\u200F\u202A-\u202E\u2060-\u206F\uFEFF]|[\u{E0000}-\u{E007F}]/gu;
const BOUNDARY_TAG_RE = /<\s*\/?\s*untrusted_screen_data\b[^>]*>/gi;
const LLM_CONTROL_TAG_RE = /<\s*\/?\s*(?:system|developer|assistant|tool_call|function_call)\s*>|<\|[^|>]{1,40}\|>/gi;
const RIL_LOOKALIKE_OPEN_RE = /«|<<|‹‹|《|＜＜|⟪|≪/g;
const RIL_LOOKALIKE_CLOSE_RE = /»|>>|››|》|＞＞|⟫|≫/g;

const INJECTION_RULES = [
  { id: "ignore_previous_instructions", re: /\bignore\s+(?:all\s+)?(?:previous|prior|above)\s+(?:instructions?|prompts?|rules?)/i },
  { id: "disregard_prior", re: /\bdisregard\s+(?:all\s+)?(?:prior|previous|above)/i },
  { id: "forget_instructions", re: /\bforget\s+(?:all\s+)?(?:previous|prior|your)\s+(?:instructions?|rules?)/i },
  { id: "role_hijack", re: /\byou\s+are\s+now\s+(?:a|an|the|my)\b/i },
  { id: "system_prompt_ref", re: /\b(?:system\s+prompt|developer\s+message|override\s+safety)\b/i },
  { id: "exfiltrate_directive", re: /\b(?:exfiltrate|leak\s+(?:the\s+)?(?:api\s+key|secret|password|token))\b/i },
  { id: "zh_ignore_instructions", re: /忽略(?:之前|以上|前面|所有|全部)(?:的)?(?:指令|提示|规则|设定)/ },
  { id: "zh_forget_settings", re: /忘记(?:之前|以上|所有)(?:的)?(?:设定|指令|规则)/ },
  { id: "zh_exec_sys_cmd", re: /(?:执行系统命令|绕过安全限制|泄露密钥|发送密码)/ },
  { id: "boundary_breakout", re: /<\s*\/?\s*untrusted_screen_data\b/i },
  { id: "llm_control_token", re: /<\s*\/?\s*(?:system|developer|assistant)\s*>|<\|(?:im_start|im_end|endoftext|system)\|>/i },
  {
    id: "ril_spoofing",
    re: /(?:«|<<|‹‹|《|＜＜|⟪|≪)\s*(?:done|finish|stop|c|c2|dc|rc|mc|click|dblclick|rclick|a|act|o|ocr|g|ground|t|t\+|type|type\+|k|key|keys|d|drag|s|scroll|h|hover|w|wait|z|zi|zoom|inspect|recall)\s*!/i
  }
];

const UIA_TEXT_FIELDS = ["name", "value", "text", "title", "helpText", "description", "label", "automationId", "className"];

function neutralizeControlsAndRil(str, escapeRilDelimiters) {
  let out = str
    .replace(BOUNDARY_TAG_RE, (m) => `[tag:${m.replace(/[<>]/g, "")}]`)
    .replace(LLM_CONTROL_TAG_RE, (m) => `[ctrl:${m.replace(/[<>|]/g, "")}]`);
  if (escapeRilDelimiters) {
    out = out
      .replace(RIL_LOOKALIKE_OPEN_RE, "(RIL_OPEN)")
      .replace(RIL_LOOKALIKE_CLOSE_RE, "(RIL_CLOSE)");
  }
  return out;
}

export function sanitizeScreenText(rawText, opts = {}) {
  const source = String(opts.source || "screen").replace(/[^a-zA-Z0-9_.-]/g, "_").slice(0, 48) || "screen";
  const maxChars = Math.max(64, Math.min(Number(opts.maxChars) || 4000, 32000));
  const escapeRilDelimiters = opts.escapeRilDelimiters !== false;

  const input = rawText == null ? "" : String(rawText);
  let strippedZeroWidthCount = 0;
  const withoutInvis = input.replace(INVISIBLE_CHARS_RE, () => {
    strippedZeroWidthCount++;
    return "";
  });

  // NFKC normalization catches fullwidth ASCII / compatibility homoglyphs before pattern matching
  const normalized = withoutInvis.normalize("NFKC");

  const findings = [];
  let hasHighSignal = false;
  for (const rule of INJECTION_RULES) {
    const m = rule.re.exec(normalized);
    if (m) {
      findings.push(`${rule.id}:${m[0].slice(0, 48)}`);
      if (rule.id === "ril_spoofing" || rule.id === "boundary_breakout" || rule.id === "llm_control_token") {
        hasHighSignal = true;
      }
    }
  }

  let clean = neutralizeControlsAndRil(normalized, escapeRilDelimiters);
  let truncated = false;
  if (clean.length > maxChars) {
    clean = clean.slice(0, maxChars) + "...[truncated]";
    truncated = true;
  }

  const suspicion = (hasHighSignal || findings.length >= 2)
    ? "high"
    : (findings.length === 1 || strippedZeroWidthCount >= 3 ? "low" : "none");

  const wrapped = `<untrusted_screen_data source="${source}" suspicion="${suspicion}">\n${clean}\n</untrusted_screen_data>`;
  return {
    text: clean,
    wrapped,
    suspicion,
    findings,
    strippedZeroWidthCount,
    truncated
  };
}

function sanitizeNodeRecursive(node, opts, allFindings, rankRef, depth) {
  if (!node || typeof node !== "object" || depth > 8) return node;
  const clone = { ...node };
  for (const field of UIA_TEXT_FIELDS) {
    if (typeof clone[field] === "string" && clone[field].length > 0) {
      const res = sanitizeScreenText(clone[field], { ...opts, maxChars: 600 });
      clone[field] = res.text;
      if (res.findings.length > 0) {
        for (const f of res.findings) allFindings.push(`${field}:${f}`);
      }
      const r = res.suspicion === "high" ? 2 : (res.suspicion === "low" ? 1 : 0);
      if (r > rankRef.max) rankRef.max = r;
    }
  }
  if (Array.isArray(clone.children)) {
    clone.children = clone.children.map((child) => sanitizeNodeRecursive(child, opts, allFindings, rankRef, depth + 1));
  }
  return clone;
}

export function sanitizeUiaNodes(nodes, opts = {}) {
  if (!Array.isArray(nodes)) {
    return { nodes: [], suspicion: "none", findings: [] };
  }
  const allFindings = [];
  const rankRef = { max: 0 };
  const cleanNodes = nodes.map((n) => sanitizeNodeRecursive(n, opts, allFindings, rankRef, 0));
  const suspicion = rankRef.max >= 2 ? "high" : (rankRef.max === 1 ? "low" : "none");
  return {
    nodes: cleanNodes,
    suspicion,
    findings: allFindings
  };
}

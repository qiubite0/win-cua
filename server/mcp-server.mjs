import { AsyncLocalStorage } from "node:async_hooks";
import { spawn } from "node:child_process";
import fs from "node:fs";
import net from "node:net";
import path from "node:path";
import { performance } from "node:perf_hooks";
import { fileURLToPath } from "node:url";
import vm from "node:vm";
import { CUA_API_REFERENCE } from "./api-reference.mjs";
import { OcrBridge } from "./ocr-worker.mjs";
import { ComBridge, buildComApi } from "./com-worker.mjs";
import { buildAppAdapters } from "./app-adapters.mjs";
import { CdpBridge } from "./cdp-bridge.mjs";
import { runLivePilot } from "./live-pilot.mjs";
import { sanitizeScreenText } from "./injection-guard.mjs";

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const PLUGIN_ROOT = path.resolve(__dirname, "..");
const STATE_DIR = path.join(PLUGIN_ROOT, "state");
const DRIVER_EXE = path.join(PLUGIN_ROOT, "driver", "bin", "Release", "net9.0-windows", "WinCuaDriver.exe");
const DRIVER_DLL = path.join(PLUGIN_ROOT, "driver", "bin", "Release", "net9.0-windows", "WinCuaDriver.dll");
const PIPE_PATH = process.env.WINCUA_PIPE_NAME
  ? (process.env.WINCUA_PIPE_NAME.startsWith("\\\\.\\pipe\\") ? process.env.WINCUA_PIPE_NAME : `\\\\.\\pipe\\${process.env.WINCUA_PIPE_NAME}`)
  : "\\\\.\\pipe\\WinCuaDaemon_v2";

fs.mkdirSync(STATE_DIR, { recursive: true });

class CuaError extends Error {
  constructor(code, message, details) {
    super(message);
    this.name = "CuaError";
    this.code = code || "CUA_ERROR";
    this.details = details ?? null;
  }
}

/**
 * Multi-agent shared Daemon client over Named Pipe (\\.\pipe\WinCuaDaemon_v2).
 * Auto-launches single-instance detached WinCuaDriver.exe --daemon if not running.
 */
class DaemonPipeBridge {
  constructor() {
    this.sock = null;
    this.connecting = null;
    this.nextId = 1;
    this.pending = new Map();
    this.stdoutBuf = "";
  }

  _tryConnectOnce(timeoutMs = 700) {
    return new Promise((resolve, reject) => {
      const s = net.connect(PIPE_PATH);
      let settled = false;
      const timer = setTimeout(() => {
        if (!settled) {
          settled = true;
          try { s.destroy(); } catch {}
          reject(new Error("PIPE_CONNECT_TIMEOUT"));
        }
      }, timeoutMs);

      s.once("connect", () => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        resolve(s);
      });
      s.once("error", (err) => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        try { s.destroy(); } catch {}
        reject(err);
      });
    });
  }

  _spawnDetachedDaemon() {
    let cmd, args;
    if (fs.existsSync(DRIVER_EXE)) {
      cmd = DRIVER_EXE;
      args = ["--daemon", STATE_DIR];
    } else if (fs.existsSync(DRIVER_DLL)) {
      cmd = "dotnet";
      args = [DRIVER_DLL, "--daemon", STATE_DIR];
    } else {
      throw new CuaError(
        "DRIVER_NOT_BUILT",
        `WinCuaDriver binary not found at ${DRIVER_EXE}. Run 'dotnet build -c Release' in ${path.join(PLUGIN_ROOT, "driver")}.`
      );
    }

    const env = { ...process.env };
    delete env.ELECTRON_RUN_AS_NODE;
    const child = spawn(cmd, args, {
      detached: true,
      stdio: "ignore",
      windowsHide: true,
      env
    });
    child.unref();
  }

  async ensureConnected() {
    if (this.sock && !this.sock.destroyed && this.sock.writable) return;
    if (this.connecting) return this.connecting;

    this.connecting = (async () => {
      let sock = null;
      try {
        sock = await this._tryConnectOnce(500);
      } catch {
        this._spawnDetachedDaemon();
        const deadline = Date.now() + 6500;
        let lastErr = null;
        while (Date.now() < deadline) {
          await new Promise((r) => setTimeout(r, 120));
          try {
            sock = await this._tryConnectOnce(600);
            break;
          } catch (e) {
            lastErr = e;
          }
        }
        if (!sock) {
          throw new CuaError("DAEMON_CONNECT_FAILED", `Failed to connect to WinCuaDaemon_v2 pipe: ${lastErr?.message || "timeout"}`);
        }
      }

      this.sock = sock;
      this.stdoutBuf = "";
      sock.setEncoding("utf8");
      sock.on("data", (chunk) => {
        this.stdoutBuf += chunk;
        let nl;
        while ((nl = this.stdoutBuf.indexOf("\n")) !== -1) {
          const line = this.stdoutBuf.slice(0, nl).trim();
          this.stdoutBuf = this.stdoutBuf.slice(nl + 1);
          if (!line) continue;
          this._handleLine(line);
        }
      });

      const onDisconnect = (reason) => {
        const err = new CuaError("DAEMON_DISCONNECTED", `Disconnected from WinCuaDaemon_v2 (${reason}).`);
        for (const [, p] of this.pending) {
          clearTimeout(p.timer);
          p.reject(err);
        }
        this.pending.clear();
        if (this.sock === sock) this.sock = null;
      };
      sock.on("close", () => onDisconnect("closed"));
      sock.on("error", (e) => onDisconnect(e.message));
    })();

    try {
      await this.connecting;
    } finally {
      this.connecting = null;
    }
  }

  _handleLine(line) {
    let msg;
    try { msg = JSON.parse(line); } catch { return; }
    const entry = this.pending.get(String(msg.id));
    if (!entry) return;
    this.pending.delete(String(msg.id));
    clearTimeout(entry.timer);
    if (msg.ok) entry.resolve(msg.result);
    else {
      const e = msg.error || {};
      entry.reject(new CuaError(e.code || "DRIVER_ERROR", e.message || "Driver error", e.details));
    }
  }

  async call(method, params = {}, timeoutMs = 25000) {
    const batchCtx = activeBatchStorage.getStore();
    if (batchCtx && method !== "end_batch" && method !== "begin_batch") {
      if (batchCtx.expired) {
        throw new CuaError("BATCH_EXPIRED", `Refused ghost call '${method}' after batch ended or timed out.`);
      }
      if (batchCtx.batchToken && params && typeof params === "object") {
        params = { ...params, _batchToken: batchCtx.batchToken };
      }
    }
    await this.ensureConnected();
    const id = String(this.nextId++);
    const payload = JSON.stringify({ id, method, params }) + "\n";

    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(id);
        reject(new CuaError("DRIVER_TIMEOUT", `Daemon call '${method}' timed out after ${timeoutMs}ms.`));
      }, timeoutMs);

      this.pending.set(id, { resolve, reject, timer });
      try {
        this.sock.write(payload, "utf8");
      } catch (err) {
        clearTimeout(timer);
        this.pending.delete(id);
        reject(new CuaError("DRIVER_WRITE_FAILED", `Failed writing to daemon pipe: ${err.message}`));
      }
    });
  }

  disconnect() {
    if (this.sock && !this.sock.destroyed) {
      try { this.sock.end(); } catch {}
      try { this.sock.destroy(); } catch {}
    }
    this.sock = null;
  }
}

const activeBatchStorage = new AsyncLocalStorage();
const driver = new DaemonPipeBridge();
const ocr = new OcrBridge();
const com = new ComBridge();
const cdp = new CdpBridge();
let replState = Object.create(null);
let detectedAgentId = (process.env.WINCUA_AGENT_ID || "").trim() || "antigravity";

function normalizeNodeId(nodeOrId) {
  if (typeof nodeOrId === "number" && Number.isFinite(nodeOrId)) return Math.trunc(nodeOrId);
  if (typeof nodeOrId === "string") {
    const cleaned = nodeOrId.trim().replace(/^#/, "");
    const n = Number.parseInt(cleaned, 10);
    if (!Number.isNaN(n)) return n;
  }
  if (nodeOrId && typeof nodeOrId === "object" && typeof nodeOrId.id === "number") {
    return Math.trunc(nodeOrId.id);
  }
  throw new CuaError("INVALID_NODE_ID", `Expected a node ID (e.g. 14, "#14", or node object), got: ${JSON.stringify(nodeOrId)}`);
}

function isQuerySelector(obj) {
  return (
    obj &&
    typeof obj === "object" &&
    obj.id === undefined &&
    (obj.role !== undefined ||
      obj.name !== undefined ||
      obj.nameContains !== undefined ||
      obj.automationId !== undefined ||
      obj.valueContains !== undefined ||
      obj.className !== undefined)
  );
}

function createWindowHandle(hwnd, attachedImages) {
  const numHwnd = Number(hwnd);
  if (!Number.isFinite(numHwnd) || numHwnd === 0) {
    throw new CuaError("INVALID_HWND", `Invalid window handle: ${hwnd}`);
  }

  async function resolveTargetNodeId(nodeOrQuery) {
    if (isQuerySelector(nodeOrQuery)) {
      const n = await handle.findOne(nodeOrQuery);
      return n.id;
    }
    return normalizeNodeId(nodeOrQuery);
  }

  const handle = {
    hwnd: numHwnd,

    info: () => driver.call("window_info", { hwnd: numHwnd }),

    tree(opts = {}) {
      return driver.call("get_tree", {
        hwnd: numHwnd,
        maxDepth: opts.maxDepth ?? 6,
        maxNodes: opts.maxNodes ?? 300,
        interactiveOnly: Boolean(opts.interactiveOnly),
        budgetMs: opts.budgetMs ?? 1800
      });
    },

    async state(opts = {}) {
      const includeShot = Boolean(opts.includeScreenshot || opts.attachScreenshot);
      const res = await driver.call("get_window_state", {
        hwnd: numHwnd,
        maxDepth: opts.maxDepth ?? 6,
        maxNodes: opts.maxNodes ?? 250,
        interactiveOnly: opts.interactiveOnly !== false,
        budgetMs: opts.budgetMs ?? 1500,
        includeDialogs: opts.includeDialogs !== false,
        includeScreenshot: includeShot,
        diffOnly: Boolean(opts.diffOnly),
        forceRefresh: Boolean(opts.forceRefresh),
        roiDiff: Boolean(opts.roiDiff)
      });
      if (includeShot && res?.screenshot?.base64) {
        attachedImages.push({ mimeType: res.screenshot.mimeType || "image/jpeg", data: res.screenshot.base64, path: res.screenshot.path });
        const { base64, ...meta } = res.screenshot;
        res.screenshot = meta;
      }
      return res;
    },

    inspectDialog(opts = {}) {
      return driver.call("inspect_dialog", {
        hwnd: numHwnd,
        useCache: opts.useCache !== false
      });
    },

    clickDialogButton(buttonRegex = null, opts = {}) {
      const pattern = buttonRegex instanceof RegExp ? buttonRegex.source : (buttonRegex ? String(buttonRegex) : null);
      return driver.call("click_dialog_button", {
        hwnd: numHwnd,
        buttonRegex: pattern,
        fallbackFirst: Boolean(opts.fallbackFirst),
        force: Boolean(opts.force)
      });
    },

    enterGhostMode(opts = {}) {
      return driver.call("ghost_enter", {
        hwnd: numHwnd,
        alpha: typeof opts.alpha === "number" ? opts.alpha : 1,
        clickThrough: opts.clickThrough !== false
      });
    },

    exitGhostMode: () => driver.call("ghost_exit", { hwnd: numHwnd }),

    wakeAccessibility: () => driver.call("wake_accessibility", { hwnd: numHwnd }),

    benchmarkCapture: (opts = {}) =>
      driver.call("benchmark_capture", { hwnd: numHwnd, frames: Number(opts.frames) || 30 }, 45000),

    async find(query = {}) {
      const res = await driver.call("find_nodes", {
        hwnd: numHwnd,
        role: query.role ?? null,
        name: query.name ?? null,
        nameContains: query.nameContains ?? null,
        automationId: query.automationId ?? null,
        valueContains: query.valueContains ?? null,
        className: query.className ?? null,
        refresh: Boolean(query.refresh)
      });
      return res.nodes || [];
    },

    async findOne(query = {}) {
      const nodes = await handle.find(query);
      if (!nodes.length) {
        throw new CuaError("NODE_NOT_FOUND", `No node matched query ${JSON.stringify(query)} in window ${numHwnd}.`);
      }
      return nodes[0];
    },

    async waitFor(query = {}, timeoutMs = 5000, intervalMs = 60) {
      const deadline = Date.now() + Math.max(100, timeoutMs);
      while (true) {
        const nodes = await handle.find({ ...query, refresh: true });
        if (nodes.length > 0) return nodes[0];
        if (Date.now() >= deadline) {
          throw new CuaError("WAIT_TIMEOUT", `Timed out after ${timeoutMs}ms waiting for ${JSON.stringify(query)}.`);
        }
        await new Promise((r) => setTimeout(r, Math.max(30, intervalMs)));
      }
    },

    async click(target, opts = {}) {
      const params = {
        hwnd: numHwnd,
        button: opts.button ?? "left",
        clicks: opts.clicks ?? 1,
        mode: opts.mode ?? "auto",
        force: Boolean(opts.force),
        targetHandle: opts.targetHandle ?? null,
        observationId: opts.observationId ?? null,
        allowRebind: opts.allowRebind !== false,
        verifyEffect: Boolean(opts.verifyEffect),
        selfHeal: Boolean(opts.selfHeal),
        settleMs: typeof opts.settleMs === "number" ? opts.settleMs : 0,
        returnDiff: Boolean(opts.returnDiff)
      };
      if (typeof target === "string" && target.startsWith("th_")) {
        params.targetHandle = target;
      } else if (target && typeof target === "object" && typeof target.x === "number" && typeof target.y === "number" && target.id === undefined) {
        params.x = Math.round(target.x);
        params.y = Math.round(target.y);
      } else if (target !== null && target !== undefined) {
        params.nodeId = await resolveTargetNodeId(target);
      }
      return driver.call("click", params);
    },

    act(opts = {}) {
      return driver.call("act", {
        hwnd: numHwnd,
        op: opts.op ?? "click",
        role: opts.role ?? null,
        name: opts.name ?? null,
        automationId: opts.automationId ?? null,
        text: opts.text ?? null,
        keys: opts.keys ?? null,
        verifyEffect: opts.verifyEffect !== false,
        selfHeal: opts.selfHeal !== false,
        settleMs: typeof opts.settleMs === "number" ? opts.settleMs : 80,
        returnDiff: opts.returnDiff !== false
      });
    },

    /**
     * Four-mode self-healing intent click:
     * L0 UIA3 semantic match -> L1 Chromium/Electron accessibility wake -> L2 2x offline OCR ->
     * L3 post-click WGC GPU zero-disk diff verify (auto-upgrades swallowed background click to physical click!).
     */
    async smartClick(intent, opts = {}) {
      const text = typeof intent === "string" ? intent.trim() : "";
      const selector = typeof intent === "object" && intent !== null ? intent : null;
      const expectChange = opts.expectChange !== false;
      const force = Boolean(opts.force);

      async function findViaUia() {
        if (selector) {
          const hits = await handle.find({ ...selector, refresh: true });
          return hits[0] || null;
        }
        let hits = await handle.find({ name: text, refresh: true });
        if (!hits.length) hits = await handle.find({ nameContains: text, refresh: false });
        if (!hits.length) {
          await handle.tree({ maxDepth: 6, maxNodes: 260, interactiveOnly: true, budgetMs: 1400 });
          hits = await handle.find({ nameContains: text, refresh: false });
        }
        return hits[0] || null;
      }

      let targetNode = await findViaUia();
      let woke = false;
      if (!targetNode) {
        const w = await handle.wakeAccessibility().catch(() => ({ woke: false }));
        if (w?.woke) {
          woke = true;
          await new Promise((r) => setTimeout(r, 80));
          targetNode = await findViaUia();
        }
      }

      if (targetNode) {
        const res = await handle.click(targetNode.id, { mode: opts.mode ?? "auto", force });
        if (expectChange && (opts.mode ?? "auto") === "auto") {
          const vis = await handle.waitVisualChange({ timeoutMs: 260, intervalMs: 25, minDiff: 0.004 }).catch(() => null);
          const dlgs = await handle.dialogs().catch(() => []);
          if (!vis?.changed && (!dlgs || !dlgs.length) && opts.autoUpgradePhysical !== false) {
            const up = await handle.click(targetNode.id, { mode: "physical", force });
            return { ok: true, strategy: "UIA3+SelfHealPhysical", woke, node: targetNode, click: up };
          }
          return { ok: true, strategy: "UIA3.Verified", woke, visualChanged: Boolean(vis?.changed), popupCount: dlgs?.length || 0, node: targetNode, click: res };
        }
        return { ok: true, strategy: "UIA3", woke, node: targetNode, click: res };
      }

      if (text && opts.allowOcrFallback !== false) {
        const hit = await handle.clickText(text, { mode: "physical" });
        return { ok: true, strategy: "OCR.Fallback", woke, hit };
      }
      throw new CuaError("SMART_CLICK_NOT_FOUND", `smartClick could not locate '${text || JSON.stringify(selector)}' via UIA3 or OCR.`);
    },

    async smartFill(intent, value, opts = {}) {
      const text = typeof intent === "string" ? intent.trim() : "";
      const selector = typeof intent === "object" && intent !== null ? intent : { role: "Edit", nameContains: text };
      let hits = await handle.find({ ...selector, refresh: true });
      if (!hits.length) {
        await handle.tree({ maxDepth: 6, maxNodes: 260, interactiveOnly: true, budgetMs: 1400 });
        hits = await handle.find({ ...selector, refresh: false });
      }
      if (!hits.length) throw new CuaError("NODE_NOT_FOUND", `smartFill could not locate input '${text || JSON.stringify(selector)}'.`);
      const node = hits[0];
      try {
        const res = await handle.setValue(node.id, String(value ?? ""), { verify: opts.verify !== false });
        return { ok: true, strategy: "setValue", node, res };
      } catch {
        const res = await handle.pasteText(node.id, String(value ?? ""), { clearFirst: opts.clearFirst !== false, restoreClipboard: true });
        return { ok: true, strategy: "pasteText", node, res };
      }
    },

    async toggle(node, desiredBool = null) {
      return driver.call("uia_pattern", {
        hwnd: numHwnd,
        nodeId: await resolveTargetNodeId(node),
        action: "toggle",
        desiredBool: typeof desiredBool === "boolean" ? desiredBool : null
      });
    },

    async select(node) {
      return driver.call("uia_pattern", {
        hwnd: numHwnd,
        nodeId: await resolveTargetNodeId(node),
        action: "select"
      });
    },

    async expand(node) {
      return driver.call("uia_pattern", {
        hwnd: numHwnd,
        nodeId: await resolveTargetNodeId(node),
        action: "expand"
      });
    },

    async collapse(node) {
      return driver.call("uia_pattern", {
        hwnd: numHwnd,
        nodeId: await resolveTargetNodeId(node),
        action: "collapse"
      });
    },

    async setRange(node, value) {
      return driver.call("uia_pattern", {
        hwnd: numHwnd,
        nodeId: await resolveTargetNodeId(node),
        action: "range",
        desiredNumber: Number(value)
      });
    },

    rightClick: (target, opts = {}) => handle.click(target, { ...opts, button: "right", clicks: 1 }),
    doubleClick: (target, opts = {}) => handle.click(target, { ...opts, button: "left", clicks: 2 }),

    async contextMenu(target, itemName, opts = {}) {
      await handle.rightClick(target, { mode: opts.mode ?? "physical" });
      await new Promise((r) => setTimeout(r, Math.max(120, Number(opts.waitMs) || 220)));
      const needle = String(itemName || "").trim();
      if (!needle) return { ok: true, opened: true };

      const dlgs = await handle.dialogs().catch(() => []);
      for (const cand of [...dlgs.map((d) => createWindowHandle(d.hwnd, attachedImages)), handle]) {
        try {
          await cand.tree({ maxDepth: 6, maxNodes: 200, interactiveOnly: true });
          const items = await cand.find({ role: "MenuItem", nameContains: needle });
          if (items.length) {
            await cand.click(items[0].id);
            return { ok: true, method: "UIA.MenuItem", item: items[0].name };
          }
        } catch {}
      }
      const hit = await handle.clickText(needle, { mode: "physical" });
      return { ok: true, method: "OCR.ContextMenu", item: needle, hit };
    },

    async pasteText(node, text, opts = {}) {
      const params = {
        hwnd: numHwnd,
        text: String(text ?? ""),
        clearFirst: Boolean(opts.clearFirst),
        restoreClipboard: opts.restoreClipboard !== false
      };
      if (node !== null && node !== undefined) params.nodeId = await resolveTargetNodeId(node);
      return driver.call("paste_text", params);
    },

    async pasteFiles(node, files, opts = {}) {
      const list = Array.isArray(files) ? files.map(String) : [String(files)];
      const params = {
        hwnd: numHwnd,
        files: list,
        restoreClipboard: opts.restoreClipboard !== false
      };
      if (node !== null && node !== undefined) params.nodeId = await resolveTargetNodeId(node);
      return driver.call("paste_files", params);
    },

    async drag(from, to, opts = {}) {
      async function toPoint(pt) {
        if (pt && typeof pt === "object" && typeof pt.x === "number" && typeof pt.y === "number" && pt.id === undefined) {
          return { x: Math.round(pt.x), y: Math.round(pt.y) };
        }
        const nid = await resolveTargetNodeId(pt);
        const nodes = await handle.find({});
        const hit = nodes.find((n) => n.id === nid);
        if (!hit || !hit.rect) throw new CuaError("NODE_NOT_FOUND", `Could not resolve rect for node #${nid}.`);
        return {
          x: Math.round(hit.rect.x + Math.max(1, hit.rect.width / 2)),
          y: Math.round(hit.rect.y + Math.max(1, hit.rect.height / 2))
        };
      }
      const p1 = await toPoint(from);
      const p2 = await toPoint(to);
      return driver.call("drag", {
        hwnd: numHwnd,
        fromX: p1.x,
        fromY: p1.y,
        toX: p2.x,
        toY: p2.y,
        steps: Math.max(2, Number(opts.steps) || 12),
        mode: opts.mode ?? "auto"
      });
    },

    async setValue(node, text, opts = {}) {
      const params = {
        hwnd: numHwnd,
        text: String(text ?? ""),
        verify: opts.verify !== false,
        targetHandle: opts.targetHandle ?? null,
        observationId: opts.observationId ?? null,
        allowRebind: opts.allowRebind !== false,
        settleMs: typeof opts.settleMs === "number" ? opts.settleMs : 0,
        returnDiff: Boolean(opts.returnDiff)
      };
      if (typeof node === "string" && node.startsWith("th_")) params.targetHandle = node;
      else params.nodeId = await resolveTargetNodeId(node);
      return driver.call("set_value", params);
    },

    async type(node, text, opts = {}) {
      const params = {
        hwnd: numHwnd,
        text: String(text ?? ""),
        clearFirst: Boolean(opts.clearFirst),
        mode: opts.mode ?? "auto",
        targetHandle: opts.targetHandle ?? null,
        observationId: opts.observationId ?? null,
        allowRebind: opts.allowRebind !== false,
        settleMs: typeof opts.settleMs === "number" ? opts.settleMs : 0,
        returnDiff: Boolean(opts.returnDiff)
      };
      if (typeof node === "string" && node.startsWith("th_")) params.targetHandle = node;
      else if (node !== null && node !== undefined) params.nodeId = await resolveTargetNodeId(node);
      return driver.call("type_text", params);
    },

    async getText(node) {
      return driver.call("get_text", {
        hwnd: numHwnd,
        nodeId: await resolveTargetNodeId(node)
      });
    },

    async keys(keySpec, node = null) {
      const params = { hwnd: numHwnd, keys: String(keySpec ?? "") };
      if (node !== null && node !== undefined) params.nodeId = await resolveTargetNodeId(node);
      return driver.call("send_keys", params);
    },

    async scroll(direction = "down", amount = 3, node = null) {
      const params = { hwnd: numHwnd, direction, amount };
      if (node !== null && node !== undefined) params.nodeId = await resolveTargetNodeId(node);
      return driver.call("scroll", params);
    },

    windowAction: (action) => driver.call("window_action", { hwnd: numHwnd, action }),

    move: (x, y, width, height) =>
      driver.call("move_resize", { hwnd: numHwnd, x: Math.round(x), y: Math.round(y), width: Math.round(width), height: Math.round(height) }),

    moveToMonitor: (monitorIndex = 1, snap = "center") =>
      driver.call("move_to_monitor", { hwnd: numHwnd, monitorIndex: Number(monitorIndex) || 0, snap }),

    async screenshot(opts = {}) {
      const attach = Boolean(opts.attach);
      const annotate = Boolean(opts.annotate);
      const res = await driver.call("screenshot", {
        hwnd: numHwnd,
        x: opts.x ?? null,
        y: opts.y ?? null,
        width: opts.width ?? null,
        height: opts.height ?? null,
        maxWidth: opts.maxWidth ?? 1280,
        includeBase64: attach,
        annotate,
        format: opts.format ?? "png",
        quality: typeof opts.quality === "number" ? opts.quality : 82,
        useGpu: opts.useGpu !== false,
        roiDiff: Boolean(opts.roiDiff),
        annotateMode: opts.annotateMode ?? null,
        ephemeral: typeof opts.ephemeral === "boolean" ? opts.ephemeral : null
      });
      if (attach && res.base64) {
        attachedImages.push({ mimeType: res.mimeType || "image/png", data: res.base64, path: res.path });
        const { base64, ...meta } = res;
        return meta;
      }
      return res;
    },

    // v6.0 Zero-Disk In-Process WinRT RAM OCR (~20-45ms) with automatic fallback to PowerShell worker if needed
    async ocr(opts = {}) {
      if (opts.legacyWorker !== true) {
        try {
          const nativeRes = await driver.call("ocr_window", {
            hwnd: numHwnd,
            x: opts.x ?? null,
            y: opts.y ?? null,
            width: opts.width ?? null,
            height: opts.height ?? null,
            lang: opts.lang || "auto"
          });
          if (nativeRes?.ok) return { hwnd: numHwnd, ...nativeRes };
        } catch {}
      }
      const shot = await handle.screenshot({
        x: opts.x ?? null,
        y: opts.y ?? null,
        width: opts.width ?? null,
        height: opts.height ?? null,
        maxWidth: opts.maxWidth ?? 1920,
        attach: Boolean(opts.attach),
        annotate: false
      });
      const res = await ocr.recognizeShot(shot, { lang: opts.lang || "auto", timeoutMs: opts.timeoutMs });
      return { hwnd: numHwnd, screenshotPath: shot.path, ...res };
    },

    clickText: (query, opts = {}) =>
      driver.call("click_text", {
        hwnd: numHwnd,
        query: query instanceof RegExp ? query.source : String(query || ""),
        regex: query instanceof RegExp || Boolean(opts.regex),
        occurrence: Number(opts.occurrence) || 0,
        button: opts.button || "left",
        clicks: Number(opts.clicks) || 1,
        x: opts.x ?? null,
        y: opts.y ?? null,
        width: opts.width ?? null,
        height: opts.height ?? null,
        lang: opts.lang || "auto"
      }),

    waitText: (query, opts = {}) =>
      driver.call("wait_text", {
        hwnd: numHwnd,
        query: query instanceof RegExp ? query.source : String(query || ""),
        regex: query instanceof RegExp || Boolean(opts.regex),
        timeoutMs: Number(opts.timeoutMs) || 8000,
        intervalMs: Number(opts.intervalMs) || 120,
        lang: opts.lang || "auto"
      }, (Number(opts.timeoutMs) || 8000) + 5000),

    hover: (target, opts = {}) => {
      const isNode = typeof target === "number";
      return driver.call("hover", {
        hwnd: numHwnd,
        nodeId: isNode ? target : (target?.nodeId ?? null),
        x: isNode ? null : (target?.x ?? opts.x ?? null),
        y: isNode ? null : (target?.y ?? opts.y ?? null),
        durationMs: Number(opts.durationMs) || 0
      });
    },

    drag: (x1, y1, x2, y2, opts = {}) =>
      driver.call("drag", {
        hwnd: numHwnd,
        x1: Math.round(x1),
        y1: Math.round(y1),
        x2: Math.round(x2),
        y2: Math.round(y2),
        button: opts.button || "left",
        steps: Number(opts.steps) || 16,
        durationMs: Number(opts.durationMs) || 220
      }),

    dragPath: (points, opts = {}) =>
      driver.call("drag_path", {
        hwnd: numHwnd,
        points,
        button: opts.button || "left",
        stepsPerSegment: Number(opts.stepsPerSegment) || 12,
        durationMs: Number(opts.durationMs) || 300
      }),

    mouseDown: (x, y, button = "left") => driver.call("mouse_down", { hwnd: numHwnd, x: Math.round(x), y: Math.round(y), button }),
    mouseUp: (x, y, button = "left") => driver.call("mouse_up", { hwnd: numHwnd, x: Math.round(x), y: Math.round(y), button }),
    zoom: (x, y, deltaSteps = 2) => driver.call("zoom", { hwnd: numHwnd, x: Math.round(x), y: Math.round(y), deltaSteps }),

    coach: (items, opts = {}) =>
      driver.call("coach_annotate", {
        hwnd: numHwnd,
        items: Array.isArray(items) ? items : [items],
        clearExisting: Boolean(opts.clearExisting)
      }),

    coachWaitClick: (rect, opts = {}) =>
      driver.call("coach_wait_click", {
        hwnd: numHwnd,
        x: rect?.x ?? 0,
        y: rect?.y ?? 0,
        width: rect?.width ?? 80,
        height: rect?.height ?? 40,
        timeoutMs: Number(opts.timeoutMs) || 30000,
        clearOnClick: opts.clearOnClick !== false
      }, (Number(opts.timeoutMs) || 30000) + 5000),

    burst: (actions, opts = {}) =>
      driver.call("burst", {
        hwnd: numHwnd,
        actions,
        stopOnError: opts.stopOnError !== false,
        speed: opts.speed ?? null
      }, Number(opts.timeoutMs) || 120000),

    async findText(query, opts = {}) {
      const region = opts.region || opts;
      const res = await handle.ocr({
        x: region.x ?? null,
        y: region.y ?? null,
        width: region.width ?? null,
        height: region.height ?? null,
        lang: opts.lang || "auto",
        maxWidth: opts.maxWidth ?? 1920
      });
      const isRegex = query instanceof RegExp;
      const needle = isRegex ? query : String(query || "").trim().toLowerCase();
      if (!isRegex && !needle) throw new CuaError("INVALID_ARGUMENT", "findText requires a non-empty query.");

      const matches = [];
      for (const line of res.lines || []) {
        const hay = (line.text || "").toLowerCase();
        const hitLine = isRegex ? needle.test(line.text) : hay.includes(needle);
        if (!hitLine) continue;

        let box = { x: line.x, y: line.y, width: line.width, height: line.height, cx: line.cx, cy: line.cy };
        if (!isRegex && Array.isArray(line.words) && line.words.length > 1) {
          let acc = "";
          const spans = [];
          for (const w of line.words) {
            const start = acc.length;
            acc += (w.text || "").toLowerCase();
            spans.push({ w, start, end: acc.length });
          }
          const compactNeedle = needle.replace(/\s+/g, "");
          const idx = acc.indexOf(compactNeedle);
          if (idx !== -1) {
            const endIdx = idx + compactNeedle.length;
            const hitWords = spans.filter((s) => s.end > idx && s.start < endIdx).map((s) => s.w);
            if (hitWords.length > 0) {
              const minX = Math.min(...hitWords.map((w) => w.x));
              const minY = Math.min(...hitWords.map((w) => w.y));
              const maxX = Math.max(...hitWords.map((w) => w.x + w.width));
              const maxY = Math.max(...hitWords.map((w) => w.y + w.height));
              box = {
                x: minX,
                y: minY,
                width: Math.max(1, maxX - minX),
                height: Math.max(1, maxY - minY),
                cx: Math.round((minX + maxX) / 2),
                cy: Math.round((minY + maxY) / 2)
              };
            }
          }
        }
        matches.push({ text: line.text, ...box });
      }
      return matches;
    },

    async clickText(query, opts = {}) {
      const matches = await handle.findText(query, opts);
      if (!matches.length) throw new CuaError("OCR_TEXT_NOT_FOUND", `No OCR text matched '${query}' in window ${numHwnd}.`);
      const index = Math.min(Math.max(0, Number(opts.index) || 0), matches.length - 1);
      const target = matches[index];
      const clickRes = await handle.click(
        { x: target.cx, y: target.cy },
        { button: opts.button ?? "left", clicks: opts.clicks ?? 1, mode: opts.mode ?? "physical" }
      );
      return { ok: true, matched: target, totalMatches: matches.length, click: clickRes };
    },

    async findImage(templatePath, opts = {}) {
      const region = opts.region || opts;
      return driver.call("find_image", {
        hwnd: numHwnd,
        templatePath: path.resolve(String(templatePath || "")),
        threshold: typeof opts.threshold === "number" ? opts.threshold : 0.86,
        maxMatches: Number(opts.maxMatches) || 5,
        x: region.x ?? null,
        y: region.y ?? null,
        width: region.width ?? null,
        height: region.height ?? null
      });
    },

    async clickImage(templatePath, opts = {}) {
      const res = await handle.findImage(templatePath, opts);
      if (!res.found || !res.matches?.length) {
        throw new CuaError("IMAGE_NOT_FOUND", `Template image '${templatePath}' not found in window ${numHwnd}.`);
      }
      const idx = Math.min(Math.max(0, Number(opts.index) || 0), res.matches.length - 1);
      const hit = res.matches[idx];
      const click = await handle.click(
        { x: hit.cx, y: hit.cy },
        { button: opts.button ?? "left", clicks: opts.clicks ?? 1, mode: opts.mode ?? "physical" }
      );
      return { ok: true, matched: hit, click };
    },

    async waitVisualStable(opts = {}) {
      const region = opts.region || opts;
      const timeoutMs = Math.max(300, Number(opts.timeoutMs) || 8000);
      return driver.call("wait_visual_stable", {
        hwnd: numHwnd,
        quietMs: Math.max(100, Number(opts.quietMs) || 500),
        timeoutMs,
        intervalMs: Math.max(16, Number(opts.intervalMs) || 40),
        maxDiff: typeof opts.maxDiff === "number" ? opts.maxDiff : 0.008,
        x: region.x ?? null,
        y: region.y ?? null,
        width: region.width ?? null,
        height: region.height ?? null
      }, timeoutMs + 5000);
    },

    async waitVisualChange(opts = {}) {
      const region = opts.region || opts;
      const timeoutMs = Math.max(200, Number(opts.timeoutMs) || 8000);
      return driver.call("wait_visual_change", {
        hwnd: numHwnd,
        timeoutMs,
        intervalMs: Math.max(10, Number(opts.intervalMs) || 20),
        minDiff: typeof opts.minDiff === "number" ? opts.minDiff : 0.012,
        x: region.x ?? null,
        y: region.y ?? null,
        width: region.width ?? null,
        height: region.height ?? null
      }, timeoutMs + 5000);
    },

    dialogs: () => driver.call("find_dialogs", { hwnd: numHwnd }),

    async waitDialog(timeoutMs = 5000) {
      const res = await driver.call("wait_dialog", {
        hwnd: numHwnd,
        timeoutMs: Math.max(200, Number(timeoutMs) || 5000),
        includeNewWindows: false,
        inspectDetected: false
      }, Math.max(25000, (Number(timeoutMs) || 5000) + 5000));
      if (!res?.found || !res?.window?.hwnd) {
        throw new CuaError("DIALOG_TIMEOUT", `No modal/owned dialog appeared for window ${numHwnd} within ${timeoutMs}ms.`);
      }
      return createWindowHandle(res.window.hwnd, attachedImages);
    },

    async resolveActive() {
      const res = await driver.call("resolve_active", { hwnd: numHwnd });
      return {
        switched: Boolean(res.switched),
        reason: res.reason,
        window: res.window,
        activeWindow: createWindowHandle(res.activeHwnd, attachedImages)
      };
    },

    async clickAndFollow(target, opts = {}) {
      await driver.call("snapshot_windows", {});
      const clicked = await handle.click(target, opts);
      const waitMs = Math.max(150, Number(opts.waitMs) || 1800);
      const res = await driver.call("wait_dialog", {
        hwnd: numHwnd,
        timeoutMs: waitMs,
        includeNewWindows: true,
        inspectDetected: opts.scanTree !== false
      }, Math.max(25000, waitMs + 5000));

      if (res?.found && res?.window?.hwnd) {
        const nextWin = createWindowHandle(res.window.hwnd, attachedImages);
        return {
          clicked,
          switched: true,
          elapsedMs: res.elapsedMs,
          activeWindow: nextWin,
          popupInfo: res.window,
          dialog: res.inspection ?? null,
          tree: opts.fullTree ? await nextWin.tree({ interactiveOnly: Boolean(opts.interactiveOnly) }) : null
        };
      }
      return { clicked, switched: false, elapsedMs: res?.elapsedMs ?? waitMs, activeWindow: handle, popupInfo: null, dialog: null, tree: null };
    },

    progress: (text, ratio = null) =>
      driver.call("progress", { hwnd: numHwnd, text: String(text ?? ""), ratio: typeof ratio === "number" ? ratio : null }),

    // WinCUA v7.0 FlashCore window helpers
    ril: (rilText, opts = {}) =>
      driver.call("ril_exec", {
        hwnd: numHwnd,
        ril: String(rilText ?? ""),
        coordSpace: opts.coordSpace ?? "norm1000",
        speed: opts.speed ?? null,
        stopOnError: opts.stopOnError !== false,
        dedupWindowMs: Number(opts.dedupWindowMs) || 0,
        prefetchAfter: opts.prefetchAfter !== false
      }, Number(opts.timeoutMs) || 120000),

    async deltaTiles(opts = {}) {
      const res = await driver.call("tile_delta", {
        hwnd: numHwnd,
        mode: opts.mode ?? "atlas",
        maxWidth: Number(opts.maxWidth) || 1024,
        quality: Number(opts.quality) || 72,
        resetBaseline: Boolean(opts.resetBaseline),
        fullFallbackRatio: typeof opts.fullFallbackRatio === "number" ? opts.fullFallbackRatio : 0.45,
        maxClusters: Number(opts.maxClusters) || 4
      });
      if (opts.attach && res?.delta?.atlasBase64) {
        attachedImages.push({ mimeType: "image/jpeg", data: res.delta.atlasBase64 });
      }
      return res;
    },

    pipelineNextFrame: (opts = {}) =>
      driver.call("pipeline_next_frame", {
        hwnd: numHwnd,
        deltaMode: opts.deltaMode ?? "atlas",
        maxWidth: Number(opts.maxWidth) || 1024,
        quality: Number(opts.quality) || 72,
        maxAgeMs: Number(opts.maxAgeMs) || 800,
        forceFull: Boolean(opts.forceFull),
        waitChangeMs: Number(opts.waitChangeMs) || 0
      }),

    temporalState: () => driver.call("temporal_state", { hwnd: numHwnd }),

    // WinCUA v8.0 HyperMind window helpers
    async zoomInspect(x1, y1, x2, y2, opts = {}) {
      const res = await driver.call("zoom_inspect", {
        hwnd: numHwnd,
        x1: Number(x1) || 0,
        y1: Number(y1) || 0,
        x2: Number(x2) || 1000,
        y2: Number(y2) || 1000,
        coordSpace: opts.coordSpace ?? "norm1000",
        upscale: typeof opts.upscale === "number" ? opts.upscale : 2.0,
        quality: Number(opts.quality) || 86,
        drawSubGrid: opts.drawSubGrid !== false
      });
      if (opts.attach && res?.base64) {
        attachedImages.push({ mimeType: res.mimeType || "image/jpeg", data: res.base64 });
      }
      return res;
    },

    loopStatus: () => driver.call("loop_guard_status", { hwnd: numHwnd }),
    loopReset: () => driver.call("loop_guard_reset", { hwnd: numHwnd }),

    groundVisual: (query, opts = {}) =>
      driver.call("ground_visual", {
        hwnd: numHwnd,
        query: String(query ?? ""),
        clickAfter: Boolean(opts.clickAfter),
        button: opts.button ?? "left",
        clicks: Number(opts.clicks) || 1
      }),

    invokeInterface: (name, vars = {}, opts = {}) =>
      driver.call("interface_invoke", {
        hwnd: numHwnd,
        process: opts.process ?? null,
        name: String(name ?? ""),
        vars,
        speed: opts.speed ?? null
      }, 120000)
  };

  return handle;
}

let cachedPerm = null;
let cachedPermAt = 0;

async function fetchPermissionSummary(force = false) {
  const now = Date.now();
  if (!force && cachedPerm && now - cachedPermAt < 1500) return cachedPerm;
  try {
    const st = await driver.call("status", {}, 5000);
    cachedPerm = st?.permission || { mode: "standard", allowRunCode: true, allowCom: true };
    cachedPermAt = now;
    return cachedPerm;
  } catch {
    return cachedPerm || { mode: "standard", allowRunCode: true, allowCom: true };
  }
}

function isImageMagicBytes(buf) {
  if (!Buffer.isBuffer(buf) || buf.length < 12) return false;
  // PNG
  if (buf[0] === 0x89 && buf[1] === 0x50 && buf[2] === 0x4e && buf[3] === 0x47) return true;
  // JPEG
  if (buf[0] === 0xff && buf[1] === 0xd8 && buf[2] === 0xff) return true;
  // GIF
  if (buf[0] === 0x47 && buf[1] === 0x49 && buf[2] === 0x46 && buf[3] === 0x38) return true;
  // BMP
  if (buf[0] === 0x42 && buf[1] === 0x4d) return true;
  // WEBP (RIFF....WEBP)
  if (buf[0] === 0x52 && buf[1] === 0x49 && buf[2] === 0x46 && buf[3] === 0x46 &&
      buf[8] === 0x57 && buf[9] === 0x45 && buf[10] === 0x42 && buf[11] === 0x50) return true;
  return false;
}

function isPathUnderRoot(targetPath, rootDir) {
  try {
    const fullTarget = path.resolve(targetPath).toLowerCase();
    const fullRoot = path.resolve(rootDir).toLowerCase();
    return fullTarget === fullRoot || fullTarget.startsWith(fullRoot.endsWith(path.sep) ? fullRoot : fullRoot + path.sep);
  } catch { return false; }
}

function buildCuaApi(attachedImages, controlFlags, rpcDriver = driver, perm = null) {
  const api = {
    listApps: () => rpcDriver.call("list_apps", {}),
    monitors: () => rpcDriver.call("list_monitors", {}),

    async listWindows(filter) {
      if (typeof filter === "string") {
        const all = await driver.call("list_windows", { includeMinimized: false });
        const q = filter.toLowerCase();
        return all.filter(
          (w) =>
            (w.processName && w.processName.toLowerCase().includes(q)) ||
            (w.title && w.title.toLowerCase().includes(q))
        );
      }
      const f = filter && typeof filter === "object" ? filter : {};
      return driver.call("list_windows", {
        process: f.process ?? null,
        titleContains: f.titleContains ?? null,
        includeMinimized: Boolean(f.includeMinimized)
      });
    },

    getWindow: (hwnd) => createWindowHandle(hwnd, attachedImages),

    async findWindow(filter) {
      const list = await api.listWindows(filter);
      if (!list.length) throw new CuaError("WINDOW_NOT_FOUND", `No visible window matched filter: ${JSON.stringify(filter)}`);
      return createWindowHandle(list[0].hwnd, attachedImages);
    },

    authorize: (processName, scope = "session", allow = true) =>
      driver.call("authorize", { processName, scope, allow }),

    setPolicy: (opts = {}) =>
      driver.call("set_policy", {
        requireAuthForWrite: opts.requireAuthForWrite ?? null,
        allowPhysicalFallback: opts.allowPhysicalFallback ?? null,
        stopOnLockScreen: opts.stopOnLockScreen ?? null,
        humanYieldMode: opts.humanYieldMode ?? null,
        humanResumeIdleMs: opts.humanResumeIdleMs ?? null,
        standbyAfterBatchMs: opts.standbyAfterBatchMs ?? null,
        overlayEnabled: opts.overlayEnabled ?? null,
        dangerGuardEnabled: opts.dangerGuardEnabled ?? null,
        focusPolicy: opts.focusPolicy ?? null,
        keyboardPolicy: opts.keyboardPolicy ?? null,
        pointerInputPolicy: opts.pointerInputPolicy ?? null,
        persist: opts.persist !== false
      }),

    desktopDigest: () => driver.call("desktop_digest", {}),
    elementAtPoint: (x = null, y = null) => driver.call("element_at_point", { x, y }),

    async captureMonitor(monitorIndex = 0, opts = {}) {
      const attach = Boolean(opts.attach);
      const res = await driver.call("capture_monitor", {
        monitorIndex: Number(monitorIndex) || 0,
        maxWidth: opts.maxWidth ?? 1920,
        format: opts.format ?? "jpeg",
        quality: typeof opts.quality === "number" ? opts.quality : 82,
        includeBase64: attach
      });
      if (attach && res.base64) {
        attachedImages.push({ mimeType: res.mimeType || "image/jpeg", data: res.base64, path: res.path });
        const { base64, ...meta } = res;
        return meta;
      }
      return res;
    },

    async studioUrl() {
      try {
        const res = await rpcDriver.call("mint_studio_ticket", {});
        return res?.studioUrl || null;
      } catch {
        try {
          const info = JSON.parse(fs.readFileSync(path.join(STATE_DIR, "daemon.json"), "utf8"));
          return info.studioUrl || null;
        } catch { return null; }
      }
    },

    workspace: {
      restoreAllGhostWindows: () => driver.call("ghost_restore_all", {})
    },

    setMode: (mode = "ultimate", persist = true) =>
      driver.call("set_policy", { humanYieldMode: String(mode), persist: persist !== false }),

    emergencyStop: (reason = "脚本主动终止") =>
      driver.call("emergency_stop", { reason }),

    snapshotWindows: () => driver.call("snapshot_windows", {}),

    async waitNewWindow(opts = {}) {
      const timeoutMs = Math.max(200, Number(opts.timeoutMs) || 5000);
      const intervalMs = Math.max(40, Number(opts.intervalMs) || 80);
      const deadline = Date.now() + timeoutMs;
      while (true) {
        const newly = await driver.call("diff_new_windows", {
          ownerHwnd: Number(opts.ownerHwnd) || 0,
          process: opts.process ?? null
        });
        if (Array.isArray(newly) && newly.length > 0) return createWindowHandle(newly[0].hwnd, attachedImages);
        if (Date.now() >= deadline) throw new CuaError("WINDOW_TIMEOUT", `No new window appeared within ${timeoutMs}ms.`);
        await new Promise((r) => setTimeout(r, intervalMs));
      }
    },

    process: {
      async launch(fileName, args = "", opts = {}) {
        const launched = await driver.call("process_launch", {
          fileName: String(fileName || ""),
          arguments: String(args || ""),
          workingDir: opts.workingDir ?? null,
          stripElectron: opts.stripElectron !== false,
          enableAccessibility: Boolean(opts.enableAccessibility)
        });
        if (opts.waitWindowMs && opts.waitWindowMs > 0) {
          const deadline = Date.now() + opts.waitWindowMs;
          const procFilter = opts.processFilter || path.basename(fileName, path.extname(fileName));
          while (Date.now() < deadline) {
            const wins = await api.listWindows({ process: procFilter });
            if (wins.length) {
              return { ...launched, window: createWindowHandle(wins[0].hwnd, attachedImages), windowMeta: wins[0] };
            }
            await new Promise((r) => setTimeout(r, 150));
          }
        }
        return launched;
      },

      async launchOrFocus(filter, fileName, args = "", opts = {}) {
        const existing = await api.listWindows(filter);
        if (existing.length) {
          const win = createWindowHandle(existing[0].hwnd, attachedImages);
          await win.windowAction("restore");
          return { ok: true, launched: false, window: win, windowMeta: existing[0] };
        }
        const res = await api.process.launch(fileName, args, { ...opts, waitWindowMs: opts.waitWindowMs ?? 8000 });
        return { ok: true, launched: true, ...res };
      },

      list: (filter = null) => driver.call("process_list", { filter }),

      kill: (pidOrName) =>
        typeof pidOrName === "number"
          ? driver.call("process_kill", { pid: pidOrName })
          : driver.call("process_kill", { processName: String(pidOrName || "") })
    },

    done() {
      controlFlags.explicitFinal = true;
      return true;
    },

    status: () => driver.call("status", {}),
    progress: (text, ratio = null, hwnd = 0) =>
      driver.call("progress", { hwnd: Number(hwnd) || 0, text: String(text ?? ""), ratio: typeof ratio === "number" ? ratio : null }),

    async sleep(ms) {
      const clamped = Math.max(0, Math.min(Number(ms) || 0, 30000));
      await new Promise((r) => setTimeout(r, clamped));
    },

    attachImage(pathOrBase64) {
      if (typeof pathOrBase64 !== "string" || !pathOrBase64.trim()) return false;
      const trimmed = pathOrBase64.trim();
      if (fs.existsSync(trimmed)) {
        if (perm?.mode === "bounded") {
          const roots = [path.join(STATE_DIR, "captures"), ...(Array.isArray(perm.fileReadRoots) ? perm.fileReadRoots : [])];
          if (!roots.some((r) => isPathUnderRoot(trimmed, r))) {
            throw new CuaError("PERMISSION_DENIED_BOUNDED", `attachImage path '${trimmed}' is outside bounded file_roots.read.`);
          }
        }
        const rawBuf = fs.readFileSync(trimmed);
        if (!isImageMagicBytes(rawBuf)) {
          throw new CuaError("INVALID_IMAGE", `File '${trimmed}' is not a valid image (PNG/JPEG/GIF/BMP/WEBP).`);
        }
        const mimeType = rawBuf[0] === 0xff ? "image/jpeg" : rawBuf[0] === 0x52 ? "image/webp" : "image/png";
        attachedImages.push({ mimeType, data: rawBuf.toString("base64"), path: trimmed });
        return true;
      }
      attachedImages.push({ mimeType: "image/png", data: trimmed });
      return true;
    },

    clipboard: {
      getText: () => driver.call("clipboard_get", {}),
      setText: (text) => driver.call("clipboard_set", { text: String(text ?? "") }),
      setFiles: (files) => driver.call("clipboard_set_files", { files: Array.isArray(files) ? files.map(String) : [String(files)] })
    },

    autopilot: {
      arm(rules, opts = {}) {
        const list = (Array.isArray(rules) ? rules : [rules]).filter(Boolean).map((r) => ({
          id: r.id ?? undefined,
          process: r.process ?? undefined,
          titleRegex: r.titleRegex instanceof RegExp ? r.titleRegex.source : r.titleRegex,
          bodyRegex: r.bodyRegex instanceof RegExp ? r.bodyRegex.source : r.bodyRegex,
          buttonRegex: r.buttonRegex instanceof RegExp ? r.buttonRegex.source : r.buttonRegex,
          action: r.action ?? "clickButton",
          keys: r.keys ?? undefined,
          maxHits: typeof r.maxHits === "number" ? r.maxHits : 50,
          ttlMs: typeof r.ttlMs === "number" ? r.ttlMs : (opts.ttlMs ?? 300000)
        }));
        return driver.call("autopilot_arm", {
          rules: list,
          replace: Boolean(opts.replace),
          sweepExisting: opts.sweepExisting !== false,
          ttlMs: opts.ttlMs ?? 300000
        });
      },
      armPreset(presetName, opts = {}) {
        const ttlMs = typeof opts.ttlMs === "number" ? opts.ttlMs : 600000;
        const name = String(presetName || "").trim();
        if (name === "revitSafe") return api.apps.revit.armSafeAutoDismiss(opts);
        const presets = {
          installerNext: [
            { id: "preset-inst-next", titleRegex: "安装|向导|Setup|Install|Wizard", buttonRegex: "^(下一步|继续|我同意|同意|安装|完成|Next|I Agree|Install|Finish|OK)$", action: "clickButton", ttlMs }
          ],
          officeSafe: [
            { id: "preset-office-safe", process: "excel|winword|wps|et", bodyRegex: "兼容模式|受保护的视图|只读|更新链接|Protected View|Compatibility|Read-Only", buttonRegex: "^(确定|是|启用编辑|不更新|继续|OK|Yes|Enable Editing|Continue)$", action: "clickButton", ttlMs }
          ],
          browserNoise: [
            { id: "preset-browser-noise", process: "msedge|chrome", bodyRegex: "恢复页面|默认浏览器|Restore pages|Default browser", buttonRegex: "^(关闭|取消|暂不|以后再说|Close|Cancel|Not now)$", action: "clickButton", ttlMs }
          ]
        };
        const rules = presets[name];
        if (!rules) throw new CuaError("UNKNOWN_PRESET", `Unknown autopilot preset '${name}'. Available: revitSafe, installerNext, officeSafe, browserNoise.`);
        return api.autopilot.arm(rules, opts);
      },
      disarm: (ruleId = null) => driver.call("autopilot_disarm", { ruleId }),
      status: () => driver.call("autopilot_status", {}),
      history: (clear = false) => driver.call("autopilot_history", { clear: Boolean(clear) })
    },

    triggers: {
      add(rule = {}) {
        return driver.call("trigger_add", {
          id: rule.id ?? undefined,
          kind: rule.kind ?? "window",
          process: rule.process ?? undefined,
          pattern: rule.pattern instanceof RegExp ? rule.pattern.source : rule.pattern,
          hwnd: Number(rule.hwnd) || 0,
          x: rule.x ?? null,
          y: rule.y ?? null,
          width: rule.width ?? null,
          height: rule.height ?? null,
          minDiff: typeof rule.minDiff === "number" ? rule.minDiff : 0.015,
          intervalMs: Number(rule.intervalMs) || 150,
          maxHits: Number(rule.maxHits) || 50,
          ttlMs: Number(rule.ttlMs) || 600000
        });
      },
      remove: (id = null) => driver.call("trigger_remove", { id }),
      list: () => driver.call("trigger_list", {}),
      events: (clear = false) => driver.call("trigger_events", { clear: Boolean(clear) })
    },

    macro: {
      _dir() {
        const dir = path.join(STATE_DIR, "macros");
        fs.mkdirSync(dir, { recursive: true });
        return dir;
      },
      _path(name) {
        const safe = String(name || "").trim().replace(/[^a-zA-Z0-9_\-\u4e00-\u9fa5]/g, "_");
        if (!safe) throw new CuaError("INVALID_ARGUMENT", "Macro name is required.");
        return path.join(api.macro._dir(), `${safe}.json`);
      },
      save(name, steps, meta = {}) {
        if (!Array.isArray(steps) || !steps.length) throw new CuaError("INVALID_ARGUMENT", "Macro steps must be a non-empty array.");
        const file = api.macro._path(name);
        const doc = { name: String(name).trim(), savedAtUtc: new Date().toISOString(), description: meta.description || "", steps };
        fs.writeFileSync(file, JSON.stringify(doc, null, 2), "utf8");
        return { ok: true, name: doc.name, stepCount: steps.length, path: file };
      },
      list() {
        const dir = api.macro._dir();
        const items = fs.readdirSync(dir).filter((f) => f.endsWith(".json")).map((f) => {
          try {
            const d = JSON.parse(fs.readFileSync(path.join(dir, f), "utf8"));
            return { name: d.name || f.replace(/\.json$/, ""), stepCount: d.steps?.length || 0, description: d.description || "", savedAtUtc: d.savedAtUtc || null };
          } catch { return { name: f.replace(/\.json$/, ""), stepCount: 0 }; }
        });
        return { ok: true, count: items.length, macros: items };
      },
      get(name) {
        const file = api.macro._path(name);
        if (!fs.existsSync(file)) throw new CuaError("MACRO_NOT_FOUND", `Macro '${name}' not found.`);
        return JSON.parse(fs.readFileSync(file, "utf8"));
      },
      delete(name) {
        const file = api.macro._path(name);
        if (fs.existsSync(file)) fs.unlinkSync(file);
        return { ok: true, deleted: name };
      },
      async run(name, vars = {}) {
        const doc = api.macro.get(name);
        const sub = (v) => (typeof v === "string" ? v.replace(/\{\{(\w+)\}\}/g, (_, k) => (vars[k] !== undefined ? String(vars[k]) : "")) : v);
        const results = [];
        let curWin = null;
        for (let i = 0; i < doc.steps.length; i++) {
          const st = doc.steps[i];
          const op = String(st.op || "");
          if (op === "findWindow") {
            curWin = await api.findWindow(typeof st.filter === "string" ? sub(st.filter) : { process: sub(st.process), titleContains: sub(st.titleContains) });
            results.push({ step: i, op, hwnd: curWin.hwnd });
          } else if (op === "sleep") {
            await api.sleep(Number(st.ms) || 100);
            results.push({ step: i, op, ms: Number(st.ms) || 100 });
          } else if (op === "smartClick") {
            if (!curWin) throw new CuaError("MACRO_ERROR", "No active window before smartClick.");
            results.push({ step: i, op, res: await curWin.smartClick(sub(st.target), st.opts || {}) });
          } else if (op === "smartFill") {
            if (!curWin) throw new CuaError("MACRO_ERROR", "No active window before smartFill.");
            results.push({ step: i, op, res: await curWin.smartFill(sub(st.target), sub(st.value), st.opts || {}) });
          } else if (op === "keys") {
            if (!curWin) throw new CuaError("MACRO_ERROR", "No active window before keys.");
            results.push({ step: i, op, res: await curWin.keys(sub(st.keys)) });
          } else if (op === "waitVisualStable") {
            if (!curWin) throw new CuaError("MACRO_ERROR", "No active window before waitVisualStable.");
            results.push({ step: i, op, res: await curWin.waitVisualStable(st.opts || {}) });
          } else if (op === "clickDialogButton") {
            if (!curWin) throw new CuaError("MACRO_ERROR", "No active window before clickDialogButton.");
            results.push({ step: i, op, res: await curWin.clickDialogButton(sub(st.buttonRegex), st.opts || {}) });
          } else {
            throw new CuaError("MACRO_ERROR", `Unsupported macro op '${op}' at step ${i}.`);
          }
        }
        return { ok: true, name: doc.name, stepsExecuted: results.length, results };
      }
    },

    pip: {
      show: (hwnd, opts = {}) => driver.call("pip_control", { action: "show", hwnd: Number(hwnd), title: opts.title ?? null, zoom: opts.zoom ?? 1, force: opts.force !== false }),
      hide: () => driver.call("pip_control", { action: "hide" }),
      status: () => driver.call("pip_control", { action: "status" })
    },

    oracle: {
      status: () => driver.call("route_oracle_status", {}),
      reset: () => driver.call("route_oracle_reset", {})
    },

    recipe: {
      startRecording: (id, description = "", process = null) => driver.call("recipe_record_start", { id, description, process }),
      stopRecording: (save = true) => driver.call("recipe_record_stop", { save: Boolean(save) }),
      save: (id, steps, opts = {}) => driver.call("recipe_save", { id, steps, description: opts.description ?? "", process: opts.process ?? null }),
      list: () => driver.call("recipe_list", {}),
      get: (id) => driver.call("recipe_get", { id }),
      delete: (id) => driver.call("recipe_delete", { id }),
      run: (id, vars = {}, opts = {}) => driver.call("recipe_run", { id, vars, hwnd: opts.hwnd ?? null, surgicalScreenshotOnFail: opts.surgicalScreenshotOnFail !== false }, 90000)
    },

    // WinCUA v6.0 OmniStream APIs
    setSpeed: (preset = "fast", opts = {}) =>
      driver.call("set_speed_profile", { preset, ...opts }),

    keyDown: (key) => driver.call("key_down", { key }),
    keyUp: (key) => driver.call("key_up", { key }),
    holdKey: (key, durationMs = 300) => driver.call("hold_key", { key, durationMs }),

    burst: (actions, opts = {}) =>
      driver.call("burst", { hwnd: Number(opts.hwnd) || 0, actions, stopOnError: opts.stopOnError !== false, speed: opts.speed ?? null }, Number(opts.timeoutMs) || 180000),

    parallel: (tasks, opts = {}) =>
      driver.call("parallel_windows", { tasks }, Number(opts.timeoutMs) || 180000),

    stream: {
      start: (hwnd, opts = {}) => driver.call("stream_start", { hwnd: Number(hwnd), ...opts }),
      stop: (hwnd = 0) => driver.call("stream_stop", { hwnd: Number(hwnd) || 0 }),
      poll: (sinceSeq = 0, opts = {}) => driver.call("stream_poll", { sinceSeq: Number(sinceSeq) || 0, hwnd: Number(opts.hwnd) || 0, limit: Number(opts.limit) || 20 }),
      status: () => driver.call("stream_status", {})
    },

    audio: {
      start: (opts = {}) => driver.call("audio_start", opts),
      stop: () => driver.call("audio_stop", {}),
      poll: (sinceSeq = 0, opts = {}) => driver.call("audio_poll", { sinceSeq: Number(sinceSeq) || 0, limit: Number(opts.limit) || 20, voiceOnly: Boolean(opts.voiceOnly) }),
      status: () => driver.call("audio_status", {})
    },

    coach: {
      annotate: (items, opts = {}) => driver.call("coach_annotate", { hwnd: Number(opts.hwnd) || 0, items: Array.isArray(items) ? items : [items], clearExisting: Boolean(opts.clearExisting) }),
      clear: () => driver.call("coach_clear", {}),
      status: () => driver.call("coach_status", {})
    },

    steer: {
      push: (kind = "redirect", text = null, opts = {}) => driver.call("steer_push", { kind, text, speed: opts.speed ?? null, source: opts.source ?? "agent" }),
      poll: (consume = true) => driver.call("steer_poll", { consume: Boolean(consume) }),
      clear: () => driver.call("steer_clear", {})
    },

    os: {
      watchFile: (directory, opts = {}) => driver.call("watch_file", { directory, id: opts.id ?? null, filter: opts.filter ?? "*.*", includeSubdirectories: Boolean(opts.includeSubdirectories) }),
      unwatchFile: (id) => driver.call("unwatch_file", { id }),
      waitFile: (directory, opts = {}) => driver.call("wait_file", { directory, filter: opts.filter ?? "*.*", timeoutMs: Number(opts.timeoutMs) || 15000 }, (Number(opts.timeoutMs) || 15000) + 5000),
      watchClipboard: (enabled = true) => driver.call("watch_clipboard", { enabled: Boolean(enabled) }),
      pollEvents: (sinceSeq = 0, opts = {}) => driver.call("os_events_poll", { sinceSeq: Number(sinceSeq) || 0, kind: opts.kind ?? null, limit: Number(opts.limit) || 40 }),
      status: () => driver.call("os_events_status", {})
    },

    cdp: {
      discover: (ports) => cdp.discover(ports),
      tabs: (port = 9222) => cdp.tabs(port),
      launch: (opts = {}) => cdp.launch(opts),
      attach: (opts = {}) => cdp.attach(opts)
    },

    live: {
      run: (goal, opts = {}) => runLivePilot(driver, { goal, ...opts })
    },

    // WinCUA v7.0 FlashCore APIs
    ril: (hwnd, rilText, opts = {}) =>
      driver.call("ril_exec", {
        hwnd: Number(hwnd) || 0,
        ril: String(rilText ?? ""),
        coordSpace: opts.coordSpace ?? "norm1000",
        speed: opts.speed ?? null,
        stopOnError: opts.stopOnError !== false,
        dedupWindowMs: Number(opts.dedupWindowMs) || 0,
        prefetchAfter: opts.prefetchAfter !== false
      }, Number(opts.timeoutMs) || 120000),

    rilStream: {
      open: (hwnd, opts = {}) =>
        driver.call("ril_stream_open", {
          hwnd: Number(hwnd) || 0,
          coordSpace: opts.coordSpace ?? "norm1000",
          speed: opts.speed ?? null,
          stopOnError: Boolean(opts.stopOnError),
          dedupWindowMs: Number(opts.dedupWindowMs) || 0,
          prefetchAfter: opts.prefetchAfter !== false
        }),
      push: (sessionId, chunk, flush = false) =>
        driver.call("ril_stream_push", { sessionId, chunk: String(chunk ?? ""), flush: Boolean(flush) }),
      close: (sessionId) =>
        driver.call("ril_stream_close", { sessionId })
    },

    tileDelta: (hwnd, opts = {}) =>
      driver.call("tile_delta", {
        hwnd: Number(hwnd) || 0,
        mode: opts.mode ?? "atlas",
        maxWidth: Number(opts.maxWidth) || 1024,
        quality: Number(opts.quality) || 72,
        resetBaseline: Boolean(opts.resetBaseline),
        fullFallbackRatio: typeof opts.fullFallbackRatio === "number" ? opts.fullFallbackRatio : 0.45,
        maxClusters: Number(opts.maxClusters) || 4
      }),

    pipelinePrefetch: (hwnd, opts = {}) =>
      driver.call("pipeline_prefetch", {
        hwnd: Number(hwnd) || 0,
        deltaMode: opts.deltaMode ?? "atlas",
        maxWidth: Number(opts.maxWidth) || 1024,
        quality: Number(opts.quality) || 72,
        waitChangeMs: Number(opts.waitChangeMs) || 60
      }),

    pipelineNextFrame: (hwnd, opts = {}) =>
      driver.call("pipeline_next_frame", {
        hwnd: Number(hwnd) || 0,
        deltaMode: opts.deltaMode ?? "atlas",
        maxWidth: Number(opts.maxWidth) || 1024,
        quality: Number(opts.quality) || 72,
        maxAgeMs: Number(opts.maxAgeMs) || 800,
        forceFull: Boolean(opts.forceFull),
        waitChangeMs: Number(opts.waitChangeMs) || 0
      }),

    temporalState: (hwnd) => driver.call("temporal_state", { hwnd: Number(hwnd) || 0 }),

    // WinCUA v8.0 HyperMind APIs
    zoomInspect: (hwnd, x1, y1, x2, y2, opts = {}) =>
      driver.call("zoom_inspect", {
        hwnd: Number(hwnd) || 0,
        x1: Number(x1) || 0,
        y1: Number(y1) || 0,
        x2: Number(x2) || 1000,
        y2: Number(y2) || 1000,
        coordSpace: opts.coordSpace ?? "norm1000",
        upscale: typeof opts.upscale === "number" ? opts.upscale : 2.0,
        quality: Number(opts.quality) || 86,
        drawSubGrid: opts.drawSubGrid !== false
      }),

    loopGuard: {
      status: (hwnd = 0) => driver.call("loop_guard_status", { hwnd: Number(hwnd) || 0 }),
      reset: (hwnd = 0) => driver.call("loop_guard_reset", { hwnd: Number(hwnd) || 0 })
    },

    interfaces: {
      learn: (process, name, payload, opts = {}) =>
        driver.call("interface_learn", {
          process,
          name,
          payload,
          description: opts.description ?? "",
          kind: opts.kind ?? "ril",
          params: Array.isArray(opts.params) ? opts.params : [],
          windowClass: opts.windowClass ?? null
        }),
      list: (process = null) => driver.call("interface_list", { process }),
      invoke: (hwnd, name, vars = {}, opts = {}) =>
        driver.call("interface_invoke", { hwnd: Number(hwnd) || 0, process: opts.process ?? null, name, vars, speed: opts.speed ?? null }, 120000),
      delete: (process, name) => driver.call("interface_delete", { process, name })
    },

    grounder: {
      configure: (opts = {}) => driver.call("grounder_configure", opts),
      status: () => driver.call("grounder_status", {}),
      ground: (hwnd, query, opts = {}) =>
        driver.call("ground_visual", {
          hwnd: Number(hwnd) || 0,
          query: String(query ?? ""),
          clickAfter: Boolean(opts.clickAfter),
          button: opts.button ?? "left",
          clicks: Number(opts.clicks) || 1
        })
    },

    sanitizeScreenText: (text, opts = {}) => sanitizeScreenText(text, opts),

    async reloadDriver() {
      try { await driver.call("shutdown", {}, 3000); } catch {}
      driver.disconnect();
      await new Promise((r) => setTimeout(r, 350));
      return driver.call("ping", {});
    }
  };

  const rawCom = buildComApi(com);
  api.com = (perm?.mode === "bounded" && !perm?.allowCom)
    ? new Proxy({}, {
        get() {
          return new Proxy({}, {
            get() {
              return () => { throw new CuaError("PERMISSION_DENIED_BOUNDED", "COM automation is disabled under bounded manifest (allow.com=false)."); };
            }
          });
        }
      })
    : rawCom;
  api.apps = buildAppAdapters(api);
  api.runSteps = (steps, opts = {}) => rpcDriver.call("run_steps", { steps, ...opts }, 120000);
  api.doctor = () => rpcDriver.call("doctor", {});
  return api;
}

function safeSerialize(value) {
  try { return JSON.stringify(value, null, 2); }
  catch { return String(value); }
}

async function runCodeTool(args) {
  const code = typeof args?.code === "string" ? args.code : "";
  if (!code.trim()) {
    throw new CuaError("INVALID_ARGUMENT", "Parameter 'code' must be a non-empty JavaScript string.");
  }

  const perm = await fetchPermissionSummary(true);
  if (perm?.mode === "bounded" && !perm?.allowRunCode) {
    return {
      isError: true,
      content: [{
        type: "text",
        text: safeSerialize({
          ok: false,
          error: {
            code: "PERMISSION_DENIED_BOUNDED",
            message: "cua_run_code is disabled in bounded permission mode (node:vm is not a security boundary). Use cua_run_steps instead."
          }
        })
      }]
    };
  }

  const timeoutMs = Math.max(1000, Math.min(Number(args?.timeoutMs) || 60000, 600000));
  const targetHwnd = args?.targetHwnd ? Number(args.targetHwnd) : 0;
  const controlFlags = { explicitFinal: Boolean(args?.final) };
  const standbyMs = typeof args?.standbyMs === "number" ? Math.max(0, Math.min(args.standbyMs, 30000)) : null;
  const agentId = (typeof args?.agentId === "string" && args.agentId.trim()) ? args.agentId.trim() : detectedAgentId;

  const started = performance.now();
  const logs = [];
  const attachedImages = [];
  let batchBegun = false;
  let batchOk = false;
  const batchCtx = { expired: false, batchToken: "" };

  try {
    // Shared WinCuaDaemon FIFO queue: multiple agents queue smoothly instead of colliding with BUSY_CONCURRENT!
    const beginRes = await driver.call(
      "begin_batch",
      { hwnd: targetHwnd, agentId, queueWaitMs: Math.min(90000, timeoutMs + 30000), leaseTtlMs: timeoutMs + 15000 },
      timeoutMs + 35000
    );
    batchBegun = true;
    batchCtx.batchToken = beginRes?.batchToken || "";

    const cua = buildCuaApi(attachedImages, controlFlags, driver, perm);
    const sandbox = {
      cua,
      state: replState,
      console: {
        log: (...items) => logs.push(items.map((x) => (typeof x === "string" ? x : safeSerialize(x))).join(" ")),
        warn: (...items) => logs.push("[warn] " + items.map((x) => (typeof x === "string" ? x : safeSerialize(x))).join(" ")),
        error: (...items) => logs.push("[error] " + items.map((x) => (typeof x === "string" ? x : safeSerialize(x))).join(" "))
      },
      setTimeout,
      clearTimeout,
      URL,
      Buffer
    };

    const ctx = vm.createContext(sandbox);
    const wrapped = `(async () => {\n${code}\n})()`;
    const script = new vm.Script(wrapped, { filename: "cua_run_code.js" });

    const execPromise = activeBatchStorage.run(batchCtx, () => script.runInContext(ctx, { timeout: 5000 }));
    const result = await Promise.race([
      execPromise,
      new Promise((_, reject) =>
        setTimeout(() => {
          batchCtx.expired = true;
          reject(new CuaError("BATCH_TIMEOUT", `cua_run_code exceeded timeout of ${timeoutMs}ms.`));
        }, timeoutMs)
      )
    ]);

    batchOk = true;
    batchCtx.expired = true;
    let endInfo = null;
    if (batchBegun) {
      batchBegun = false;
      try {
        endInfo = await driver.call(
          "end_batch",
          {
            success: true,
            elapsedMs: Math.round(performance.now() - started),
            final: controlFlags.explicitFinal,
            standbyMs
          },
          5000
        );
      } catch {}
    }

    const elapsedMs = Math.round(performance.now() - started);
    const payload = {
      ok: true,
      agentId,
      elapsedMs,
      logs: logs.length ? logs : undefined,
      appearedWindows: endInfo?.appearedWindows?.length ? endInfo.appearedWindows : undefined,
      activeDialogs: endInfo?.activeDialogs?.length ? endInfo.activeDialogs : undefined,
      result: result === undefined ? null : result
    };

    const content = [{ type: "text", text: safeSerialize(payload) }];
    for (const img of attachedImages) {
      content.push({ type: "image", mimeType: img.mimeType, data: img.data });
    }
    return { content };
  } catch (err) {
    batchCtx.expired = true;
    const elapsedMs = Math.round(performance.now() - started);
    const payload = {
      ok: false,
      agentId,
      elapsedMs,
      error: {
        code: err?.code || "SCRIPT_ERROR",
        message: err?.message || String(err),
        details: err?.details ?? undefined
      },
      logs: logs.length ? logs : undefined
    };
    return {
      isError: true,
      content: [{ type: "text", text: safeSerialize(payload) }]
    };
  } finally {
    batchCtx.expired = true;
    if (batchBegun) {
      try {
        await driver.call("end_batch", { success: batchOk, elapsedMs: Math.round(performance.now() - started), final: true }, 5000);
      } catch {}
    }
  }
}

async function runStepsTool(args) {
  const steps = Array.isArray(args?.steps) ? args.steps : null;
  if (!steps || !steps.length) {
    throw new CuaError("INVALID_ARGUMENT", "Parameter 'steps' must be a non-empty array of step objects.");
  }
  const res = await driver.call(
    "run_steps",
    {
      steps,
      targetHwnd: args?.targetHwnd ? Number(args.targetHwnd) : 0,
      stopOnError: args?.stopOnError !== false,
      final: args?.final !== false,
      agentId: (typeof args?.agentId === "string" && args.agentId.trim()) ? args.agentId.trim() : detectedAgentId
    },
    Math.max(5000, Math.min(Number(args?.timeoutMs) || 60000, 180000))
  );
  return { content: [{ type: "text", text: safeSerialize(res) }] };
}

async function runRilTool(args) {
  const ril = typeof args?.ril === "string" ? args.ril : "";
  if (!ril.trim()) {
    throw new CuaError("INVALID_ARGUMENT", "Parameter 'ril' must be a non-empty Hybrid RIL command string (e.g. '«a!Export» «k!Ctrl+S»').");
  }
  const res = await driver.call(
    "ril_exec",
    {
      hwnd: args?.hwnd ? Number(args.hwnd) : 0,
      ril,
      coordSpace: args?.coordSpace ?? "norm1000",
      speed: args?.speed ?? null,
      stopOnError: args?.stopOnError !== false,
      dedupWindowMs: Number(args?.dedupWindowMs) || 0,
      prefetchAfter: args?.prefetchAfter !== false
    },
    Math.max(5000, Math.min(Number(args?.timeoutMs) || 60000, 180000))
  );
  return { content: [{ type: "text", text: safeSerialize(res) }] };
}

const TOOLS = [
  {
    name: "cua_get_api_reference",
    description:
      "Return the complete WinCUA v8.0 HyperMind JavaScript & Hybrid RIL API reference (Lossless ZoomInspect «z!x1,y1,x2,y2», System1/System2 Dual-Brain SSE Live Pilot, Cold-Archive On-Demand Recall «recall!step», LoopGuard Stagnant-State Breaker, Prompt Injection Boundary Shield, Agent-S4-style Evolving InterfaceForge, Pluggable Tier-5 Local Grounder «g!desc», plus full v7.0 FlashCore & v6.0 OmniStream).",
    inputSchema: { type: "object", properties: {}, additionalProperties: false }
  },
  {
    name: "cua_run_ril",
    description:
      "Execute ultra-compact WinCUA v8.0 HyperMind Hybrid RIL commands directly inside WinCuaDriver (4-9 tokens/action vs 50+ JSON tokens, zero VM overhead). Supports «c!x,y», «c!#14», «a!Export», «o!OK», «g!IconDesc» (Tier-5 local grounder), «z!x1,y1,x2,y2» (lossless high-res zoom inspect), «recall!step», «t!\"text\"», «k!Ctrl+S», «d!x1,y1>x2,y2», «s!-3», «w!250», «done!msg» with automatic 2D prefetch, TemporalGuard & LoopGuard.",
    inputSchema: {
      type: "object",
      properties: {
        hwnd: { type: "integer", description: "Target window handle (HWND)." },
        ril: { type: "string", description: "Compact Hybrid RIL command string, e.g. '«c!#14» «t!\"hello\"» «k!Enter»'." },
        coordSpace: { type: "string", enum: ["norm1000", "pixel"], description: "Coordinate space for x,y commands (default 'norm1000')." },
        speed: { type: "string", enum: ["demo", "normal", "fast", "hyper"], description: "Optional temporary speed profile override." },
        stopOnError: { type: "boolean", description: "Stop on first failing RIL command (default true)." },
        dedupWindowMs: { type: "integer", description: "Optional OS-lag duplicate-click dedup window in ms (default 0)." },
        prefetchAfter: { type: "boolean", description: "Trigger background 2D Multi-Tile Delta prefetch immediately after execution (default true)." },
        timeoutMs: { type: "integer", description: "Execution timeout in ms." }
      },
      required: ["hwnd", "ril"],
      additionalProperties: false
    }
  },
  {
    name: "cua_run_code",
    description:
      "Execute a multi-step async JavaScript batch script against Windows desktop apps via WinCUA v6.0 OmniStream Unrestricted Kernel (`cua` API + persistent `state`). Supports Always-Warm <1ms `cua.stream` + `cua.audio` + `cua.live` pilot, zero-disk RAM WinRT OCR (`win.ocr`/`win.clickText`), `cua.cdp` direct Chrome/Edge/Electron/WebView2 DOM bridge, `cua.burst` / `cua.parallel` / `cua.setSpeed('hyper')`, semantic-locked `cua.coach` on-screen annotations, `cua.steer` live redirection, Double-Esc atomic stop, `win.act` causal self-healing + RouteOracle, Shadow UI Graph, `roiDiff` + SoM/grid, 12 FPS `cua.pip`, 0-Token `cua.recipe`, `cua.os` file/clipboard reactor, COM, and unrestricted 8 app adapters.",
    inputSchema: {
      type: "object",
      properties: {
        code: { type: "string", description: "Async JavaScript body using global `cua` and persistent `state`. Use `return ...` for structured output." },
        targetHwnd: { type: "integer", description: "Optional primary target window handle (HWND)." },
        timeoutMs: { type: "integer", description: "Execution timeout in milliseconds (default 60000, max 600000)." },
        final: { type: "boolean", description: "Set true on the final step to fade out the HUD immediately (360ms)." },
        standbyMs: { type: "integer", description: "Optional override for post-batch standby glow duration in ms (0..30000)." },
        agentId: { type: "string", description: "Optional caller agent label shown on HUD island (auto-detected if omitted)." }
      },
      required: ["code"],
      additionalProperties: false
    }
  },
  {
    name: "cua_run_steps",
    description:
      "Execute a declarative, zero-VM batch of desktop actions (find_window, get_window_state, act, click, click_text, drag, hover, set_value, type_text, send_keys, click_dialog_button, wait_visual_stable, screenshot, coach_annotate, pip_control, sleep) directly inside WinCuaDaemon v6.0.",
    inputSchema: {
      type: "object",
      properties: {
        steps: {
          type: "array",
          description: "Ordered list of declarative step objects, each with 'op' (e.g. 'find_window', 'act', 'click', 'click_text', 'set_value', 'get_window_state', 'sleep') and parameters.",
          items: { type: "object" }
        },
        targetHwnd: { type: "integer", description: "Optional initial target window handle." },
        stopOnError: { type: "boolean", description: "Stop on first failing step (default true)." },
        final: { type: "boolean", description: "Fade HUD on completion (default true)." },
        timeoutMs: { type: "integer", description: "Overall execution timeout in ms." },
        agentId: { type: "string", description: "Optional agent label for HUD and virtual cursor." }
      },
      required: ["steps"],
      additionalProperties: false
    }
  },
  {
    name: "cua_reset",
    description: "Reset persistent REPL `state`, clear Shadow UI Graph / UIA caches, hide PiP/Coach, clear steer queue & paused/stopped flags, and release stale batch locks.",
    inputSchema: { type: "object", properties: {}, additionalProperties: false }
  },
  {
    name: "cua_status",
    description: "Inspect shared WinCuaDaemon v6.0 OmniStream health, UIA 3.0 / WGC GPU / Stream / Audio / NativeOCR status, active SpeedProfile, admin elevation (`isElevated`), multi-agent queue status, monitors, and optionally visible windows.",
    inputSchema: {
      type: "object",
      properties: {
        includeWindows: { type: "boolean", description: "If true, also include visible top-level windows." }
      },
      additionalProperties: false
    }
  },
  {
    name: "cua_authorize",
    description: "Grant or revoke write-operation authorization for a Windows process name (e.g. 'notepad.exe' or 'acad').",
    inputSchema: {
      type: "object",
      properties: {
        processName: { type: "string", description: "Executable or process name." },
        scope: { type: "string", enum: ["session", "persistent"], description: "'session' or 'persistent'." },
        allow: { type: "boolean", description: "True to authorize (default), false to revoke." }
      },
      required: ["processName"],
      additionalProperties: false
    }
  }
];

async function handleToolCall(name, args) {
  try {
    switch (name) {
      case "cua_get_api_reference":
        return { content: [{ type: "text", text: CUA_API_REFERENCE }] };

      case "cua_run_code":
        return runCodeTool(args || {});

      case "cua_run_steps":
        return runStepsTool(args || {});

      case "cua_run_ril":
        return runRilTool(args || {});

      case "cua_reset": {
        replState = Object.create(null);
        const res = await driver.call("reset", {});
        return { content: [{ type: "text", text: safeSerialize({ ok: true, driver: res, replStateCleared: true }) }] };
      }

      case "cua_status": {
        const status = await driver.call("status", {});
        const out = { ok: true, mcpPid: process.pid, agentId: detectedAgentId, ...status };
        if (args?.includeWindows) {
          out.windows = await driver.call("list_windows", { includeMinimized: false });
        }
        return { content: [{ type: "text", text: safeSerialize(out) }] };
      }

      case "cua_authorize": {
        const res = await driver.call("authorize", {
          processName: args?.processName ?? "",
          scope: args?.scope ?? "session",
          allow: args?.allow !== false
        });
        return { content: [{ type: "text", text: safeSerialize({ ok: true, ...res }) }] };
      }

      default:
        return {
          isError: true,
          content: [{ type: "text", text: safeSerialize({ ok: false, error: { code: "UNKNOWN_TOOL", message: `Unknown tool: ${name}` } }) }]
        };
    }
  } catch (err) {
    return {
      isError: true,
      content: [{
        type: "text",
        text: safeSerialize({
          ok: false,
          error: { code: err?.code || "TOOL_ERROR", message: err?.message || String(err), details: err?.details ?? undefined }
        })
      }]
    };
  }
}

// --- Dual-mode MCP stdio transport (NDJSON & Content-Length framing) ---
let transportMode = "ndjson";

function sendMessage(msg) {
  const body = JSON.stringify(msg);
  if (transportMode === "lsp") {
    const header = `Content-Length: ${Buffer.byteLength(body, "utf8")}\r\n\r\n`;
    process.stdout.write(header + body, "utf8");
  } else {
    process.stdout.write(body + "\n", "utf8");
  }
}

async function handleRpc(req) {
  if (!req || typeof req !== "object") return;
  const hasId = Object.prototype.hasOwnProperty.call(req, "id") && req.id !== undefined && req.id !== null;
  const { id, method, params } = req;

  try {
    if (method === "initialize") {
      const clientVersion = typeof params?.protocolVersion === "string" ? params.protocolVersion : "2024-11-05";
      if (!process.env.WINCUA_AGENT_ID && typeof params?.clientInfo?.name === "string" && params.clientInfo.name.trim()) {
        detectedAgentId = params.clientInfo.name.trim().slice(0, 24);
      }
      if (hasId) {
        sendMessage({
          jsonrpc: "2.0",
          id,
          result: {
            protocolVersion: clientVersion,
            capabilities: { tools: {} },
            serverInfo: { name: "win-cua", version: "8.0.0" }
          }
        });
      }
      return;
    }

    if (method === "notifications/initialized" || method === "notifications/cancelled") return;
    if (method === "ping") { if (hasId) sendMessage({ jsonrpc: "2.0", id, result: {} }); return; }
    if (method === "tools/list") { if (hasId) sendMessage({ jsonrpc: "2.0", id, result: { tools: TOOLS } }); return; }

    if (method === "tools/call") {
      const toolRes = await handleToolCall(params?.name, params?.arguments || {});
      if (hasId) sendMessage({ jsonrpc: "2.0", id, result: toolRes });
      return;
    }

    if (hasId) sendMessage({ jsonrpc: "2.0", id, error: { code: -32601, message: `Method not found: ${method}` } });
  } catch (err) {
    if (hasId) sendMessage({ jsonrpc: "2.0", id, error: { code: -32000, message: err?.message || String(err) } });
  }
}

let inBuf = Buffer.alloc(0);

function drainBuffer() {
  while (inBuf.length > 0) {
    let start = 0;
    while (start < inBuf.length && (inBuf[start] === 0x0d || inBuf[start] === 0x0a || inBuf[start] === 0x20 || inBuf[start] === 0x09)) start++;
    if (start > 0) {
      inBuf = inBuf.subarray(start);
      if (inBuf.length === 0) break;
    }

    const prefix = inBuf.subarray(0, Math.min(inBuf.length, 24)).toString("ascii");
    if (/^Content-Length:/i.test(prefix)) {
      transportMode = "lsp";
      const headerEnd = inBuf.indexOf("\r\n\r\n");
      if (headerEnd === -1) break;
      const headerStr = inBuf.subarray(0, headerEnd).toString("ascii");
      const m = headerStr.match(/Content-Length:\s*(\d+)/i);
      if (!m) { inBuf = inBuf.subarray(headerEnd + 4); continue; }
      const len = Number.parseInt(m[1], 10);
      const total = headerEnd + 4 + len;
      if (inBuf.length < total) break;
      const jsonStr = inBuf.subarray(headerEnd + 4, total).toString("utf8");
      inBuf = inBuf.subarray(total);
      try { handleRpc(JSON.parse(jsonStr)); } catch {}
      continue;
    }

    const nl = inBuf.indexOf(0x0a);
    if (nl === -1) break;
    const line = inBuf.subarray(0, nl).toString("utf8").trim();
    inBuf = inBuf.subarray(nl + 1);
    if (!line) continue;
    try { handleRpc(JSON.parse(line)); } catch {}
  }
}

process.stdin.on("data", (chunk) => {
  inBuf = Buffer.concat([inBuf, Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk, "utf8")]);
  drainBuffer();
});

function cleanupAndExit() {
  ocr.shutdown();
  com.shutdown();
  cdp.shutdown();
  driver.disconnect(); // NOTE: disconnect only — keep shared WinCuaDaemon alive for other agents!
  process.exit(0);
}

process.stdin.on("end", cleanupAndExit);
process.on("SIGINT", cleanupAndExit);
process.on("SIGTERM", cleanupAndExit);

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

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const PLUGIN_ROOT = path.resolve(__dirname, "..");
const STATE_DIR = path.join(PLUGIN_ROOT, "state");
const DRIVER_EXE = path.join(PLUGIN_ROOT, "driver", "bin", "Release", "net9.0-windows", "WinCuaDriver.exe");
const DRIVER_DLL = path.join(PLUGIN_ROOT, "driver", "bin", "Release", "net9.0-windows", "WinCuaDriver.dll");
const PIPE_PATH = "\\\\.\\pipe\\WinCuaDaemon_v2";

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

const driver = new DaemonPipeBridge();
const ocr = new OcrBridge();
const com = new ComBridge();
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
        diffOnly: Boolean(opts.diffOnly)
      });
      if (includeShot && res?.screenshot?.base64) {
        attachedImages.push({ mimeType: "image/png", data: res.screenshot.base64, path: res.screenshot.path });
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
        fallbackFirst: Boolean(opts.fallbackFirst)
      });
    },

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
        mode: opts.mode ?? "auto"
      };
      if (target && typeof target === "object" && typeof target.x === "number" && typeof target.y === "number" && target.id === undefined) {
        params.x = Math.round(target.x);
        params.y = Math.round(target.y);
      } else {
        params.nodeId = await resolveTargetNodeId(target);
      }
      return driver.call("click", params);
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
      return driver.call("set_value", {
        hwnd: numHwnd,
        nodeId: await resolveTargetNodeId(node),
        text: String(text ?? ""),
        verify: opts.verify !== false
      });
    },

    async type(node, text, opts = {}) {
      const params = {
        hwnd: numHwnd,
        text: String(text ?? ""),
        clearFirst: Boolean(opts.clearFirst),
        mode: opts.mode ?? "auto"
      };
      if (node !== null && node !== undefined) params.nodeId = await resolveTargetNodeId(node);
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
        annotate
      });
      if (attach && res.base64) {
        attachedImages.push({ mimeType: "image/png", data: res.base64, path: res.path });
        const { base64, ...meta } = res;
        return meta;
      }
      return res;
    },

    async ocr(opts = {}) {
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
      const quietMs = Math.max(150, Number(opts.quietMs) || 600);
      const timeoutMs = Math.max(500, Number(opts.timeoutMs) || 8000);
      const intervalMs = Math.max(80, Number(opts.intervalMs) || 200);
      const maxDiff = typeof opts.maxDiff === "number" ? opts.maxDiff : 0.008;

      const deadline = Date.now() + timeoutMs;
      let prev = await handle.screenshot({ maxWidth: 640 });
      let stableSince = Date.now();

      while (Date.now() < deadline) {
        await new Promise((r) => setTimeout(r, intervalMs));
        const cur = await handle.screenshot({ maxWidth: 640 });
        const diff = await driver.call("compare_frames", { pathA: prev.path, pathB: cur.path });
        prev = cur;
        if (diff.diffRatio <= maxDiff) {
          if (Date.now() - stableSince >= quietMs) {
            return { ok: true, stable: true, diffRatio: diff.diffRatio, elapsedMs: Date.now() - (deadline - timeoutMs) };
          }
        } else {
          stableSince = Date.now();
        }
      }
      return { ok: false, stable: false, reason: "timeout" };
    },

    async waitVisualChange(opts = {}) {
      const timeoutMs = Math.max(400, Number(opts.timeoutMs) || 8000);
      const intervalMs = Math.max(80, Number(opts.intervalMs) || 180);
      const minDiff = typeof opts.minDiff === "number" ? opts.minDiff : 0.012;

      const baseline = await handle.screenshot({ maxWidth: 640 });
      const deadline = Date.now() + timeoutMs;
      while (Date.now() < deadline) {
        await new Promise((r) => setTimeout(r, intervalMs));
        const cur = await handle.screenshot({ maxWidth: 640 });
        const diff = await driver.call("compare_frames", { pathA: baseline.path, pathB: cur.path });
        if (diff.diffRatio >= minDiff) {
          return { ok: true, changed: true, diffRatio: diff.diffRatio, changedCells: diff.changedCells };
        }
      }
      return { ok: false, changed: false, reason: "timeout" };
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
      driver.call("progress", { hwnd: numHwnd, text: String(text ?? ""), ratio: typeof ratio === "number" ? ratio : null })
  };

  return handle;
}

function buildCuaApi(attachedImages, controlFlags) {
  const api = {
    listApps: () => driver.call("list_apps", {}),
    monitors: () => driver.call("list_monitors", {}),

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
        persist: opts.persist !== false
      }),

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
          stripElectron: opts.stripElectron !== false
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
      if (fs.existsSync(pathOrBase64)) {
        const b64 = fs.readFileSync(pathOrBase64).toString("base64");
        attachedImages.push({ mimeType: "image/png", data: b64, path: pathOrBase64 });
        return true;
      }
      attachedImages.push({ mimeType: "image/png", data: pathOrBase64.trim() });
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
      disarm: (ruleId = null) => driver.call("autopilot_disarm", { ruleId }),
      status: () => driver.call("autopilot_status", {}),
      history: (clear = false) => driver.call("autopilot_history", { clear: Boolean(clear) })
    },

    async reloadDriver() {
      try { await driver.call("shutdown", {}, 3000); } catch {}
      driver.disconnect();
      await new Promise((r) => setTimeout(r, 350));
      return driver.call("ping", {});
    }
  };

  api.com = buildComApi(com);
  api.apps = buildAppAdapters(api);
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
  const timeoutMs = Math.max(1000, Math.min(Number(args?.timeoutMs) || 30000, 120000));
  const targetHwnd = args?.targetHwnd ? Number(args.targetHwnd) : 0;
  const controlFlags = { explicitFinal: Boolean(args?.final) };
  const standbyMs = typeof args?.standbyMs === "number" ? Math.max(0, Math.min(args.standbyMs, 30000)) : null;
  const agentId = (typeof args?.agentId === "string" && args.agentId.trim()) ? args.agentId.trim() : detectedAgentId;

  const started = performance.now();
  const logs = [];
  const attachedImages = [];
  let batchBegun = false;
  let batchOk = false;

  try {
    // Shared WinCuaDaemon FIFO queue: multiple agents queue smoothly instead of colliding with BUSY_CONCURRENT!
    await driver.call("begin_batch", { hwnd: targetHwnd, agentId, queueWaitMs: Math.min(90000, timeoutMs + 30000) }, timeoutMs + 35000);
    batchBegun = true;

    const cua = buildCuaApi(attachedImages, controlFlags);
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

    const execPromise = script.runInContext(ctx, { timeout: 5000 });
    const result = await Promise.race([
      execPromise,
      new Promise((_, reject) =>
        setTimeout(() => reject(new CuaError("BATCH_TIMEOUT", `cua_run_code exceeded timeout of ${timeoutMs}ms.`)), timeoutMs)
      )
    ]);

    batchOk = true;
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
    if (batchBegun) {
      try {
        await driver.call("end_batch", { success: batchOk, elapsedMs: Math.round(performance.now() - started), final: true }, 5000);
      } catch {}
    }
  }
}

const TOOLS = [
  {
    name: "cua_get_api_reference",
    description:
      "Return the complete WinCUA v2.0 JavaScript API reference (Ultimate Mode, multi-agent shared daemon, UIA patterns, offline Chinese OCR, template image matching, COM zero-mouse Excel/CAD/Word lane, multi-monitor layout, and 8 app adapters).",
    inputSchema: { type: "object", properties: {}, additionalProperties: false }
  },
  {
    name: "cua_run_code",
    description:
      "Execute a multi-step async JavaScript batch script against Windows desktop apps via the shared WinCUA v2.0 Daemon (`cua` API + persistent `state`). Supports Ultimate Mode (immune to user mouse until user clicks HUD Stop), FIFO multi-agent queuing, offline OCR, image matching, COM zero-mouse automation, and 8 desktop app adapters.",
    inputSchema: {
      type: "object",
      properties: {
        code: { type: "string", description: "Async JavaScript body using global `cua` and persistent `state`. Use `return ...` for structured output." },
        targetHwnd: { type: "integer", description: "Optional primary target window handle (HWND)." },
        timeoutMs: { type: "integer", description: "Execution timeout in milliseconds (default 30000, max 120000)." },
        final: { type: "boolean", description: "Set true on the final step to fade out the HUD immediately (360ms)." },
        standbyMs: { type: "integer", description: "Optional override for post-batch standby glow duration in ms (0..30000)." },
        agentId: { type: "string", description: "Optional caller agent label shown on HUD island (auto-detected if omitted)." }
      },
      required: ["code"],
      additionalProperties: false
    }
  },
  {
    name: "cua_reset",
    description: "Reset persistent REPL `state`, clear UIA caches, clear any paused/stopped flags, and release stale batch locks.",
    inputSchema: { type: "object", properties: {}, additionalProperties: false }
  },
  {
    name: "cua_status",
    description: "Inspect shared WinCuaDaemon v2.0 health, Ultimate Mode state, admin elevation (`isElevated`), multi-agent queue status, monitors, and optionally visible windows.",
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
            serverInfo: { name: "win-cua", version: "2.0.0" }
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
  driver.disconnect(); // NOTE: disconnect only — keep shared WinCuaDaemon alive for other agents!
  process.exit(0);
}

process.stdin.on("end", cleanupAndExit);
process.on("SIGINT", cleanupAndExit);
process.on("SIGTERM", cleanupAndExit);

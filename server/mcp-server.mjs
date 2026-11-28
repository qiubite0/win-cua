import { spawn } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { performance } from "node:perf_hooks";
import { fileURLToPath } from "node:url";
import vm from "node:vm";
import { CUA_API_REFERENCE } from "./api-reference.mjs";

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const PLUGIN_ROOT = path.resolve(__dirname, "..");
const STATE_DIR = path.join(PLUGIN_ROOT, "state");
const DRIVER_EXE = path.join(PLUGIN_ROOT, "driver", "bin", "Release", "net9.0-windows", "WinCuaDriver.exe");
const DRIVER_DLL = path.join(PLUGIN_ROOT, "driver", "bin", "Release", "net9.0-windows", "WinCuaDriver.dll");

fs.mkdirSync(STATE_DIR, { recursive: true });

class CuaError extends Error {
  constructor(code, message, details) {
    super(message);
    this.name = "CuaError";
    this.code = code || "CUA_ERROR";
    this.details = details ?? null;
  }
}

class DriverBridge {
  constructor() {
    this.proc = null;
    this.nextId = 1;
    this.pending = new Map();
    this.stdoutBuf = "";
    this.stderrTail = [];
  }

  ensureStarted() {
    if (this.proc && !this.proc.killed && this.proc.exitCode === null) {
      return;
    }

    let cmd;
    let args;
    if (fs.existsSync(DRIVER_EXE)) {
      cmd = DRIVER_EXE;
      args = [STATE_DIR];
    } else if (fs.existsSync(DRIVER_DLL)) {
      cmd = "dotnet";
      args = [DRIVER_DLL, STATE_DIR];
    } else {
      throw new CuaError(
        "DRIVER_NOT_BUILT",
        `WinCuaDriver binary not found at ${DRIVER_EXE}. Run 'dotnet build -c Release' in ${path.join(PLUGIN_ROOT, "driver")}.`
      );
    }

    const child = spawn(cmd, args, {
      stdio: ["pipe", "pipe", "pipe"],
      windowsHide: true
    });

    this.proc = child;
    this.stdoutBuf = "";

    child.stdout.setEncoding("utf8");
    child.stdout.on("data", (chunk) => {
      this.stdoutBuf += chunk;
      let nl;
      while ((nl = this.stdoutBuf.indexOf("\n")) !== -1) {
        const line = this.stdoutBuf.slice(0, nl).trim();
        this.stdoutBuf = this.stdoutBuf.slice(nl + 1);
        if (!line) continue;
        this._handleLine(line);
      }
    });

    child.stderr.setEncoding("utf8");
    child.stderr.on("data", (chunk) => {
      this.stderrTail.push(chunk);
      if (this.stderrTail.length > 20) this.stderrTail.shift();
    });

    child.on("exit", (code, signal) => {
      const err = new CuaError(
        "DRIVER_EXITED",
        `WinCuaDriver exited unexpectedly (code=${code}, signal=${signal}). ${this.stderrTail.join("").slice(-300)}`
      );
      for (const [, p] of this.pending) {
        clearTimeout(p.timer);
        p.reject(err);
      }
      this.pending.clear();
      if (this.proc === child) {
        this.proc = null;
      }
    });

    child.on("error", (err) => {
      const wrapped = new CuaError("DRIVER_SPAWN_FAILED", `Failed to start WinCuaDriver: ${err.message}`);
      for (const [, p] of this.pending) {
        clearTimeout(p.timer);
        p.reject(wrapped);
      }
      this.pending.clear();
      if (this.proc === child) {
        this.proc = null;
      }
    });
  }

  _handleLine(line) {
    let msg;
    try {
      msg = JSON.parse(line);
    } catch {
      return;
    }
    const entry = this.pending.get(String(msg.id));
    if (!entry) return;
    this.pending.delete(String(msg.id));
    clearTimeout(entry.timer);
    if (msg.ok) {
      entry.resolve(msg.result);
    } else {
      const e = msg.error || {};
      entry.reject(new CuaError(e.code || "DRIVER_ERROR", e.message || "Driver error", e.details));
    }
  }

  call(method, params = {}, timeoutMs = 20000) {
    this.ensureStarted();
    const id = String(this.nextId++);
    const payload = JSON.stringify({ id, method, params }) + "\n";

    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(id);
        reject(new CuaError("DRIVER_TIMEOUT", `Driver call '${method}' timed out after ${timeoutMs}ms.`));
      }, timeoutMs);

      this.pending.set(id, { resolve, reject, timer });
      try {
        this.proc.stdin.write(payload, "utf8");
      } catch (err) {
        clearTimeout(timer);
        this.pending.delete(id);
        reject(new CuaError("DRIVER_WRITE_FAILED", `Failed writing to driver stdin: ${err.message}`));
      }
    });
  }

  shutdown() {
    if (this.proc && !this.proc.killed) {
      try {
        this.proc.stdin.end();
      } catch {}
      try {
        this.proc.kill();
      } catch {}
    }
    this.proc = null;
  }
}

const driver = new DriverBridge();
let batchRunning = false;
let replState = Object.create(null);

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
      obj.valueContains !== undefined)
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

    async info() {
      return driver.call("window_info", { hwnd: numHwnd });
    },

    async tree(opts = {}) {
      return driver.call("get_tree", {
        hwnd: numHwnd,
        maxDepth: opts.maxDepth ?? 8,
        maxNodes: opts.maxNodes ?? 400,
        interactiveOnly: Boolean(opts.interactiveOnly)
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

    async toggle(node) {
      return handle.click(node, { button: "left", clicks: 1, mode: "auto" });
    },

    async select(node) {
      return handle.click(node, { button: "left", clicks: 1, mode: "auto" });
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
      if (node !== null && node !== undefined) {
        params.nodeId = await resolveTargetNodeId(node);
      }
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
      if (node !== null && node !== undefined) {
        params.nodeId = await resolveTargetNodeId(node);
      }
      return driver.call("send_keys", params);
    },

    async scroll(direction = "down", amount = 3, node = null) {
      const params = { hwnd: numHwnd, direction, amount };
      if (node !== null && node !== undefined) {
        params.nodeId = await resolveTargetNodeId(node);
      }
      return driver.call("scroll", params);
    },

    async windowAction(action) {
      return driver.call("window_action", { hwnd: numHwnd, action });
    },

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

    async dialogs() {
      return driver.call("find_dialogs", { hwnd: numHwnd });
    },

    async waitDialog(timeoutMs = 5000, intervalMs = 80) {
      const deadline = Date.now() + Math.max(200, timeoutMs);
      while (true) {
        const list = await driver.call("find_dialogs", { hwnd: numHwnd });
        if (Array.isArray(list) && list.length > 0) {
          return createWindowHandle(list[0].hwnd, attachedImages);
        }
        if (Date.now() >= deadline) {
          throw new CuaError("DIALOG_TIMEOUT", `No modal/owned dialog appeared for window ${numHwnd} within ${timeoutMs}ms.`);
        }
        await new Promise((r) => setTimeout(r, Math.max(40, intervalMs)));
      }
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
      const waitMs = Math.max(200, Number(opts.waitMs) || 1800);
      const intervalMs = Math.max(40, Number(opts.intervalMs) || 80);
      const deadline = Date.now() + waitMs;

      while (Date.now() < deadline) {
        const dlgs = await driver.call("find_dialogs", { hwnd: numHwnd });
        if (Array.isArray(dlgs) && dlgs.length > 0) {
          await new Promise((r) => setTimeout(r, 45));
          const nextWin = createWindowHandle(dlgs[0].hwnd, attachedImages);
          const tree = opts.scanTree === false ? null : await nextWin.tree({ interactiveOnly: Boolean(opts.interactiveOnly) });
          return { clicked, switched: true, activeWindow: nextWin, popupInfo: dlgs[0], tree };
        }
        const newly = await driver.call("diff_new_windows", { ownerHwnd: numHwnd });
        if (Array.isArray(newly) && newly.length > 0) {
          await new Promise((r) => setTimeout(r, 45));
          const nextWin = createWindowHandle(newly[0].hwnd, attachedImages);
          const tree = opts.scanTree === false ? null : await nextWin.tree({ interactiveOnly: Boolean(opts.interactiveOnly) });
          return { clicked, switched: true, activeWindow: nextWin, popupInfo: newly[0], tree };
        }
        await new Promise((r) => setTimeout(r, intervalMs));
      }

      return { clicked, switched: false, activeWindow: handle, popupInfo: null, tree: null };
    },

    async progress(text, ratio = null) {
      return driver.call("progress", {
        hwnd: numHwnd,
        text: String(text ?? ""),
        ratio: typeof ratio === "number" ? ratio : null
      });
    }
  };

  return handle;
}

function buildCuaApi(attachedImages, controlFlags) {
  return {
    async listApps() {
      return driver.call("list_apps", {});
    },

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

    getWindow(hwnd) {
      return createWindowHandle(hwnd, attachedImages);
    },

    async findWindow(filter) {
      const list = await this.listWindows(filter);
      if (!list.length) {
        throw new CuaError("WINDOW_NOT_FOUND", `No visible window matched filter: ${JSON.stringify(filter)}`);
      }
      return createWindowHandle(list[0].hwnd, attachedImages);
    },

    async authorize(processName, scope = "session", allow = true) {
      return driver.call("authorize", { processName, scope, allow });
    },

    async setPolicy(opts = {}) {
      return driver.call("set_policy", {
        requireAuthForWrite: opts.requireAuthForWrite ?? null,
        allowPhysicalFallback: opts.allowPhysicalFallback ?? null,
        stopOnLockScreen: opts.stopOnLockScreen ?? null,
        humanYieldMode: opts.humanYieldMode ?? null,
        humanResumeIdleMs: opts.humanResumeIdleMs ?? null,
        standbyAfterBatchMs: opts.standbyAfterBatchMs ?? null,
        overlayEnabled: opts.overlayEnabled ?? null,
        persist: opts.persist !== false
      });
    },

    async snapshotWindows() {
      return driver.call("snapshot_windows", {});
    },

    async waitNewWindow(opts = {}) {
      const timeoutMs = Math.max(200, Number(opts.timeoutMs) || 5000);
      const intervalMs = Math.max(40, Number(opts.intervalMs) || 80);
      const deadline = Date.now() + timeoutMs;
      while (true) {
        const newly = await driver.call("diff_new_windows", {
          ownerHwnd: Number(opts.ownerHwnd) || 0,
          process: opts.process ?? null
        });
        if (Array.isArray(newly) && newly.length > 0) {
          return createWindowHandle(newly[0].hwnd, attachedImages);
        }
        if (Date.now() >= deadline) {
          throw new CuaError("WINDOW_TIMEOUT", `No new window appeared within ${timeoutMs}ms.`);
        }
        await new Promise((r) => setTimeout(r, intervalMs));
      }
    },

    done() {
      controlFlags.explicitFinal = true;
      return true;
    },

    async status() {
      return driver.call("status", {});
    },

    async progress(text, ratio = null, hwnd = 0) {
      return driver.call("progress", {
        hwnd: Number(hwnd) || 0,
        text: String(text ?? ""),
        ratio: typeof ratio === "number" ? ratio : null
      });
    },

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
    }
  };
}

function safeSerialize(value) {
  try {
    return JSON.stringify(value, null, 2);
  } catch {
    return String(value);
  }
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

  if (batchRunning) {
    return {
      isError: true,
      content: [
        {
          type: "text",
          text: safeSerialize({
            ok: false,
            error: {
              code: "BUSY_CONCURRENT",
              message: "Another cua_run_code batch is already running. Concurrent execution is forbidden."
            }
          })
        }
      ]
    };
  }

  batchRunning = true;
  const started = performance.now();
  const logs = [];
  const attachedImages = [];
  let batchBegun = false;
  let batchOk = false;

  try {
    await driver.call("begin_batch", { hwnd: targetHwnd }, 10000);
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
    batchRunning = false;
  }
}

const TOOLS = [
  {
    name: "cua_get_api_reference",
    description:
      "Return the complete win-cua JavaScript API reference and batch scripting guide for cua_run_code (native Windows UIA tree, background non-hijacking actions, single-window crop screenshots, safety guards).",
    inputSchema: {
      type: "object",
      properties: {},
      additionalProperties: false
    }
  },
  {
    name: "cua_run_code",
    description:
      "Execute a multi-step async JavaScript batch script locally against Windows desktop apps via the pre-bound `cua` API (native UIA tree, silent background input without moving the physical cursor, single-window screenshots, lock-screen/concurrency/human-yield guards). Prefer batching inspect -> act -> verify in one call.",
    inputSchema: {
      type: "object",
      properties: {
        code: {
          type: "string",
          description: "Async JavaScript body using global `cua` and persistent `state`. Use `return ...` to return structured results."
        },
        targetHwnd: {
          type: "integer",
          description: "Optional primary target window handle (HWND) to pre-arm the human-touch yield monitor."
        },
        timeoutMs: {
          type: "integer",
          description: "Execution timeout in milliseconds (default 30000, max 120000)."
        },
        final: {
          type: "boolean",
          description: "Set true on the final step of a workflow to fade out the rainbow glow HUD immediately (360ms). Default false keeps a gentle 4.5s standby glow for seamless multi-turn / popup follow-up."
        },
        standbyMs: {
          type: "integer",
          description: "Optional override for post-batch standby glow duration in ms (0..30000)."
        }
      },
      required: ["code"],
      additionalProperties: false
    }
  },
  {
    name: "cua_reset",
    description:
      "Reset the persistent REPL `state` object, clear cached UIA control trees, and clear any paused HUMAN_INTERVENTION flag.",
    inputSchema: {
      type: "object",
      properties: {},
      additionalProperties: false
    }
  },
  {
    name: "cua_status",
    description:
      "Inspect persistent WinCuaDriver health, Windows lock-screen state, concurrency lock state, human-yield state, and authorized/blocked application lists.",
    inputSchema: {
      type: "object",
      properties: {
        includeWindows: {
          type: "boolean",
          description: "If true, also include a summary of currently visible top-level windows."
        }
      },
      additionalProperties: false
    }
  },
  {
    name: "cua_authorize",
    description:
      "Grant or revoke write-operation authorization for a Windows process name (e.g. 'notepad.exe'). Hard security blocklist processes can never be authorized.",
    inputSchema: {
      type: "object",
      properties: {
        processName: {
          type: "string",
          description: "Executable or process name, e.g. 'notepad.exe' or 'acad'."
        },
        scope: {
          type: "string",
          enum: ["session", "persistent"],
          description: "'session' lasts until driver restart; 'persistent' is saved in state/policy.json."
        },
        allow: {
          type: "boolean",
          description: "True to authorize (default), false to revoke."
        }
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
        const out = { ok: true, mcpPid: process.pid, batchRunning, ...status };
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
      content: [
        {
          type: "text",
          text: safeSerialize({
            ok: false,
            error: {
              code: err?.code || "TOOL_ERROR",
              message: err?.message || String(err),
              details: err?.details ?? undefined
            }
          })
        }
      ]
    };
  }
}

// --- Dual-mode MCP stdio transport (newline-delimited JSON & Content-Length framing) ---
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
      if (hasId) {
        sendMessage({
          jsonrpc: "2.0",
          id,
          result: {
            protocolVersion: clientVersion,
            capabilities: { tools: {} },
            serverInfo: { name: "win-cua", version: "1.2.1" }
          }
        });
      }
      return;
    }

    if (method === "notifications/initialized" || method === "notifications/cancelled") {
      return;
    }

    if (method === "ping") {
      if (hasId) sendMessage({ jsonrpc: "2.0", id, result: {} });
      return;
    }

    if (method === "tools/list") {
      if (hasId) sendMessage({ jsonrpc: "2.0", id, result: { tools: TOOLS } });
      return;
    }

    if (method === "tools/call") {
      const toolName = params?.name;
      const toolArgs = params?.arguments || {};
      const toolRes = await handleToolCall(toolName, toolArgs);
      if (hasId) {
        sendMessage({ jsonrpc: "2.0", id, result: toolRes });
      }
      return;
    }

    if (hasId) {
      sendMessage({
        jsonrpc: "2.0",
        id,
        error: { code: -32601, message: `Method not found: ${method}` }
      });
    }
  } catch (err) {
    if (hasId) {
      sendMessage({
        jsonrpc: "2.0",
        id,
        error: { code: -32000, message: err?.message || String(err) }
      });
    }
  }
}

let inBuf = Buffer.alloc(0);

function drainBuffer() {
  while (inBuf.length > 0) {
    // Trim leading CR/LF whitespace
    let start = 0;
    while (start < inBuf.length && (inBuf[start] === 0x0d || inBuf[start] === 0x0a || inBuf[start] === 0x20 || inBuf[start] === 0x09)) {
      start++;
    }
    if (start > 0) {
      inBuf = inBuf.subarray(start);
      if (inBuf.length === 0) break;
    }

    // Check for Content-Length framing
    const prefix = inBuf.subarray(0, Math.min(inBuf.length, 24)).toString("ascii");
    if (/^Content-Length:/i.test(prefix)) {
      transportMode = "lsp";
      const headerEnd = inBuf.indexOf("\r\n\r\n");
      if (headerEnd === -1) break;
      const headerStr = inBuf.subarray(0, headerEnd).toString("ascii");
      const m = headerStr.match(/Content-Length:\s*(\d+)/i);
      if (!m) {
        inBuf = inBuf.subarray(headerEnd + 4);
        continue;
      }
      const len = Number.parseInt(m[1], 10);
      const total = headerEnd + 4 + len;
      if (inBuf.length < total) break;
      const jsonStr = inBuf.subarray(headerEnd + 4, total).toString("utf8");
      inBuf = inBuf.subarray(total);
      try {
        handleRpc(JSON.parse(jsonStr));
      } catch {}
      continue;
    }

    // Newline-delimited JSON
    const nl = inBuf.indexOf(0x0a);
    if (nl === -1) break;
    const line = inBuf.subarray(0, nl).toString("utf8").trim();
    inBuf = inBuf.subarray(nl + 1);
    if (!line) continue;
    try {
      handleRpc(JSON.parse(line));
    } catch {}
  }
}

process.stdin.on("data", (chunk) => {
  inBuf = Buffer.concat([inBuf, Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk, "utf8")]);
  drainBuffer();
});

process.stdin.on("end", () => {
  driver.shutdown();
  process.exit(0);
});

process.on("SIGINT", () => {
  driver.shutdown();
  process.exit(0);
});

process.on("SIGTERM", () => {
  driver.shutdown();
  process.exit(0);
});

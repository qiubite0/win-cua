import { spawn } from "node:child_process";
import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const DEFAULT_PLUGIN_ROOT = process.env.WINCUA_ROOT || path.resolve(__dirname, "..", "..");

export class WinCuaError extends Error {
  constructor(code, message, details = null) {
    super(`[${code}] ${message}`);
    this.name = "WinCuaError";
    this.code = code || "DRIVER_ERROR";
    this.details = details;
  }
}

export class WinHandle {
  constructor(client, hwnd) {
    this.client = client;
    this.hwnd = Number(hwnd);
  }
  info() { return this.client.call("window_info", { hwnd: this.hwnd }); }
  state(opts = {}) {
    return this.client.call("get_window_state", {
      hwnd: this.hwnd,
      diffOnly: Boolean(opts.diffOnly),
      includeDialogs: opts.includeDialogs !== false,
      includeScreenshot: Boolean(opts.includeScreenshot),
      maxDepth: opts.maxDepth ?? 6,
      maxNodes: opts.maxNodes ?? 250
    });
  }
  tree(opts = {}) {
    return this.client.call("get_tree", {
      hwnd: this.hwnd,
      maxDepth: opts.maxDepth ?? 6,
      maxNodes: opts.maxNodes ?? 300,
      interactiveOnly: Boolean(opts.interactiveOnly)
    });
  }
  async find(query = {}) {
    const res = await this.client.call("find_nodes", { hwnd: this.hwnd, ...query });
    return res?.nodes || [];
  }
  click(opts = {}) { return this.client.call("click", { hwnd: this.hwnd, ...opts }); }
  setValue(nodeId, text, verify = true) { return this.client.call("set_value", { hwnd: this.hwnd, nodeId, text, verify }); }
  typeText(text, opts = {}) { return this.client.call("type_text", { hwnd: this.hwnd, text, ...opts }); }
  sendKeys(keys, nodeId = null) { return this.client.call("send_keys", { hwnd: this.hwnd, nodeId, keys }); }
  screenshot(opts = {}) { return this.client.call("screenshot", { hwnd: this.hwnd, format: "jpeg", ...opts }); }
  enterGhostMode(opts = {}) { return this.client.call("ghost_enter", { hwnd: this.hwnd, alpha: opts.alpha ?? 1, clickThrough: opts.clickThrough !== false }); }
  exitGhostMode() { return this.client.call("ghost_exit", { hwnd: this.hwnd }); }
  waitVisualStable(opts = {}) { return this.client.call("wait_visual_stable", { hwnd: this.hwnd, ...opts }); }
}

export class WinCuaClient {
  constructor(opts = {}) {
    this.pluginRoot = opts.pluginRoot || DEFAULT_PLUGIN_ROOT;
    this.stateDir = opts.stateDir || path.join(this.pluginRoot, "state");
    this.baseUrl = opts.baseUrl ? opts.baseUrl.replace(/\/+$/, "") : null;
    this.token = opts.token || null;
    this.agentId = opts.agentId || "ts-sdk";
    this.sessionId = opts.sessionId || `ts-${crypto.randomBytes(6).toString("hex")}`;
    this.autoStart = opts.autoStart !== false;
    this.timeoutMs = opts.timeoutMs || 30000;
    this._reqId = 0;
    this._activeBatchToken = null;
  }

  _refreshConnectionInfo() {
    if (!this.baseUrl) {
      try {
        const info = JSON.parse(fs.readFileSync(path.join(this.stateDir, "daemon.json"), "utf8"));
        if (info.httpUrl) this.baseUrl = String(info.httpUrl).replace(/\/+$/, "");
      } catch {}
    }
    if (!this.baseUrl) this.baseUrl = "http://127.0.0.1:17892";
    if (!this.token) {
      try {
        this.token = fs.readFileSync(path.join(this.stateDir, "daemon-token.txt"), "utf8").trim();
      } catch {}
    }
  }

  async _isHealthy() {
    this._refreshConnectionInfo();
    try {
      const r = await fetch(`${this.baseUrl}/health`, { signal: AbortSignal.timeout(1000) });
      return r.ok;
    } catch { return false; }
  }

  async ensureReady() {
    if (await this._isHealthy()) return;
    if (!this.autoStart) throw new WinCuaError("DAEMON_OFFLINE", `WinCuaDaemon not reachable at ${this.baseUrl}`);
    const exe = path.join(this.pluginRoot, "driver", "bin", "Release", "net9.0-windows", "WinCuaDriver.exe");
    if (!fs.existsSync(exe)) throw new WinCuaError("DRIVER_NOT_BUILT", `WinCuaDriver.exe not found at ${exe}`);
    const env = { ...process.env };
    delete env.ELECTRON_RUN_AS_NODE;
    const child = spawn(exe, ["--daemon", this.stateDir], { detached: true, stdio: "ignore", windowsHide: true, env });
    child.unref();
    const deadline = Date.now() + 7000;
    while (Date.now() < deadline) {
      await new Promise((r) => setTimeout(r, 150));
      if (await this._isHealthy()) return;
    }
    throw new WinCuaError("DAEMON_CONNECT_FAILED", "Timed out waiting for WinCuaDaemon HTTP listener.");
  }

  async call(method, params = {}, timeoutMs = null) {
    if (!this.baseUrl && this.autoStart) await this.ensureReady();
    this._refreshConnectionInfo();
    this._reqId += 1;
    const payloadParams = { ...(params || {}) };
    if (this._activeBatchToken && method !== "begin_batch" && method !== "end_batch") {
      payloadParams._batchToken ??= this._activeBatchToken;
    }

    const headers = {
      "Content-Type": "application/json",
      "X-WinCua-Session": this.sessionId
    };
    if (this.token) headers.Authorization = `Bearer ${this.token}`;

    const resp = await fetch(`${this.baseUrl}/rpc`, {
      method: "POST",
      headers,
      body: JSON.stringify({ id: `ts-${this._reqId}`, method, params: payloadParams }),
      signal: AbortSignal.timeout(timeoutMs || this.timeoutMs)
    });
    const data = await resp.json();
    if (!resp.ok || !data?.ok) {
      const err = data?.error || {};
      throw new WinCuaError(err.code || `HTTP_${resp.status}`, err.message || "RPC failed", err.details);
    }
    return data.result;
  }

  async withSession(fn, opts = {}) {
    const started = Date.now();
    const res = await this.call("begin_batch", {
      hwnd: opts.hwnd || 0,
      agentId: this.agentId,
      leaseTtlMs: opts.leaseTtlMs || 60000
    });
    this._activeBatchToken = res?.batchToken || null;
    let ok = false;
    try {
      const out = await fn(this);
      ok = true;
      return out;
    } finally {
      this._activeBatchToken = null;
      try {
        await this.call("end_batch", { success: ok, elapsedMs: Date.now() - started, final: opts.final !== false }, 5000);
      } catch {}
    }
  }

  ping() { return this.call("ping"); }
  status() { return this.call("status"); }
  doctor() { return this.call("doctor"); }
  desktopDigest() { return this.call("desktop_digest"); }
  listWindows(filter = {}) { return this.call("list_windows", filter); }
  async findWindow(filter = {}) {
    const wins = await this.listWindows(filter);
    if (!wins?.length) throw new WinCuaError("WINDOW_NOT_FOUND", `No visible window matched ${JSON.stringify(filter)}`);
    return new WinHandle(this, wins[0].hwnd);
  }
  window(hwnd) { return new WinHandle(this, hwnd); }
  runSteps(steps, opts = {}) {
    return this.call("run_steps", { steps, agentId: this.agentId, stopOnError: opts.stopOnError !== false, final: opts.final !== false, targetHwnd: opts.targetHwnd || 0 }, opts.timeoutMs || 90000);
  }
  pruneCaptures(keep = 80, maxMB = 30) { return this.call("prune_captures", { keep, maxMB }); }
  restoreAllGhostWindows() { return this.call("ghost_restore_all"); }
  pipShow(hwnd, opts = {}) { return this.call("pip_control", { action: "show", hwnd, title: opts.title ?? null, zoom: opts.zoom ?? 1 }); }
  pipHide() { return this.call("pip_control", { action: "hide" }); }
  pipStatus() { return this.call("pip_control", { action: "status" }); }
  oracleStatus() { return this.call("route_oracle_status"); }
  oracleReset() { return this.call("route_oracle_reset"); }
  recipeStart(id, description = "", process = null) { return this.call("recipe_record_start", { id, description, process }); }
  recipeStop(save = true) { return this.call("recipe_record_stop", { save }); }
  recipeList() { return this.call("recipe_list"); }
  recipeRun(id, vars = {}, opts = {}) { return this.call("recipe_run", { id, vars, hwnd: opts.hwnd ?? null }, 90000); }
  recipeDelete(id) { return this.call("recipe_delete", { id }); }
  act(hwnd, opts = {}) { return this.call("act", { hwnd, ...opts }); }
  setSpeed(preset = "fast", opts = {}) { return this.call("set_speed_profile", { preset, ...opts }); }
  streamStart(hwnd, opts = {}) { return this.call("stream_start", { hwnd, ...opts }); }
  streamStop(hwnd = 0) { return this.call("stream_stop", { hwnd }); }
  streamPoll(sinceSeq = 0, opts = {}) { return this.call("stream_poll", { sinceSeq, ...opts }); }
  streamStatus() { return this.call("stream_status"); }
  audioStart(opts = {}) { return this.call("audio_start", opts); }
  audioStop() { return this.call("audio_stop"); }
  audioStatus() { return this.call("audio_status"); }
  ocrWindow(hwnd, opts = {}) { return this.call("ocr_window", { hwnd, ...opts }); }
  clickText(hwnd, query, opts = {}) { return this.call("click_text", { hwnd, query, ...opts }); }
  burst(hwnd, actions, opts = {}) { return this.call("burst", { hwnd, actions, ...opts }, 120000); }
  parallelWindows(tasks) { return this.call("parallel_windows", { tasks }, 120000); }
  coach(hwnd, items, opts = {}) { return this.call("coach_annotate", { hwnd, items: Array.isArray(items) ? items : [items], ...opts }); }
  coachClear() { return this.call("coach_clear"); }
  steerPush(kind = "redirect", text = null, opts = {}) { return this.call("steer_push", { kind, text, ...opts }); }
  watchFile(directory, opts = {}) { return this.call("watch_file", { directory, ...opts }); }
  drag(hwnd, x1, y1, x2, y2, opts = {}) { return this.call("drag", { hwnd, x1, y1, x2, y2, ...opts }); }
  rilExec(hwnd, ril, opts = {}) { return this.call("ril_exec", { hwnd, ril, ...opts }, 120000); }
  rilStreamOpen(hwnd, opts = {}) { return this.call("ril_stream_open", { hwnd, ...opts }); }
  rilStreamPush(sessionId, chunk, flush = false) { return this.call("ril_stream_push", { sessionId, chunk, flush }); }
  rilStreamClose(sessionId) { return this.call("ril_stream_close", { sessionId }); }
  tileDelta(hwnd, opts = {}) { return this.call("tile_delta", { hwnd, ...opts }); }
  pipelinePrefetch(hwnd, opts = {}) { return this.call("pipeline_prefetch", { hwnd, ...opts }); }
  pipelineNextFrame(hwnd, opts = {}) { return this.call("pipeline_next_frame", { hwnd, ...opts }); }
  temporalState(hwnd) { return this.call("temporal_state", { hwnd }); }
  zoomInspect(hwnd, x1, y1, x2, y2, opts = {}) { return this.call("zoom_inspect", { hwnd, x1, y1, x2, y2, ...opts }); }
  loopGuardStatus(hwnd = 0) { return this.call("loop_guard_status", { hwnd }); }
  loopGuardReset(hwnd = 0) { return this.call("loop_guard_reset", { hwnd }); }
  interfaceLearn(process, name, payload, opts = {}) { return this.call("interface_learn", { process, name, payload, ...opts }); }
  interfaceList(process = null) { return this.call("interface_list", { process }); }
  interfaceInvoke(hwnd, name, vars = {}, opts = {}) { return this.call("interface_invoke", { hwnd, name, vars, ...opts }, 120000); }
  interfaceDelete(process, name) { return this.call("interface_delete", { process, name }); }
  grounderConfigure(opts = {}) { return this.call("grounder_configure", opts); }
  grounderStatus() { return this.call("grounder_status"); }
  groundVisual(hwnd, query, opts = {}) { return this.call("ground_visual", { hwnd, query, ...opts }); }
}

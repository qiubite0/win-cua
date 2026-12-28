#!/usr/bin/env node
import { spawn, spawnSync } from "node:child_process";
import fs from "node:fs";
import net from "node:net";
import path from "node:path";
import { fileURLToPath } from "node:url";

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const PLUGIN_ROOT = path.resolve(__dirname, "..");
const STATE_DIR = path.join(PLUGIN_ROOT, "state");
const DRIVER_EXE = path.join(PLUGIN_ROOT, "driver", "bin", "Release", "net9.0-windows", "WinCuaDriver.exe");
const UIA_DLL = path.join(PLUGIN_ROOT, "driver", "lib", "Interop.UIAutomationClient.dll");
const MCP_SERVER = path.join(PLUGIN_ROOT, "server", "mcp-server.mjs");
const PIPE_PATH = process.env.WINCUA_PIPE_NAME
  ? (process.env.WINCUA_PIPE_NAME.startsWith("\\\\.\\pipe\\") ? process.env.WINCUA_PIPE_NAME : `\\\\.\\pipe\\${process.env.WINCUA_PIPE_NAME}`)
  : "\\\\.\\pipe\\WinCuaDaemon_v2";

function connectPipe(timeoutMs = 700) {
  return new Promise((resolve, reject) => {
    const s = net.connect(PIPE_PATH);
    let done = false;
    const t = setTimeout(() => { if (!done) { done = true; s.destroy(); reject(new Error("timeout")); } }, timeoutMs);
    s.once("connect", () => { if (!done) { done = true; clearTimeout(t); resolve(s); } });
    s.once("error", (e) => { if (!done) { done = true; clearTimeout(t); s.destroy(); reject(e); } });
  });
}

function spawnDaemon(extraArgs = []) {
  const env = { ...process.env };
  delete env.ELECTRON_RUN_AS_NODE;
  const child = spawn(DRIVER_EXE, ["--daemon", STATE_DIR, ...extraArgs], { detached: true, stdio: "ignore", windowsHide: true, env });
  child.unref();
}

async function rpc(method, params = {}, autoStart = true) {
  let sock;
  try {
    sock = await connectPipe(500);
  } catch {
    if (!autoStart) throw new Error("WinCuaDaemon_v2 is not running.");
    spawnDaemon();
    const deadline = Date.now() + 6000;
    while (Date.now() < deadline) {
      await new Promise((r) => setTimeout(r, 120));
      try { sock = await connectPipe(500); break; } catch {}
    }
    if (!sock) throw new Error("Failed to start/connect to WinCuaDaemon_v2.");
  }

  return new Promise((resolve, reject) => {
    let buf = "";
    const timer = setTimeout(() => { sock.destroy(); reject(new Error(`RPC ${method} timeout`)); }, 25000);
    sock.setEncoding("utf8");
    sock.on("data", (chunk) => {
      buf += chunk;
      const nl = buf.indexOf("\n");
      if (nl !== -1) {
        clearTimeout(timer);
        const line = buf.slice(0, nl).trim();
        sock.end();
        try {
          const msg = JSON.parse(line);
          if (msg.ok) resolve(msg.result);
          else reject(new Error(`${msg.error?.code || "ERR"}: ${msg.error?.message || "unknown"}`));
        } catch (e) { reject(e); }
      }
    });
    sock.on("error", (e) => { clearTimeout(timer); reject(e); });
    sock.write(JSON.stringify({ id: "cli-1", method, params }) + "\n", "utf8");
  });
}

function readAdminStopKey() {
  try { return fs.readFileSync(path.join(STATE_DIR, "daemon-admin.key"), "utf8").trim(); }
  catch { return ""; }
}

async function runViaMcp(code, agentId = "wincua-cli") {
  return new Promise((resolve, reject) => {
    const proc = spawn("node", [MCP_SERVER], {
      stdio: ["pipe", "pipe", "pipe"],
      windowsHide: true,
      env: { ...process.env, WINCUA_AGENT_ID: agentId }
    });
    let buf = "";
    const timer = setTimeout(() => { proc.kill(); reject(new Error("CLI run timeout")); }, 90000);
    proc.stdout.setEncoding("utf8");
    proc.stdout.on("data", (chunk) => {
      buf += chunk;
      let nl;
      while ((nl = buf.indexOf("\n")) !== -1) {
        const line = buf.slice(0, nl).trim();
        buf = buf.slice(nl + 1);
        if (!line) continue;
        try {
          const msg = JSON.parse(line);
          if (msg.id === 2) {
            clearTimeout(timer);
            proc.stdin.end();
            proc.kill();
            resolve(msg.result?.content?.[0]?.text || JSON.stringify(msg));
          }
        } catch {}
      }
    });
    proc.stdin.write(JSON.stringify({ jsonrpc: "2.0", id: 1, method: "initialize", params: { protocolVersion: "2024-11-05", capabilities: {}, clientInfo: { name: agentId, version: "4.5.0" } } }) + "\n");
    proc.stdin.write(JSON.stringify({ jsonrpc: "2.0", id: 2, method: "tools/call", params: { name: "cua_run_code", arguments: { code, final: true, agentId } } }) + "\n");
  });
}

async function runDoctor() {
  const checks = [];
  const issues = [];
  const dotnetRes = spawnSync("dotnet", ["--list-runtimes"], { encoding: "utf8", windowsHide: true });
  const hasNet9 = dotnetRes.status === 0 && /Microsoft\.WindowsDesktop\.App\s+9\./i.test(dotnetRes.stdout || "");
  checks.push({ name: "dotnet_9_desktop_runtime", ok: hasNet9 });
  if (!hasNet9) issues.push("Missing .NET 9 Windows Desktop Runtime");

  checks.push({ name: "node_runtime", ok: Number(process.versions.node.split(".")[0]) >= 18, version: process.version });
  const hasExe = fs.existsSync(DRIVER_EXE);
  checks.push({ name: "driver_binary", ok: hasExe, path: DRIVER_EXE });
  if (!hasExe) issues.push("WinCuaDriver.exe not built; run: dotnet build driver/WinCuaDriver.csproj -c Release");

  const hasUia = fs.existsSync(UIA_DLL);
  checks.push({ name: "uia3_com_interop", ok: hasUia });
  if (!hasUia) issues.push("Missing driver/lib/Interop.UIAutomationClient.dll");

  let daemonDoc = null;
  try {
    daemonDoc = await rpc("doctor", {}, true);
    checks.push({ name: "daemon_rpc", ok: true, version: daemonDoc.version, permissionMode: daemonDoc.permission?.mode });
    if (Array.isArray(daemonDoc.issues)) issues.push(...daemonDoc.issues);
  } catch (err) {
    checks.push({ name: "daemon_rpc", ok: false, error: err.message });
    issues.push(`Daemon unreachable: ${err.message}`);
  }

  console.log(JSON.stringify({
    ok: issues.length === 0,
    cliVersion: "8.0.0",
    pluginRoot: PLUGIN_ROOT,
    checks,
    daemon: daemonDoc,
    issues
  }, null, 2));
}

const [cmd, ...rest] = process.argv.slice(2);

async function main() {
  switch ((cmd || "help").toLowerCase()) {
    case "doctor":
      await runDoctor();
      break;
    case "status":
      console.log(JSON.stringify(await rpc("status"), null, 2));
      break;
    case "call": {
      const method = rest[0];
      if (!method) throw new Error("Usage: wincua call <method> [jsonParams]");
      const params = rest[1] ? JSON.parse(rest.slice(1).join(" ")) : {};
      console.log(JSON.stringify(await rpc(method, params), null, 2));
      break;
    }
    case "serve": {
      const detach = rest.includes("--detach");
      const passArgs = rest.filter((x) => x !== "--detach");
      if (detach) {
        spawnDaemon(passArgs);
        console.log(JSON.stringify({ ok: true, detached: true, args: passArgs }, null, 2));
      } else {
        const env = { ...process.env };
        delete env.ELECTRON_RUN_AS_NODE;
        const child = spawn(DRIVER_EXE, ["--daemon", STATE_DIR, ...passArgs], { stdio: "inherit", env });
        child.on("exit", (code) => process.exit(code ?? 0));
      }
      break;
    }
    case "gc": {
      const keepIdx = rest.indexOf("--keep");
      const mbIdx = rest.indexOf("--max-mb");
      const keep = keepIdx >= 0 ? Number(rest[keepIdx + 1]) || 80 : 80;
      const maxMB = mbIdx >= 0 ? Number(rest[mbIdx + 1]) || 30 : 30;
      console.log(JSON.stringify(await rpc("prune_captures", { keep, maxMB }), null, 2));
      break;
    }
    case "windows":
      console.log(JSON.stringify(await rpc("list_windows", { includeMinimized: rest.includes("--all") }), null, 2));
      break;
    case "monitors":
      console.log(JSON.stringify(await rpc("list_monitors"), null, 2));
      break;
    case "mode": {
      const target = rest[0] || "ultimate";
      console.log(JSON.stringify(await rpc("set_policy", { humanYieldMode: target, persist: true }), null, 2));
      break;
    }
    case "stop":
      console.log(JSON.stringify(await rpc("emergency_stop", { reason: "CLI wincua stop" }, false), null, 2));
      break;
    case "digest":
      console.log(JSON.stringify(await rpc("desktop_digest"), null, 2));
      break;
    case "pick": {
      const delay = Number(rest[0]) || 0;
      if (delay > 0) {
        console.error(`Move mouse onto target element... picking in ${delay}ms`);
        await new Promise((r) => setTimeout(r, delay));
      }
      console.log(JSON.stringify(await rpc("element_at_point", {}), null, 2));
      break;
    }
    case "bench": {
      const hwnd = Number(rest[0]);
      if (!hwnd) throw new Error("Usage: wincua bench <hwnd> [frames=30]");
      console.log(JSON.stringify(await rpc("benchmark_capture", { hwnd, frames: Number(rest[1]) || 30 }), null, 2));
      break;
    }
    case "ghost-restore":
      console.log(JSON.stringify(await rpc("ghost_restore_all"), null, 2));
      break;
    case "studio": {
      const ticketRes = await rpc("mint_studio_ticket", {}, true);
      if (!ticketRes?.studioUrl) throw new Error("Live Studio URL unavailable (HTTP listener not active).");
      console.log("Opening WinCUA v5.0 Live Studio (one-time 30s ticket):", ticketRes.studioUrl);
      spawn("cmd", ["/c", "start", "", ticketRes.studioUrl], { detached: true, stdio: "ignore", windowsHide: true }).unref();
      break;
    }
    case "pip": {
      const arg = (rest[0] || "status").toLowerCase();
      if (arg === "off" || arg === "hide") {
        console.log(JSON.stringify(await rpc("pip_control", { action: "hide" }), null, 2));
      } else if (arg === "status") {
        console.log(JSON.stringify(await rpc("pip_control", { action: "status" }), null, 2));
      } else {
        const hwnd = Number(arg);
        if (!hwnd) throw new Error("Usage: wincua pip <hwnd|off|status> [zoom=1..3]");
        const zoom = rest[1] ? Number(rest[1]) : 1;
        console.log(JSON.stringify(await rpc("pip_control", { action: "show", hwnd, zoom }), null, 2));
      }
      break;
    }
    case "oracle": {
      const sub = (rest[0] || "status").toLowerCase();
      if (sub === "reset") console.log(JSON.stringify(await rpc("route_oracle_reset"), null, 2));
      else console.log(JSON.stringify(await rpc("route_oracle_status"), null, 2));
      break;
    }
    case "recipe": {
      const sub = (rest[0] || "list").toLowerCase();
      if (sub === "list") {
        console.log(JSON.stringify(await rpc("recipe_list"), null, 2));
      } else if (sub === "run") {
        const id = rest[1];
        if (!id) throw new Error("Usage: wincua recipe run <id> [k=v ...]");
        const vars = {};
        for (const pair of rest.slice(2)) {
          const eq = pair.indexOf("=");
          if (eq > 0) vars[pair.slice(0, eq)] = pair.slice(eq + 1);
        }
        console.log(JSON.stringify(await rpc("recipe_run", { id, vars }), null, 2));
      } else if (sub === "delete") {
        const id = rest[1];
        if (!id) throw new Error("Usage: wincua recipe delete <id>");
        console.log(JSON.stringify(await rpc("recipe_delete", { id }), null, 2));
      } else {
        throw new Error("Usage: wincua recipe <list|run <id> [k=v...]|delete <id>>");
      }
      break;
    }
    case "macro": {
      const sub = (rest[0] || "list").toLowerCase();
      if (sub === "list") {
        console.log(await runViaMcp("return cua.macro.list()", "wincua-macro"));
      } else if (sub === "run") {
        const name = rest[1];
        if (!name) throw new Error("Usage: wincua macro run <name> [k=v ...]");
        const vars = {};
        for (const pair of rest.slice(2)) {
          const eq = pair.indexOf("=");
          if (eq > 0) vars[pair.slice(0, eq)] = pair.slice(eq + 1);
        }
        console.log(await runViaMcp(`return await cua.macro.run(${JSON.stringify(name)}, ${JSON.stringify(vars)})`, "wincua-macro"));
      } else {
        throw new Error("Usage: wincua macro <list|run <name> [k=v ...]>");
      }
      break;
    }
    case "speed": {
      const preset = rest[0] || "fast";
      console.log(JSON.stringify(await rpc("set_speed_profile", { preset, persist: rest.includes("--persist") }, true), null, 2));
      break;
    }
    case "steer": {
      const first = (rest[0] || "").toLowerCase();
      const kinds = ["redirect", "pause", "resume", "skip", "speed", "abort", "stop", "message"];
      const kind = kinds.includes(first) ? first : "redirect";
      const text = kinds.includes(first) ? rest.slice(1).join(" ") : rest.join(" ");
      console.log(JSON.stringify(await rpc("steer_push", { kind, text: text || null, speed: kind === "speed" ? text : null, source: "cli" }, true), null, 2));
      break;
    }
    case "coach": {
      const sub = (rest[0] || "status").toLowerCase();
      if (sub === "clear" || sub === "off") {
        console.log(JSON.stringify(await rpc("coach_clear", {}, true), null, 2));
      } else if (sub === "status") {
        console.log(JSON.stringify(await rpc("coach_status", {}, true), null, 2));
      } else {
        const hwnd = Number(rest[0]) || 0;
        const label = rest.slice(1).join(" ") || "点击此处";
        console.log(JSON.stringify(await rpc("coach_annotate", { hwnd, name: label, label, shape: "circle", clearExisting: true }, true), null, 2));
      }
      break;
    }
    case "stream": {
      const sub = (rest[0] || "status").toLowerCase();
      if (sub === "start") console.log(JSON.stringify(await rpc("stream_start", { hwnd: Number(rest[1]) || 0, fps: Number(rest[2]) || 15 }, true), null, 2));
      else if (sub === "stop") console.log(JSON.stringify(await rpc("stream_stop", { hwnd: Number(rest[1]) || 0 }, true), null, 2));
      else console.log(JSON.stringify(await rpc("stream_status", {}, true), null, 2));
      break;
    }
    case "ocr": {
      const hwnd = Number(rest[0]) || 0;
      if (!hwnd) throw new Error("Usage: wincua ocr <hwnd> [query]");
      if (rest[1]) console.log(JSON.stringify(await rpc("find_text", { hwnd, query: rest.slice(1).join(" ") }, true), null, 2));
      else console.log(JSON.stringify(await rpc("ocr_window", { hwnd }, true), null, 2));
      break;
    }
    case "cdp": {
      const sub = (rest[0] || "discover").toLowerCase();
      if (sub === "launch") console.log(await runViaMcp(`return await cua.cdp.launch({ port: ${Number(rest[1]) || 9222}, url: ${JSON.stringify(rest[2] || "about:blank")} })`, "wincua-cdp"));
      else console.log(await runViaMcp("return await cua.cdp.discover()", "wincua-cdp"));
      break;
    }
    case "ril": {
      const hwnd = Number(rest[0]) || 0;
      const ril = rest.slice(1).join(" ").trim();
      if (!hwnd || !ril) throw new Error('Usage: wincua ril <hwnd> "«a!Export» «k!Ctrl+S»"');
      console.log(JSON.stringify(await rpc("ril_exec", { hwnd, ril }, true), null, 2));
      break;
    }
    case "delta": {
      const hwnd = Number(rest[0]) || 0;
      if (!hwnd) throw new Error("Usage: wincua delta <hwnd> [atlas|tiles|full]");
      const mode = rest[1] || "atlas";
      console.log(JSON.stringify(await rpc("tile_delta", { hwnd, mode, resetBaseline: rest.includes("--reset") }, true), null, 2));
      break;
    }
    case "temporal": {
      const hwnd = Number(rest[0]) || 0;
      if (!hwnd) throw new Error("Usage: wincua temporal <hwnd>");
      console.log(JSON.stringify(await rpc("temporal_state", { hwnd }, true), null, 2));
      break;
    }
    case "zoom": {
      const hwnd = Number(rest[0]) || 0;
      const box = (rest[1] || "").split(",").map(Number);
      if (!hwnd || box.length < 4 || box.some(Number.isNaN)) throw new Error("Usage: wincua zoom <hwnd> <x1,y1,x2,y2> [upscale=2]");
      const upscale = rest[2] ? Number(rest[2]) : 2.0;
      console.log(JSON.stringify(await rpc("zoom_inspect", { hwnd, x1: box[0], y1: box[1], x2: box[2], y2: box[3], upscale }, true), null, 2));
      break;
    }
    case "interface": {
      const sub = (rest[0] || "list").toLowerCase();
      if (sub === "list") console.log(JSON.stringify(await rpc("interface_list", { process: rest[1] || null }, true), null, 2));
      else if (sub === "delete") console.log(JSON.stringify(await rpc("interface_delete", { process: rest[1] || "", name: rest[2] || "" }, true), null, 2));
      else if (sub === "learn") console.log(JSON.stringify(await rpc("interface_learn", { process: rest[1] || "", name: rest[2] || "", payload: rest.slice(3).join(" ") }, true), null, 2));
      else throw new Error("Usage: wincua interface <list [process]|learn <proc> <name> <ril>|delete <proc> <name>>");
      break;
    }
    case "grounder": {
      const sub = (rest[0] || "status").toLowerCase();
      if (sub === "config" || sub === "configure") console.log(JSON.stringify(await rpc("grounder_configure", { endpointUrl: rest[1] || "", model: rest[2] || null, format: rest[3] || "openai_vision" }, true), null, 2));
      else console.log(JSON.stringify(await rpc("grounder_status", {}, true), null, 2));
      break;
    }
    case "loops": {
      const sub = (rest[0] || "status").toLowerCase();
      if (sub === "reset") console.log(JSON.stringify(await rpc("loop_guard_reset", { hwnd: Number(rest[1]) || 0 }, true), null, 2));
      else console.log(JSON.stringify(await rpc("loop_guard_status", { hwnd: Number(rest[0]) || 0 }, true), null, 2));
      break;
    }
    case "live": {
      const voice = rest.includes("--voice");
      const dryRun = rest.includes("--dry-run");
      const provIdx = rest.indexOf("--provider");
      const provider = provIdx >= 0 && rest[provIdx + 1] ? rest[provIdx + 1] : "gemini";
      const fmtIdx = rest.indexOf("--format");
      const format = fmtIdx >= 0 && rest[fmtIdx + 1] ? rest[fmtIdx + 1] : "ril";
      const deltaIdx = rest.indexOf("--delta");
      const deltaMode = deltaIdx >= 0 && rest[deltaIdx + 1] ? rest[deltaIdx + 1] : "atlas";
      const skip = new Set([provIdx, provIdx + 1, fmtIdx, fmtIdx + 1, deltaIdx, deltaIdx + 1]);
      const goal = rest.filter((x, i) => !skip.has(i) && !x.startsWith("--")).join(" ").trim();
      if (!goal) throw new Error('Usage: wincua live "<goal>" [--provider gemini|openai] [--format ril|json] [--delta atlas|tiles|full] [--voice] [--dry-run]');
      console.log(await runViaMcp(`return await cua.live.run(${JSON.stringify(goal)}, { provider: ${JSON.stringify(provider)}, format: ${JSON.stringify(format)}, deltaMode: ${JSON.stringify(deltaMode)}, voice: ${voice}, dryRun: ${dryRun} })`, "wincua-live"));
      break;
    }
    case "run": {
      const code = rest.join(" ");
      if (!code.trim()) throw new Error("Usage: wincua run \"return await cua.monitors()\"");
      console.log(await runViaMcp(code, process.env.WINCUA_AGENT_ID || "wincua-cli"));
      break;
    }
    case "daemon": {
      const sub = (rest[0] || "status").toLowerCase();
      if (sub === "start") {
        console.log(JSON.stringify(await rpc("ping", {}, true), null, 2));
      } else if (sub === "stop") {
        try { console.log(JSON.stringify(await rpc("shutdown", { adminStopKey: readAdminStopKey() }, false), null, 2)); }
        catch { console.log(JSON.stringify({ ok: true, alreadyStopped: true })); }
      } else if (sub === "restart") {
        try { await rpc("shutdown", { adminStopKey: readAdminStopKey() }, false); } catch {}
        await new Promise((r) => setTimeout(r, 400));
        console.log(JSON.stringify(await rpc("ping", {}, true), null, 2));
      } else {
        console.log(JSON.stringify(await rpc("status", {}, false), null, 2));
      }
      break;
    }
    default:
      console.log(`WinCUA v8.0 HyperMind CLI — Dual-Brain Self-Evolving Real-Time Windows Desktop Kernel

Usage:
  wincua doctor                    Full environment, UIA3, WGC GPU, NativeOCR & HyperMind health check
  wincua ril <hwnd> "<ril>"        Execute ultra-compact Hybrid RIL («c!#14» «a!Export» «z!100,100,400,300» «g!Icon»)
  wincua zoom <hwnd> x1,y1,x2,y2 [upscale]  Lossless high-res ZoomInspect directly from native GPU frame
  wincua delta <hwnd> [atlas|tiles|full]  Capture Multi-Tile Delta Atlas / Tiles with 45% auto-full fallback
  wincua interface <list|learn|delete>    Manage Agent-S4-style self-evolving software interfaces
  wincua grounder <status|config <url> [model]>  Configure pluggable Tier-5 local visual Grounder (GUI-Actor / UI-TARS)
  wincua loops [hwnd|reset]        Inspect or reset stagnant-state LoopGuard circuit breaker
  wincua temporal <hwnd>           Inspect OS-lag TemporalGuard header ([t+...ms | uiΔ=... | settling=...])
  wincua call <method> [json]      Direct zero-overhead RPC invocation against WinCuaDaemon
  wincua live "<goal>" [--provider gemini|openai] [--format ril|json] [--delta atlas|tiles|full] [--voice]  FlashCore SSE Streaming Live Pilot
  wincua speed <demo|normal|fast|hyper> [--persist]  Switch independent action speed profile
  wincua steer [redirect|pause|resume|skip|abort] <msg>  Live mid-flight steering directive
  wincua coach <hwnd <text>|clear|status>  Semantic-locked on-screen teaching overlay
  wincua stream <start <hwnd> [fps]|stop|status>  Manage Always-Warm <1ms video ring-buffer
  wincua ocr <hwnd> [query]        Zero-disk in-process WinRT RAM OCR (~25-45ms)
  wincua cdp <discover|launch [port] [url]>  Zero-dep Edge/Chrome/Electron/WebView2 DOM bridge
  wincua pip <hwnd|off|status> [zoom]  Native WGC 12 FPS non-activating floating PiP preview
  wincua oracle [status|reset]     Inspect or reset self-learning RouteOracle route affinity table
  wincua recipe <list|run <id>|delete <id>>  Manage & replay 0-Token self-healing semantic recipes
  wincua studio                    Open WinCUA v6.0 OmniStream Live Studio 2.0
  wincua pick [delayMs]            Inspect UI element under mouse cursor & print selector
  wincua bench <hwnd> [frames]     Benchmark WGC GPU vs PrintWindow FPS on a live window
  wincua ghost-restore             Restore all Ghost Mode invisible windows immediately
  wincua windows [--all]           List visible desktop windows
  wincua monitors                  List all monitors & working areas
  wincua stop                      Atomic emergency-stop (or Double-Esc <800ms) & restore ghosts
  wincua run "<async JS>"          Execute cua_run_code batch from any terminal
  wincua daemon <start|stop|restart|status>  Manage shared WinCuaDaemon_v2
`);
  }
}

main().catch((err) => {
  console.error("Error:", err.message);
  process.exit(1);
});

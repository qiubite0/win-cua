#!/usr/bin/env node
import { spawn } from "node:child_process";
import fs from "node:fs";
import net from "node:net";
import path from "node:path";
import { fileURLToPath } from "node:url";

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const PLUGIN_ROOT = path.resolve(__dirname, "..");
const STATE_DIR = path.join(PLUGIN_ROOT, "state");
const DRIVER_EXE = path.join(PLUGIN_ROOT, "driver", "bin", "Release", "net9.0-windows", "WinCuaDriver.exe");
const MCP_SERVER = path.join(PLUGIN_ROOT, "server", "mcp-server.mjs");
const PIPE_PATH = "\\\\.\\pipe\\WinCuaDaemon_v2";

function connectPipe(timeoutMs = 700) {
  return new Promise((resolve, reject) => {
    const s = net.connect(PIPE_PATH);
    let done = false;
    const t = setTimeout(() => { if (!done) { done = true; s.destroy(); reject(new Error("timeout")); } }, timeoutMs);
    s.once("connect", () => { if (!done) { done = true; clearTimeout(t); resolve(s); } });
    s.once("error", (e) => { if (!done) { done = true; clearTimeout(t); s.destroy(); reject(e); } });
  });
}

function spawnDaemon() {
  const env = { ...process.env };
  delete env.ELECTRON_RUN_AS_NODE;
  const child = spawn(DRIVER_EXE, ["--daemon", STATE_DIR], { detached: true, stdio: "ignore", windowsHide: true, env });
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
    const timer = setTimeout(() => { sock.destroy(); reject(new Error(`RPC ${method} timeout`)); }, 20000);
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
    proc.stdin.write(JSON.stringify({ jsonrpc: "2.0", id: 1, method: "initialize", params: { protocolVersion: "2024-11-05", capabilities: {}, clientInfo: { name: agentId, version: "2.0.0" } } }) + "\n");
    proc.stdin.write(JSON.stringify({ jsonrpc: "2.0", id: 2, method: "tools/call", params: { name: "cua_run_code", arguments: { code, final: true, agentId } } }) + "\n");
  });
}

const [cmd, ...rest] = process.argv.slice(2);

async function main() {
  switch ((cmd || "help").toLowerCase()) {
    case "status":
      console.log(JSON.stringify(await rpc("status"), null, 2));
      break;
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
        try { console.log(JSON.stringify(await rpc("shutdown", {}, false), null, 2)); }
        catch { console.log(JSON.stringify({ ok: true, alreadyStopped: true })); }
      } else if (sub === "restart") {
        try { await rpc("shutdown", {}, false); } catch {}
        await new Promise((r) => setTimeout(r, 350));
        console.log(JSON.stringify(await rpc("ping", {}, true), null, 2));
      } else {
        console.log(JSON.stringify(await rpc("status", {}, false), null, 2));
      }
      break;
    }
    default:
      console.log(`WinCUA v2.0 CLI — Multi-Agent Windows Desktop Automation Bus

Usage:
  wincua status                    Show shared daemon health, elevation, mode & queue
  wincua windows [--all]           List visible desktop windows
  wincua monitors                  List all monitors & working areas
  wincua mode <ultimate|soft_pause|off>  Switch human-yield mode (persisted)
  wincua stop                      Emergency-stop active task & clear queued agents
  wincua run "<async JS>"          Execute cua_run_code batch from any terminal/agent
  wincua daemon <start|stop|restart|status>  Manage shared WinCuaDaemon_v2
`);
  }
}

main().catch((err) => {
  console.error("Error:", err.message);
  process.exit(1);
});

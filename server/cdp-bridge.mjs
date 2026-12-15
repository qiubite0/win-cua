import { spawn } from "node:child_process";
import fs from "node:fs";
import path from "node:path";

/**
 * WinCUA v6.0 Zero-Dependency Chrome DevTools Protocol (CDP) Direct DOM Bridge.
 * Works with Microsoft Edge, Google Chrome, Electron apps (VS Code, Cursor, Feishu, DingTalk, Notion),
 * and embedded WebView2 panels (including MepDeepen Revit Studio) via Node 22+ native global WebSocket.
 */
export class CdpBridge {
  constructor() {
    this.sessions = new Map(); // wsUrl -> { ws, nextId, pending, consoleLogs }
  }

  async discover(ports = [9222, 9223, 9224, 9229, 9333]) {
    const found = [];
    await Promise.all(
      ports.map(async (port) => {
        try {
          const ctrl = new AbortController();
          const t = setTimeout(() => ctrl.abort(), 350);
          const r = await fetch(`http://127.0.0.1:${port}/json/version`, { signal: ctrl.signal });
          clearTimeout(t);
          if (!r.ok) return;
          const ver = await r.json();
          const tr = await fetch(`http://127.0.0.1:${port}/json/list`);
          const targets = tr.ok ? await tr.json() : [];
          found.push({
            port,
            browser: ver.Browser || "Chromium",
            webSocketDebuggerUrl: ver.webSocketDebuggerUrl,
            pageCount: Array.isArray(targets) ? targets.filter((x) => x.type === "page").length : 0,
            pages: Array.isArray(targets)
              ? targets
                  .filter((x) => x.type === "page")
                  .map((p) => ({ id: p.id, title: p.title, url: p.url, wsUrl: p.webSocketDebuggerUrl }))
              : []
          });
        } catch {}
      })
    );
    return { ok: true, count: found.length, endpoints: found };
  }

  async tabs(port = 9222) {
    const r = await fetch(`http://127.0.0.1:${port}/json/list`);
    if (!r.ok) throw new Error(`CDP /json/list failed on port ${port}: HTTP ${r.status}`);
    const list = await r.json();
    const pages = (Array.isArray(list) ? list : [])
      .filter((x) => x.type === "page")
      .map((p) => ({ id: p.id, title: p.title, url: p.url, wsUrl: p.webSocketDebuggerUrl }));
    return { ok: true, port, count: pages.length, pages };
  }

  async launch(opts = {}) {
    const port = Number(opts.port) || 9222;
    const url = opts.url || "about:blank";
    const candidates = [
      opts.exePath,
      "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe",
      "C:\\Program Files\\Microsoft\\Edge\\Application\\msedge.exe",
      "C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe",
      "C:\\Program Files (x86)\\Google\\Chrome\\Application\\chrome.exe"
    ].filter(Boolean);

    const exe = candidates.find((p) => fs.existsSync(p));
    if (!exe) throw new Error("No Edge or Chrome executable found for CDP launch.");

    const userDataDir = opts.userDataDir || path.join(process.env.TEMP || "C:\\Temp", `wincua-cdp-${port}`);
    fs.mkdirSync(userDataDir, { recursive: true });

    const args = [
      `--remote-debugging-port=${port}`,
      `--user-data-dir=${userDataDir}`,
      "--no-first-run",
      "--no-default-browser-check",
      url
    ];
    if (opts.headless) args.unshift("--headless=new");

    const env = { ...process.env };
    delete env.ELECTRON_RUN_AS_NODE;
    const child = spawn(exe, args, { detached: true, stdio: "ignore", env });
    child.unref();

    const deadline = Date.now() + 7000;
    while (Date.now() < deadline) {
      await new Promise((r) => setTimeout(r, 180));
      try {
        const res = await this.tabs(port);
        if (res.count > 0) return { ok: true, launched: true, pid: child.pid, exe, port, pages: res.pages };
      } catch {}
    }
    throw new Error(`Browser launched on port ${port} but CDP endpoint did not become ready within 7s.`);
  }

  async _connect(wsUrl) {
    const existing = this.sessions.get(wsUrl);
    if (existing && existing.ws.readyState === WebSocket.OPEN) return existing;

    const ws = new WebSocket(wsUrl);
    const sess = { ws, nextId: 1, pending: new Map(), consoleLogs: [] };

    await new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error(`CDP WebSocket connect timeout: ${wsUrl}`)), 5000);
      ws.addEventListener("open", () => {
        clearTimeout(timer);
        resolve();
      });
      ws.addEventListener("error", (e) => {
        clearTimeout(timer);
        reject(new Error(`CDP WebSocket error: ${e?.message || "connection failed"}`));
      });
    });

    ws.addEventListener("message", (ev) => {
      let msg;
      try { msg = JSON.parse(String(ev.data)); } catch { return; }
      if (msg.id && sess.pending.has(msg.id)) {
        const p = sess.pending.get(msg.id);
        sess.pending.delete(msg.id);
        clearTimeout(p.timer);
        if (msg.error) p.reject(new Error(`CDP ${msg.error.code}: ${msg.error.message}`));
        else p.resolve(msg.result);
      } else if (msg.method === "Runtime.consoleAPICalled") {
        sess.consoleLogs.push({
          type: msg.params?.type || "log",
          text: (msg.params?.args || []).map((a) => a.value ?? a.description ?? "").join(" "),
          ts: Date.now()
        });
        if (sess.consoleLogs.length > 100) sess.consoleLogs.shift();
      }
    });

    ws.addEventListener("close", () => {
      for (const [, p] of sess.pending) {
        clearTimeout(p.timer);
        p.reject(new Error("CDP WebSocket closed."));
      }
      sess.pending.clear();
      this.sessions.delete(wsUrl);
    });

    this.sessions.set(wsUrl, sess);
    await this._send(sess, "Runtime.enable", {});
    await this._send(sess, "Page.enable", {});
    return sess;
  }

  _send(sess, method, params = {}, timeoutMs = 15000) {
    return new Promise((resolve, reject) => {
      const id = sess.nextId++;
      const timer = setTimeout(() => {
        sess.pending.delete(id);
        reject(new Error(`CDP '${method}' timed out after ${timeoutMs}ms.`));
      }, timeoutMs);
      sess.pending.set(id, { resolve, reject, timer });
      sess.ws.send(JSON.stringify({ id, method, params }));
    });
  }

  async attach(opts = {}) {
    let wsUrl = opts.wsUrl;
    if (!wsUrl) {
      const port = Number(opts.port) || 9222;
      const list = await this.tabs(port);
      let target = list.pages[0];
      if (opts.urlContains) {
        target = list.pages.find((p) => (p.url || "").toLowerCase().includes(String(opts.urlContains).toLowerCase())) || target;
      } else if (opts.titleContains) {
        target = list.pages.find((p) => (p.title || "").toLowerCase().includes(String(opts.titleContains).toLowerCase())) || target;
      }
      if (!target?.wsUrl) throw new Error(`No attachable CDP page found on port ${port}.`);
      wsUrl = target.wsUrl;
    }

    const sess = await this._connect(wsUrl);
    const bridge = this;

    return {
      wsUrl,
      async send(method, params = {}) {
        return bridge._send(sess, method, params);
      },
      async eval(expression) {
        const res = await bridge._send(sess, "Runtime.evaluate", {
          expression: String(expression),
          returnByValue: true,
          awaitPromise: true
        });
        if (res.exceptionDetails) {
          throw new Error(res.exceptionDetails.exception?.description || res.exceptionDetails.text || "JS eval error");
        }
        return res.result?.value;
      },
      async navigate(url) {
        return bridge._send(sess, "Page.navigate", { url: String(url) });
      },
      async query(selector, limit = 30) {
        const selJson = JSON.stringify(String(selector));
        return this.eval(`(() => {
          const els = Array.from(document.querySelectorAll(${selJson})).slice(0, ${Math.min(200, Number(limit) || 30)});
          return els.map((el, i) => {
            const r = el.getBoundingClientRect();
            return {
              index: i,
              tag: el.tagName.toLowerCase(),
              id: el.id || "",
              text: (el.innerText || el.value || el.getAttribute("aria-label") || "").trim().slice(0, 120),
              rect: { x: Math.round(r.x), y: Math.round(r.y), width: Math.round(r.width), height: Math.round(r.height) }
            };
          });
        })()`);
      },
      async click(selectorOrText) {
        const q = JSON.stringify(String(selectorOrText));
        return this.eval(`(() => {
          let el = null;
          try { el = document.querySelector(${q}); } catch {}
          if (!el) {
            const needle = ${q}.toLowerCase();
            el = Array.from(document.querySelectorAll("button,a,input,[role=button],[onclick],li,span,div")).find(e => {
              const t = (e.innerText || e.value || e.getAttribute("aria-label") || "").trim().toLowerCase();
              return t === needle || (t.includes(needle) && t.length <= needle.length + 12);
            });
          }
          if (!el) return { ok: false, error: "ELEMENT_NOT_FOUND" };
          el.scrollIntoView({ block: "center", inline: "center" });
          el.click();
          return { ok: true, tag: el.tagName.toLowerCase(), text: (el.innerText || el.value || "").trim().slice(0, 80) };
        })()`);
      },
      async fill(selector, value) {
        const sel = JSON.stringify(String(selector));
        const val = JSON.stringify(String(value ?? ""));
        return this.eval(`(() => {
          const el = document.querySelector(${sel});
          if (!el) return { ok: false, error: "ELEMENT_NOT_FOUND" };
          el.focus();
          const proto = el.tagName === "TEXTAREA" ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
          const desc = Object.getOwnPropertyDescriptor(proto, "value");
          if (desc && desc.set) desc.set.call(el, ${val});
          else el.value = ${val};
          el.dispatchEvent(new Event("input", { bubbles: true }));
          el.dispatchEvent(new Event("change", { bubbles: true }));
          return { ok: true, value: el.value };
        })()`);
      },
      async waitFor(selector, timeoutMs = 8000) {
        const deadline = Date.now() + Math.max(200, Number(timeoutMs) || 8000);
        while (Date.now() < deadline) {
          const found = await this.query(selector, 1);
          if (Array.isArray(found) && found.length > 0) return { ok: true, found: true, element: found[0] };
          await new Promise((r) => setTimeout(r, 80));
        }
        return { ok: true, found: false };
      },
      consoleLogs() {
        return sess.consoleLogs.slice();
      },
      close() {
        try { sess.ws.close(); } catch {}
        bridge.sessions.delete(wsUrl);
      }
    };
  }

  shutdown() {
    for (const [, sess] of this.sessions) {
      try { sess.ws.close(); } catch {}
    }
    this.sessions.clear();
  }
}

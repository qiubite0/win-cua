"""WinCUA v4.5 Real-Runtime 8-Invariant Automated Regression Suite (0 third-party deps)."""

from __future__ import annotations

import asyncio
import concurrent.futures
import hashlib
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "sdk" / "python"))

from wincua import AsyncWinCuaClient, WinCuaClient, WinCuaError  # noqa: E402

DRIVER_EXE = ROOT / "driver" / "bin" / "Release" / "net9.0-windows" / "WinCuaDriver.exe"
MCP_SERVER = ROOT / "server" / "mcp-server.mjs"
MANIFEST_YAML = ROOT / "manifests" / "office-bounded.yaml"


def sha256_file(p: Path) -> str:
    return hashlib.sha256(p.read_bytes()).hexdigest() if p.exists() else ""


def wait_health(url: str, timeout: float = 8.0) -> dict:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            with urllib.request.urlopen(f"{url}/health", timeout=1.0) as r:
                if r.status == 200:
                    return json.loads(r.read().decode("utf-8"))
        except Exception:
            time.sleep(0.15)
    raise AssertionError(f"Daemon at {url} failed to become healthy within {timeout}s")


def mcp_call(tool_name: str, arguments: dict, env_extra: dict) -> dict:
    env = os.environ.copy()
    env.update(env_extra)
    proc = subprocess.Popen(
        ["node", str(MCP_SERVER)],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        encoding="utf-8",
        env=env,
    )
    assert proc.stdin and proc.stdout
    try:
        proc.stdin.write(json.dumps({
            "jsonrpc": "2.0", "id": 1, "method": "initialize",
            "params": {"protocolVersion": "2024-11-05", "capabilities": {}, "clientInfo": {"name": "v45-test", "version": "4.5.0"}}
        }) + "\n")
        proc.stdin.write(json.dumps({
            "jsonrpc": "2.0", "id": 2, "method": "tools/call",
            "params": {"name": tool_name, "arguments": arguments}
        }) + "\n")
        proc.stdin.flush()
        deadline = time.monotonic() + 20.0
        while time.monotonic() < deadline:
            line = proc.stdout.readline()
            if not line:
                break
            msg = json.loads(line)
            if msg.get("id") == 2:
                text = msg["result"]["content"][0]["text"]
                return json.loads(text)
        raise AssertionError(f"MCP call {tool_name} timed out")
    finally:
        try:
            proc.terminate()
            proc.wait(timeout=3)
        except Exception:
            proc.kill()


def test_1_and_2_bounded_immutable_and_no_vm() -> None:
    print("[1/8 & 2/8] Testing bounded YAML manifest immutability & MCP VM lockdown...")
    tmp = Path(tempfile.mkdtemp(prefix="wincua_bounded_"))
    pipe_name = f"WinCuaTestBounded_{os.getpid()}"
    port = 17992
    proc = subprocess.Popen(
        [
            str(DRIVER_EXE),
            "--daemon", str(tmp),
            "--pipe", pipe_name,
            "--http-port", str(port),
            "--permission-mode", "bounded",
            "--manifest", str(MANIFEST_YAML),
            "--approve-manifest",
        ],
        stdout=subprocess.DEVNULL,
        stderr=subprocess.PIPE,
    )
    try:
        health = wait_health(f"http://127.0.0.1:{port}")
        assert health["permissionMode"] == "bounded", health
        assert health["version"].startswith(("4.5.", "5.0.")), health

        policy_path = tmp / "policy.json"
        before_hash = sha256_file(policy_path)
        client = WinCuaClient(base_url=f"http://127.0.0.1:{port}", state_dir=tmp, auto_start=False)

        # Invariant 1: Every forbidden / out-of-scope method MUST fail with PERMISSION_DENIED_BOUNDED
        for method, params in [
            ("set_policy", {"dangerGuardEnabled": False}),
            ("authorize", {"processName": "cmd.exe", "allow": True}),
            ("shutdown", {}),
            ("process_launch", {"fileName": "cmd.exe"}),
            ("capture_monitor", {"monitorIndex": 0}),
            ("clipboard_get", {}),
        ]:
            try:
                client.call(method, params)
                raise AssertionError(f"Expected PERMISSION_DENIED_BOUNDED for {method}")
            except WinCuaError as e:
                assert e.code == "PERMISSION_DENIED_BOUNDED", f"{method} returned {e.code}: {e.message}"

        assert sha256_file(policy_path) == before_hash, "policy.json was mutated under bounded mode!"

        # Allowed method works
        digest = client.desktop_digest()
        assert digest["ok"] is True
        assert digest["clipboardPreview"] == "", "Clipboard preview must be redacted when desktop.clipboard=false"

        # Invariant 2: MCP server against bounded daemon MUST block cua_run_code and allow cua_run_steps
        vm_res = mcp_call("cua_run_code", {"code": "return 1+1;"}, {"WINCUA_PIPE_NAME": pipe_name})
        assert vm_res["ok"] is False and vm_res["error"]["code"] == "PERMISSION_DENIED_BOUNDED", vm_res

        steps_res = mcp_call(
            "cua_run_steps",
            {"steps": [{"op": "desktop_digest"}, {"op": "sleep", "ms": 30}]},
            {"WINCUA_PIPE_NAME": pipe_name},
        )
        assert steps_res["ok"] is True and steps_res["stepsExecuted"] == 2, steps_res

        # Verify audit log recorded denied attempts
        audit_path = tmp / "audit.jsonl"
        assert audit_path.exists() and "PERMISSION_DENIED_BOUNDED" in audit_path.read_text(encoding="utf-8")

        # Clean admin shutdown using daemon-admin.key succeeds
        admin_key = (tmp / "daemon-admin.key").read_text(encoding="utf-8").strip()
        shut = client.call("shutdown", {"adminStopKey": admin_key})
        assert shut["shuttingDown"] is True
        proc.wait(timeout=5)
        print("  PASS: Invariants 1 & 2 verified (YAML manifest, immutable ceiling, zero-VM bounded MCP, audit.jsonl)")
    finally:
        if proc.poll() is None:
            proc.kill()
        shutil.rmtree(tmp, ignore_errors=True)


def test_3_http_session_lease_and_watchdog(client: WinCuaClient) -> None:
    print("[3/8] Testing HTTP X-WinCua-Session lease & stale lease watchdog recovery...")
    # Normal session acquire -> call -> release must succeed cleanly
    with client.session(lease_ttl_ms=10000) as s:
        wins = s.list_windows()
        assert isinstance(wins, list)

    # Simulate crashed HTTP client holding a short 1200ms lease without calling end_batch
    abandoned = WinCuaClient(agent_id="crashed-http", session_id="crashed-sess-01", auto_start=False)
    beg = abandoned.call("begin_batch", {"agentId": "crashed-http", "leaseTtlMs": 1200})
    assert beg["ok"] is True and beg.get("batchToken")

    # Wait for watchdog to auto-reclaim lease (500ms tick + 1200ms TTL)
    time.sleep(2.1)
    # Second independent client MUST now acquire immediately without deadlock!
    client2 = WinCuaClient(agent_id="recovered-http", session_id="recovered-sess-02", auto_start=False)
    with client2.session(lease_ttl_ms=5000) as s2:
        st = s2.ping()
        assert st["alive"] is True

    # Old crashed batchToken MUST now be rejected with BATCH_EXPIRED
    try:
        abandoned.call("list_windows", {"_batchToken": beg["batchToken"]})
        raise AssertionError("Stale batchToken should have been rejected with BATCH_EXPIRED")
    except WinCuaError as e:
        assert e.code == "BATCH_EXPIRED", e.code
    print("  PASS: Invariant 3 verified (HTTP lease no-deadlock + watchdog auto-recovery + stale token rejected)")


def test_4_timeout_no_ghost_calls() -> None:
    print("[4/8] Testing cua_run_code timeout anti-ghost-execution...")
    res = mcp_call(
        "cua_run_code",
        {
            "timeoutMs": 1000,
            "code": "await cua.sleep(1500); return await cua.listWindows();"
        },
        {},
    )
    assert res["ok"] is False and res["error"]["code"] == "BATCH_TIMEOUT", res
    time.sleep(0.8)
    # Subsequent call must succeed immediately (no leaked lock, no crash)
    ok_res = mcp_call("cua_run_code", {"code": "return (await cua.status()).version;", "final": True}, {})
    assert ok_res["ok"] is True and str(ok_res["result"]).startswith(("4.5.", "5.0.")), ok_res
    print("  PASS: Invariant 4 verified (timeout returns BATCH_TIMEOUT and blocks orphaned ghost calls)")


def test_5_live_studio_security() -> None:
    print("[5/8] Testing Live Studio XSS hardening & zero token in daemon.json...")
    info = json.loads((ROOT / "state" / "daemon.json").read_text(encoding="utf-8"))
    assert "token=" not in (info.get("studioUrl") or ""), f"Raw token leaked in daemon.json: {info}"
    base = info["httpUrl"].rstrip("/")

    # Unauthenticated /studio MUST return 401
    try:
        urllib.request.urlopen(f"{base}/studio", timeout=2.0)
        raise AssertionError("Unauthenticated /studio should return 401")
    except urllib.error.HTTPError as he:
        assert he.code == 401, he.code

    # Mint one-time ticket via authenticated client and verify redirect + escaped HTML without inline TOK
    c = WinCuaClient(auto_start=False)
    ticket_res = c.call("mint_studio_ticket")
    assert "ticket=" in ticket_res["studioUrl"]

    class NoRedirect(urllib.request.HTTPRedirectHandler):
        def redirect_request(self, *args, **kwargs):
            return None

    opener = urllib.request.build_opener(NoRedirect)
    try:
        opener.open(ticket_res["studioUrl"], timeout=3.0)
        raise AssertionError("Expected 302 redirect from /studio?ticket=")
    except urllib.error.HTTPError as redir:
        assert redir.code == 302, redir.code
        set_cookie = redir.headers.get("Set-Cookie", "")
        assert "wincua_studio=" in set_cookie and "HttpOnly" in set_cookie and "SameSite=Strict" in set_cookie, set_cookie
        cookie_pair = set_cookie.split(";", 1)[0]

    req = urllib.request.Request(f"{base}/studio", headers={"Cookie": cookie_pair})
    with urllib.request.urlopen(req, timeout=3.0) as r:
        html = r.read().decode("utf-8")
        assert r.status == 200
        assert "const TOK =" not in html, "Raw token must NOT be embedded in Live Studio HTML!"
        assert "function esc(s)" in html and "textContent" in html
    print("  PASS: Invariant 5 verified (zero token in daemon.json/HTML, one-time ticket + HttpOnly cookie, DOM escaping)")


def test_6_concurrent_cache_safety() -> None:
    print("[6/8] Testing 10-thread concurrent RPC stress on live daemon...")
    def worker(idx: int) -> bool:
        c = WinCuaClient(agent_id=f"stress-{idx}", auto_start=False)
        for _ in range(5):
            assert c.doctor()["version"].startswith(("4.5.", "5.0."))
            assert isinstance(c.list_windows(), list)
            assert c.desktop_digest()["ok"] is True
        return True

    with concurrent.futures.ThreadPoolExecutor(max_workers=10) as ex:
        futs = [ex.submit(worker, i) for i in range(10)]
        for f in futs:
            assert f.result() is True
    print("  PASS: Invariant 6 verified (10 concurrent clients x 15 RPCs = 150 calls, 0 errors/crashes)")


def test_7_capture_pruning(client: WinCuaClient) -> None:
    print("[7/8] Testing capture storage quota pruning (state/captures)...")
    res = client.prune_captures(keep=40, max_mb=20)
    assert res["ok"] is True
    assert res["remaining"] <= 40 and res["remainingMB"] <= 20.5, res
    print(f"  PASS: Invariant 7 verified (deleted={res['deleted']}, remaining={res['remaining']} files / {res['remainingMB']} MB)")


def test_8_python_and_ts_sdk() -> None:
    print("[8/8] Testing Python (sync+async) & TypeScript/ESM SDKs end-to-end...")
    async def run_async() -> None:
        ac = AsyncWinCuaClient(agent_id="py-async-test", auto_start=False)
        doc = await ac.doctor()
        assert doc["version"].startswith(("4.5.", "5.0.")), doc and doc["uia3Active"] is True
        steps = await ac.run_steps([{"op": "desktop_digest"}, {"op": "sleep", "ms": 20}])
        assert steps["ok"] is True and steps["stepsExecuted"] == 2

    asyncio.run(run_async())

    ts_run = subprocess.run(
        ["node", str(ROOT / "tests" / "test_sdk_ts.mjs")],
        capture_output=True, text=True, encoding="utf-8", timeout=30
    )
    assert ts_run.returncode == 0, f"TS SDK test failed:\n{ts_run.stdout}\n{ts_run.stderr}"
    print(f"  PASS: Invariant 8 verified ({ts_run.stdout.strip()})")


def main() -> None:
    client = WinCuaClient(agent_id="v45-suite", auto_start=True)
    doc = client.doctor()
    print(f"Live Daemon v{doc['version']} PID={doc['driverPid']} UIA3={doc['uia3Active']} GPU={doc['gpuCapture']}")
    assert doc["version"].startswith(("4.5.", "5.0.")), doc

    test_1_and_2_bounded_immutable_and_no_vm()
    test_3_http_session_lease_and_watchdog(client)
    test_4_timeout_no_ghost_calls()
    test_5_live_studio_security()
    test_6_concurrent_cache_safety()
    test_7_capture_pruning(client)
    test_8_python_and_ts_sdk()
    print("\nALL 8 WIN-CUA v4.5 INVARIANTS PASSED!")


if __name__ == "__main__":
    main()

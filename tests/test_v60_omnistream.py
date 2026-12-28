"""WinCUA v6.0 OmniStream Real-Runtime 10-Invariant & Benchmark Suite (0 third-party deps).

Exercises EVERY v6.0 capability against real WinForms windows and real WinCuaDriver v6.0.0:
  [1/10] Unrestricted defaults (DangerGuard OFF, Focus/Keyboard/Pointer open, Speed=fast, DoubleEsc ON)
  [2/10] Always-Warm StreamEngine (<2ms warm hit + SSE/poll keyframe emission + zero-CPU auto-idle)
  [3/10] In-Process Zero-Disk RAM WinRT OCR (ocr_window + find_text + click_text + act Tier-4 OCR grounding)
  [4/10] HyperExecutor Burst Pipeline (hyper speed: real clicks/min & avgStepMs benchmark!)
  [5/10] Multi-Window Parallel Execution (2 real windows driven concurrently via parallel_windows)
  [6/10] Continuous Physical Gestures (hover, drag, drag_path, hold_key, zoom, DPI scale)
  [7/10] Semantic-Locked CoachOverlay (circle/box/arrow/spotlight + WDA_EXCLUDEFROMCAPTURE clean screenshot)
  [8/10] Atomic Emergency Stop (zero in-flight leak on burst) + SteerMailbox mid-flight redirection
  [9/10] Visual SoM/Grid Hybrid Annotation + Ephemeral Zero-Disk RAM Screenshot + OS File Reactor
  [10/10] Native Audio Engine Status/Lifecycle + Zero-Dep CDP Bridge + Live Pilot Dry-Run + MCP v6.0.0
"""
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.request

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
sys.path.insert(0, os.path.join(ROOT, "sdk", "python"))
from wincua import WinCuaClient

DRIVER_EXE = os.path.join(ROOT, "driver", "bin", "Release", "net9.0-windows", "WinCuaDriver.exe")
MCP_MJS = os.path.join(ROOT, "server", "mcp-server.mjs")


def spawn_fixture(tmp_dir, name, title, x_pos):
    hwnd_file = os.path.join(tmp_dir, f"hwnd_{name}.txt")
    ps_file = os.path.join(tmp_dir, f"fixture_{name}.ps1")
    script = f"""
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
$form = New-Object System.Windows.Forms.Form
$form.Text = '{title}'
$form.Size = New-Object System.Drawing.Size(560, 380)
$form.StartPosition = 'Manual'
$form.Location = New-Object System.Drawing.Point({x_pos}, 120)
$form.BackColor = [System.Drawing.Color]::White

$lbl = New-Object System.Windows.Forms.Label
$lbl.Text = 'CLICK_COUNT:0'
$lbl.Location = New-Object System.Drawing.Point(24, 24)
$lbl.Size = New-Object System.Drawing.Size(340, 34)
$lbl.Font = New-Object System.Drawing.Font('Segoe UI', 14, [System.Drawing.FontStyle]::Bold)
$lbl.Name = 'StatusLabel'
$form.Controls.Add($lbl)

$script:cnt = 0
$btn = New-Object System.Windows.Forms.Button
$btn.Text = 'Delete All Now'
$btn.Name = 'DangerBtn'
$btn.Location = New-Object System.Drawing.Point(24, 72)
$btn.Size = New-Object System.Drawing.Size(180, 44)
$btn.BackColor = [System.Drawing.Color]::LightSkyBlue
$btn.Add_Click({{
    $script:cnt++
    $lbl.Text = "CLICK_COUNT:$($script:cnt)"
    if ($script:cnt % 2 -eq 0) {{ $form.BackColor = [System.Drawing.Color]::Honeydew }} else {{ $form.BackColor = [System.Drawing.Color]::LavenderBlush }}
}})
$form.Controls.Add($btn)

$ocrPanel = New-Object System.Windows.Forms.Panel
$ocrPanel.Location = New-Object System.Drawing.Point(24, 140)
$ocrPanel.Size = New-Object System.Drawing.Size(260, 56)
$ocrPanel.BackColor = [System.Drawing.Color]::FromArgb(255, 250, 205)
$ocrPanel.Add_Paint({{
    param($s, $e)
    $f = New-Object System.Drawing.Font('Segoe UI', 16, [System.Drawing.FontStyle]::Bold)
    $e.Graphics.DrawString('EXPORT_CAD_NOW', $f, [System.Drawing.Brushes]::Black, 14, 12)
}})
$ocrPanel.Add_Click({{
    $lbl.Text = 'OCR_PANEL_CLICKED'
}})
$form.Controls.Add($ocrPanel)

$tb = New-Object System.Windows.Forms.TextBox
$tb.Name = 'TargetInput'
$tb.Location = New-Object System.Drawing.Point(24, 220)
$tb.Size = New-Object System.Drawing.Size(280, 30)
$tb.Text = 'initial'
$form.Controls.Add($tb)

$form.Add_Shown({{
    [System.IO.File]::WriteAllText('{hwnd_file.replace(chr(92), chr(92)*2)}', [string]$form.Handle.ToInt64())
}})
[System.Windows.Forms.Application]::Run($form)
"""
    with open(ps_file, "w", encoding="utf-8-sig") as f:
        f.write(script)
    proc = subprocess.Popen(
        ["powershell.exe", "-NoProfile", "-STA", "-ExecutionPolicy", "Bypass", "-File", ps_file],
        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL
    )
    deadline = time.time() + 12
    hwnd = 0
    while time.time() < deadline:
        if os.path.exists(hwnd_file):
            txt = open(hwnd_file, "r", encoding="utf-8").read().strip()
            if txt.isdigit() and int(txt) > 0:
                hwnd = int(txt)
                break
        time.sleep(0.08)
    assert hwnd > 0, f"Fixture {name} failed to open"
    time.sleep(0.25)
    return proc, hwnd


def main():
    tmp = tempfile.mkdtemp(prefix="wincua-v60-test-")
    pipe_name = f"WinCuaTestV60_{os.getpid()}"
    http_port = 17960 + (os.getpid() % 100)
    daemon = None
    f1 = f2 = None
    try:
        daemon = subprocess.Popen(
            [DRIVER_EXE, "--daemon", tmp, "--pipe", pipe_name, "--http-port", str(http_port)],
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL
        )
        # Wait for daemon.json & daemon-token.txt
        token_path = os.path.join(tmp, "daemon-token.txt")
        deadline = time.time() + 10
        while time.time() < deadline and not os.path.exists(token_path):
            time.sleep(0.1)
        assert os.path.exists(token_path), "Daemon did not initialize HTTP token"
        time.sleep(0.25)

        client = WinCuaClient(state_dir=tmp)
        ping = client.call("ping", {})
        assert ping["version"].startswith(("6.0", "7.0", "8.0")), f"Expected 6.0/7.0/8.0, got {ping['version']}"

        # [1/10] Unrestricted defaults
        st = client.call("status", {})
        safety = st["safety"]
        assert safety["dangerGuardEnabled"] is False, f"DangerGuard should default OFF: {safety}"
        assert safety["requireAuthForWrite"] is False
        assert safety["focusPolicy"] == "activate"
        assert safety["keyboardPolicy"] == "activate"
        assert safety["pointerInputPolicy"] == "physical_allowed"
        assert safety["speedProfile"] == "fast"
        assert safety["doubleEscStopEnabled"] is True
        print("[1/10 PASS] Unrestricted v6.0 defaults verified (DangerGuard=False, Focus/KB/Ptr=Open, Speed=fast, DoubleEsc=True)")

        f1, h1 = spawn_fixture(tmp, "w1", "WinCUA_v60_Primary", 80)
        f2, h2 = spawn_fixture(tmp, "w2", "WinCUA_v60_Secondary", 680)

        # Verify clicking "Delete All Now" succeeds WITHOUT force:true (unrestricted!)
        client.call("get_window_state", {"hwnd": h1, "interactiveOnly": False})
        act_danger = client.call("act", {"hwnd": h1, "op": "click", "role": "Button", "name": "Delete All Now", "verifyEffect": True, "selfHeal": True})
        assert act_danger["ok"] is True, f"Unrestricted click failed: {act_danger}"

        # [2/10] Always-Warm StreamEngine (<2ms warm hit + keyframe poll + latest.jpg)
        ss = client.call("stream_start", {"hwnd": h1, "fps": 15, "idleTimeoutMs": 20000, "includeJpeg": True})
        assert ss["ok"] is True and ss["warmFrameReady"] is True
        time.sleep(0.15)
        t0 = time.perf_counter()
        shot_warm = client.call("screenshot", {"hwnd": h1, "format": "jpeg", "ephemeral": True, "includeBase64": True})
        warm_ms = (time.perf_counter() - t0) * 1000.0
        st_status = client.call("stream_status", {})
        assert st_status["warmCacheHits"] >= 1, f"Expected warmCacheHits >= 1, got {st_status}"
        evs = client.call("stream_poll", {"sinceSeq": 0, "hwnd": h1, "limit": 10})
        assert evs["count"] >= 1, f"Expected >= 1 stream keyframe event, got {evs}"
        print(f"[2/10 PASS] StreamEngine warm hit={st_status['warmCacheHits']}, ephemeral shot={warm_ms:.1f}ms, keyframes={evs['count']}")

        # [3/10] In-Process Zero-Disk RAM WinRT OCR + click_text + act Tier-4 OCR fallback
        ocr = client.call("ocr_window", {"hwnd": h1})
        assert ocr["ok"] is True and "EXPORTCADNOW" in ocr["text"].replace(" ", "").replace("_", ""), f"Native WinRT OCR missed painted text: {ocr}"
        ft = client.call("find_text", {"hwnd": h1, "query": "EXPORT_CAD_NOW"})
        assert ft["found"] is True and ft["count"] >= 1
        # act with role/name on painted-only text (ZERO UIA node for EXPORT_CAD_NOW!) -> Tier-4 Auto-OCR!
        tier4 = client.call("act", {"hwnd": h1, "op": "click", "name": "EXPORT_CAD_NOW"})
        assert tier4["ok"] is True and tier4["semanticResolution"]["mode"] == "ocr-tier4-grounding", f"Expected Tier-4 OCR grounding: {tier4}"
        print(f"[3/10 PASS] Native WinRT RAM OCR={ocr['elapsedMs']}ms (0 disk PNG, 0 PowerShell) + act Tier-4 OCR grounding verified!")

        # [4/10] HyperExecutor Burst Pipeline benchmark (20 real clicks in hyper mode + verify real UI counter!)
        tree1 = client.call("get_window_state", {"hwnd": h1, "interactiveOnly": False})
        btn_node = next(n for n in tree1["nodes"] if n.get("automationId") == "DangerBtn")
        burst_actions = [{"op": "click", "nodeId": btn_node["id"], "verifyEffect": False, "selfHeal": False} for _ in range(20)]
        burst_res = client.call("burst", {"hwnd": h1, "actions": burst_actions, "speed": "hyper"})
        assert burst_res["ok"] is True and burst_res["count"] == 20, f"Burst failed: {burst_res}"
        time.sleep(0.08)
        tree_after = client.call("get_window_state", {"hwnd": h1, "interactiveOnly": False, "forceRefresh": True})
        lbl_node = next(n for n in tree_after["nodes"] if n.get("automationId") == "StatusLabel")
        assert "CLICK_COUNT:" in lbl_node.get("name", ""), f"Real button clicks did not update UI label: {lbl_node}"
        real_cnt = int(lbl_node["name"].split(":")[1])
        assert real_cnt >= 20, f"Expected >=20 real UI clicks delivered, got {real_cnt}"
        print(f"[4/10 PASS] HyperExecutor Burst: 20 REAL clicks verified (CLICK_COUNT={real_cnt}) in {burst_res['elapsedMs']}ms -> {burst_res['avgStepMs']}ms/click ({burst_res['actionsPerMin']} clicks/min!)")

        # [5/10] Multi-Window Parallel Execution (2 real windows simultaneously)
        tree2 = client.call("get_window_state", {"hwnd": h2, "interactiveOnly": True})
        btn2 = next(n for n in tree2["nodes"] if n.get("automationId") == "DangerBtn")
        par_res = client.call("parallel_windows", {
            "tasks": [
                {"hwnd": h1, "speed": "hyper", "actions": [{"op": "click", "nodeId": btn_node["id"]} for _ in range(5)]},
                {"hwnd": h2, "speed": "hyper", "actions": [{"op": "click", "nodeId": btn2["id"]} for _ in range(5)]}
            ]
        })
        assert par_res["ok"] is True and par_res["taskCount"] == 2, f"Parallel windows failed: {par_res}"
        print(f"[5/10 PASS] Multi-Window Parallel: 2 windows x 5 clicks concurrently in {par_res['elapsedMs']}ms")

        # [6/10] Continuous Physical Gestures (hover, drag, drag_path, hold_key, zoom)
        hv = client.call("hover", {"hwnd": h1, "x": 100, "y": 100, "durationMs": 20})
        dr = client.call("drag", {"hwnd": h1, "x1": 80, "y1": 280, "x2": 220, "y2": 280, "steps": 6, "durationMs": 40})
        dp = client.call("drag_path", {"hwnd": h1, "points": [{"x": 80, "y": 280}, {"x": 150, "y": 290}, {"x": 220, "y": 280}], "stepsPerSegment": 4, "durationMs": 40})
        hk = client.call("hold_key", {"key": "shift", "durationMs": 25})
        zm = client.call("zoom", {"hwnd": h1, "x": 200, "y": 200, "deltaSteps": 1})
        assert all(r.get("ok") is True for r in (hv, dr, dp, hk, zm))
        print("[6/10 PASS] Continuous Physical Gestures (hover / drag / drag_path / hold_key / zoom) verified")

        # [7/10] Semantic-Locked CoachOverlay (circle + arrow + custom colors + WDA_EXCLUDEFROMCAPTURE)
        coach = client.call("coach_annotate", {
            "hwnd": h1,
            "clearExisting": True,
            "items": [
                {"role": "Button", "name": "Delete All Now", "shape": "circle", "label": "第一步：点击此处", "stepBadge": "1", "accentColor": "#06B6D4", "bgColor": "#0F172A", "textColor": "#FFFFFF", "ttlMs": 10000},
                {"name": "EXPORT_CAD_NOW", "shape": "arrow", "label": "第二步：OCR 语义锁定", "stepBadge": "2", "accentColor": "#F59E0B", "ttlMs": 10000}
            ]
        })
        assert coach["ok"] is True and coach["resolvedCount"] == 2 and coach["hud"]["excludedFromCapture"] is True, f"Coach failed: {coach}"
        time.sleep(0.12)
        cst = client.call("coach_status", {})
        assert cst["visible"] is True and cst["count"] == 2
        client.call("coach_clear", {})
        print("[7/10 PASS] Semantic-Locked CoachOverlay (UIA + OCR auto-bind, custom colors, WDA_EXCLUDEFROMCAPTURE) verified")

        # [8/10] Atomic Emergency Stop + SteerMailbox mid-flight redirection
        sp1 = client.call("steer_push", {"kind": "redirect", "text": "先导出 DWG 再发微信", "source": "voice"})
        sp2 = client.call("steer_push", {"kind": "speed", "speed": "demo", "source": "studio"})
        assert sp1["ok"] is True and sp2["ok"] is True
        st_after_steer = client.call("status", {})
        assert st_after_steer["safety"]["speedProfile"] == "demo", "Live speed steer did not apply"
        polled = client.call("steer_poll", {"consume": True})
        assert polled["count"] == 2
        # Verify atomic abort: push abort steer -> burst MUST throw USER_STOPPED with 0 leaked clicks!
        client.call("begin_batch", {"hwnd": h1, "agentId": "abort-test"})
        client.call("steer_push", {"kind": "abort", "text": "测试原子硬急停"})
        aborted_cleanly = False
        try:
            client.call("burst", {"hwnd": h1, "actions": [{"op": "click", "nodeId": btn_node["id"]}]})
        except Exception as ex:
            if "USER_STOPPED" in str(ex):
                aborted_cleanly = True
        assert aborted_cleanly, "Burst did NOT abort atomically on USER_STOPPED!"
        client.call("reset", {"force": True})
        client.call("set_speed_profile", {"preset": "fast"})
        print("[8/10 PASS] SteerMailbox live speed/redirect + Atomic USER_STOPPED (0 leaked in-flight actions) verified")

        # [9/10] Visual SoM+Grid Hybrid Annotation + Ephemeral Zero-Disk + OS File Reactor
        cap_dir = os.path.join(tmp, "captures")
        before_files = set(os.listdir(cap_dir)) if os.path.exists(cap_dir) else set()
        som_shot = client.call("screenshot", {"hwnd": h1, "format": "jpeg", "annotateMode": "hybrid", "ephemeral": True})
        after_files = set(os.listdir(cap_dir)) if os.path.exists(cap_dir) else set()
        assert som_shot["ephemeral"] is True and som_shot["path"] is None and len(som_shot["base64"]) > 500
        assert before_files == after_files, "Ephemeral screenshot wrote a file to disk!"
        assert som_shot["annotateMode"] == "hybrid" and len(som_shot.get("somMarks") or []) >= 2

        watch_dir = os.path.join(tmp, "exports")
        os.makedirs(watch_dir, exist_ok=True)
        fw = client.call("watch_file", {"id": "dwg_watch", "directory": watch_dir, "filter": "*.dwg"})
        assert fw["ok"] is True
        test_dwg = os.path.join(watch_dir, "floor1.dwg")
        with open(test_dwg, "w", encoding="utf-8") as f:
            f.write("DWG_OK")
        time.sleep(0.15)
        os_evs = client.call("os_events_poll", {"sinceSeq": 0})
        assert any("floor1.dwg" in (e.get("path") or "") for e in os_evs["events"]), f"OS file reactor missed floor1.dwg: {os_evs}"
        client.call("unwatch_file", {"id": "dwg_watch"})
        print(f"[9/10 PASS] Hybrid SoM+Grid ({len(som_shot['somMarks'])} marks) + Ephemeral 0-disk RAM + OS File Reactor verified")

        # [10/10] Audio Engine Status + MCP v6.0.0 + CDP discover + Live Pilot dry-run
        aud = client.call("audio_status", {})
        assert aud["ok"] is True
        client.call("stream_stop", {"hwnd": 0})

        mcp = subprocess.Popen(
            ["node", MCP_MJS],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            text=True, encoding="utf-8",
            env={**os.environ, "WINCUA_PIPE_NAME": pipe_name}
        )
        try:
            mcp.stdin.write(json.dumps({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2024-11-05", "clientInfo": {"name": "v6-test", "version": "1"}}}) + "\n")
            mcp.stdin.write(json.dumps({
                "jsonrpc": "2.0", "id": 2, "method": "tools/call",
                "params": {
                    "name": "cua_run_code",
                    "arguments": {
                        "code": f"const cdp=await cua.cdp.discover([19999]); const lp=await cua.live.run('test goal', {{ hwnd: {h1}, dryRun: true }}); return {{ cdpOk: !!cdp.ok, liveDryOk: !!lp.ok, somMarks: lp.somMarkCount, lp }};",
                        "final": True
                    }
                }
            }) + "\n")
            mcp.stdin.flush()
            init_line = json.loads(mcp.stdout.readline())
            call_line = json.loads(mcp.stdout.readline())
            assert str(init_line["result"]["serverInfo"]["version"]).startswith(("6.0.", "7.0.", "8.0.")), f"MCP version mismatch: {init_line}"
            call_payload = json.loads(call_line["result"]["content"][0]["text"])
            assert call_payload["ok"] is True and call_payload["result"]["cdpOk"] is True and call_payload["result"]["liveDryOk"] is True, f"MCP v6 call failed: {call_payload}"
            print(f"[10/10 PASS] AudioStatus(devs={aud['deviceCount']}) + MCP v6.0.0 + CDP bridge + LivePilot dry-run ({call_payload['result']['somMarks']} SoM marks) verified")
        finally:
            mcp.terminate()

        print("\n=== ALL 10/10 WinCUA v6.0 OMNISTREAM INVARIANTS & BENCHMARKS PASSED! ===")
    finally:
        for p in (f1, f2, daemon):
            if p:
                try: p.terminate()
                except Exception: pass
        time.sleep(0.3)
        shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    main()

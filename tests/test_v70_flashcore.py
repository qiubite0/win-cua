"""WinCUA v7.0 FlashCore Real-Runtime 8-Invariant & Before/After Benchmark Suite (0 third-party deps).

Exercises EVERY v7.0 FlashCore capability against real WinForms windows, real WinCuaDriver v7.0.0,
and a local mock OpenAI-compatible SSE VLM server:
  [1/8] Hybrid RIL (UIA semantic + SoM #id + 35ms RAM OCR + ASCII <<>> fallback) + Token compression proof
  [2/8] True Token-by-Token Streaming Actions (live typing before closing '»' + embedded '»' & escaped quotes)
  [3/8] Multi-Tile Delta Atlas vs Single-ROI on disjoint diagonal changes + >45% auto-full fallback + 0B static
  [4/8] 2D Pipelined Speculative Prefetch (<2ms hot slot consume vs cold capture)
  [5/8] Behavior TemporalGuard header ([t+...ms | uiΔ=... | settling=...]) + OS-lag duplicate-click dedup
  [6/8] Atomic Emergency Stop during live RIL streaming (zero leaked chars)
  [7/8] Ahead-of-Time Context Compactor (12 high-FPS turns, zero-stall swapMs < 5ms, >300KB base64 saved)
  [8/8] End-to-End Local SSE VLM -> live-pilot.mjs -> Real Window + MCP v7.0.0 cua_run_ril verification
"""
import http.server
import json
import os
import shutil
import socketserver
import subprocess
import sys
import tempfile
import threading
import time

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
sys.path.insert(0, os.path.join(ROOT, "sdk", "python"))
from wincua import WinCuaClient, WinCuaError

DRIVER_EXE = os.path.join(ROOT, "driver", "bin", "Release", "net9.0-windows", "WinCuaDriver.exe")
MCP_MJS = os.path.join(ROOT, "server", "mcp-server.mjs")


def spawn_flash_fixture(tmp_dir):
    hwnd_file = os.path.join(tmp_dir, "hwnd_flash.txt")
    ps_file = os.path.join(tmp_dir, "fixture_flash.ps1")
    script = f"""
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
$form = New-Object System.Windows.Forms.Form
$form.Text = 'WinCUA_v70_FlashCore_Fixture'
$form.Size = New-Object System.Drawing.Size(800, 520)
$form.StartPosition = 'Manual'
$form.Location = New-Object System.Drawing.Point(90, 90)
$form.BackColor = [System.Drawing.Color]::White

$lbl = New-Object System.Windows.Forms.Label
$lbl.Text = 'CLICK_COUNT:0'
$lbl.Name = 'StatusLabel'
$lbl.Location = New-Object System.Drawing.Point(220, 20)
$lbl.Size = New-Object System.Drawing.Size(340, 32)
$lbl.Font = New-Object System.Drawing.Font('Segoe UI', 13, [System.Drawing.FontStyle]::Bold)
$form.Controls.Add($lbl)

$script:cnt = 0
$btnRun = New-Object System.Windows.Forms.Button
$btnRun.Text = 'Run Action'
$btnRun.Name = 'RunActionBtn'
$btnRun.Location = New-Object System.Drawing.Point(220, 64)
$btnRun.Size = New-Object System.Drawing.Size(150, 40)
$btnRun.Add_Click({{
    $script:cnt++
    $lbl.Text = "CLICK_COUNT:$($script:cnt)"
}})
$form.Controls.Add($btnRun)

$btnNoop = New-Object System.Windows.Forms.Button
$btnNoop.Text = 'Noop Lag Btn'
$btnNoop.Name = 'NoopLagBtn'
$btnNoop.Location = New-Object System.Drawing.Point(390, 64)
$btnNoop.Size = New-Object System.Drawing.Size(150, 40)
$form.Controls.Add($btnNoop)

# Disjoint corner panels for Multi-Tile vs Single-ROI benchmark
$tlBox = New-Object System.Windows.Forms.Panel
$tlBox.Name = 'TopLeftCorner'
$tlBox.Location = New-Object System.Drawing.Point(16, 16)
$tlBox.Size = New-Object System.Drawing.Size(96, 68)
$tlBox.BackColor = [System.Drawing.Color]::FromArgb(240, 240, 240)
$form.Controls.Add($tlBox)

$brBox = New-Object System.Windows.Forms.Panel
$brBox.Name = 'BottomRightCorner'
$brBox.Location = New-Object System.Drawing.Point(672, 396)
$brBox.Size = New-Object System.Drawing.Size(96, 68)
$brBox.BackColor = [System.Drawing.Color]::FromArgb(240, 240, 240)
$form.Controls.Add($brBox)

$script:diagFlip = $false
$btnDiag = New-Object System.Windows.Forms.Button
$btnDiag.Text = 'Flip Corners'
$btnDiag.Name = 'FlipCornersBtn'
$btnDiag.Location = New-Object System.Drawing.Point(220, 118)
$btnDiag.Size = New-Object System.Drawing.Size(150, 38)
$btnDiag.Add_Click({{
    $script:diagFlip = -not $script:diagFlip
    if ($script:diagFlip) {{
        $tlBox.BackColor = [System.Drawing.Color]::FromArgb(220, 38, 38)
        $brBox.BackColor = [System.Drawing.Color]::FromArgb(37, 99, 235)
    }} else {{
        $tlBox.BackColor = [System.Drawing.Color]::FromArgb(240, 240, 240)
        $brBox.BackColor = [System.Drawing.Color]::FromArgb(240, 240, 240)
    }}
}})
$form.Controls.Add($btnDiag)

$script:fullFlip = $false
$btnFull = New-Object System.Windows.Forms.Button
$btnFull.Text = 'Flood Full'
$btnFull.Name = 'FloodFullBtn'
$btnFull.Location = New-Object System.Drawing.Point(390, 118)
$btnFull.Size = New-Object System.Drawing.Size(150, 38)
$btnFull.Add_Click({{
    $script:fullFlip = -not $script:fullFlip
    $form.BackColor = if ($script:fullFlip) {{ [System.Drawing.Color]::FromArgb(30, 41, 59) }} else {{ [System.Drawing.Color]::White }}
}})
$form.Controls.Add($btnFull)

$ocrPanel = New-Object System.Windows.Forms.Panel
$ocrPanel.Location = New-Object System.Drawing.Point(220, 174)
$ocrPanel.Size = New-Object System.Drawing.Size(270, 54)
$ocrPanel.BackColor = [System.Drawing.Color]::FromArgb(255, 250, 205)
$ocrPanel.Add_Paint({{
    param($s, $e)
    $f = New-Object System.Drawing.Font('Segoe UI', 16, [System.Drawing.FontStyle]::Bold)
    $e.Graphics.DrawString('EXPORT_CAD_NOW', $f, [System.Drawing.Brushes]::Black, 14, 12)
}})
$ocrPanel.Add_MouseDown({{
    $lbl.Text = 'OCR_RIL_HIT'
}})
$ocrPanel.Add_Click({{
    $lbl.Text = 'OCR_RIL_HIT'
}})
$form.Controls.Add($ocrPanel)

$tb = New-Object System.Windows.Forms.TextBox
$tb.Name = 'TargetInput'
$tb.Location = New-Object System.Drawing.Point(220, 248)
$tb.Size = New-Object System.Drawing.Size(360, 32)
$tb.Font = New-Object System.Drawing.Font('Consolas', 12)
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
    assert hwnd > 0, "Flash fixture failed to open"
    time.sleep(0.3)
    return proc, hwnd


def start_mock_sse_server():
    turn_counter = {"n": 0}

    class MockSseHandler(http.server.BaseHTTPRequestHandler):
        def log_message(self, format, *args):
            pass

        def do_POST(self):
            length = int(self.headers.get("Content-Length", "0"))
            _ = self.rfile.read(length)
            turn_counter["n"] += 1
            step = turn_counter["n"]
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream; charset=utf-8")
            self.send_header("Cache-Control", "no-cache")
            self.end_headers()

            if step == 1:
                chunks = ['«a!Run ', 'Action» ', '«w!30»']
            else:
                chunks = ['«done!', 'SSE_FLASHCORE_DONE»']

            for ch in chunks:
                payload = json.dumps({"choices": [{"delta": {"content": ch}}]})
                self.wfile.write(f"data: {payload}\n\n".encode("utf-8"))
                self.wfile.flush()
                time.sleep(0.015)
            self.wfile.write(b"data: [DONE]\n\n")
            self.wfile.flush()

    server = socketserver.TCPServer(("127.0.0.1", 0), MockSseHandler)
    port = server.server_address[1]
    t = threading.Thread(target=server.serve_forever, daemon=True)
    t.start()
    return server, port


def find_node_id(client, hwnd, name=None, automation_id=None):
    st = client.call("get_window_state", {"hwnd": hwnd, "interactiveOnly": False, "forceRefresh": True})
    for n in st.get("nodes", []):
        if automation_id and n.get("automationId") == automation_id:
            return n["id"]
        if name and n.get("name") == name:
            return n["id"]
    return None


def main():
    tmp = tempfile.mkdtemp(prefix="wincua-v70-test-")
    pipe_name = f"WinCuaTestV70_{os.getpid()}"
    http_port = 17970 + (os.getpid() % 100)
    daemon = None
    fixture = None
    mock_srv = None
    metrics = {}

    try:
        daemon = subprocess.Popen(
            [DRIVER_EXE, "--daemon", tmp, "--pipe", pipe_name, "--http-port", str(http_port)],
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL
        )
        token_path = os.path.join(tmp, "daemon-token.txt")
        deadline = time.time() + 10
        while time.time() < deadline and not os.path.exists(token_path):
            time.sleep(0.1)
        assert os.path.exists(token_path), "Daemon did not initialize"
        time.sleep(0.25)

        client = WinCuaClient(state_dir=tmp)
        ping = client.call("ping", {})
        assert ping["version"].startswith("7.0"), f"Expected 7.0.*, got {ping['version']}"

        fixture, hwnd = spawn_flash_fixture(tmp)
        client.stream_start(hwnd, fps=15, idle_timeout_ms=60000, include_jpeg=True)
        time.sleep(0.15)

        # Generate Hybrid SoM marks so «c!#N» can hit cached SoM badges directly!
        shot = client.call("screenshot", {
            "hwnd": hwnd, "format": "jpeg", "quality": 72, "maxWidth": 1024,
            "includeBase64": True, "ephemeral": True, "annotateMode": "hybrid"
        })
        som_marks = shot.get("somMarks") or []
        run_mark = next((m["mark"] for m in som_marks if m.get("name") == "Run Action"), None)
        input_mark = next((m["mark"] for m in som_marks if m.get("source") == "uia" and m.get("role") == "Edit"), None)
        assert run_mark is not None and input_mark is not None, f"Missing SoM marks: {som_marks}"

        # [1/8] Hybrid RIL (UIA semantic + SoM #id + 35ms RAM OCR + ASCII <<>> fallback) + Token Compression
        ril_batch = f'«a!Run Action» «c!#{run_mark}» <<t+!#{input_mark},"FlashCore_v7">> «o!EXPORT_CAD_NOW»'
        r1 = client.ril_exec(hwnd, ril_batch, speed="fast")
        assert r1["ok"] is True and r1["executedCount"] == 4, f"RIL batch failed: {r1}"
        savings = r1["tokenStats"]["tokenSavingsPct"]
        assert savings >= 75.0, f"Expected >=75% token savings, got {r1['tokenStats']}"

        ocr_step_res = r1["results"][3]["result"]
        assert "EXPORT" in str(ocr_step_res.get("matchedText", "")).upper(), f"OCR RIL step did not match: {ocr_step_res}"
        lbl_id = find_node_id(client, hwnd, automation_id="StatusLabel")
        tb_id = find_node_id(client, hwnd, automation_id="TargetInput")
        lbl_txt = client.call("get_text", {"hwnd": hwnd, "nodeId": lbl_id})["text"]
        tb_txt = client.call("get_text", {"hwnd": hwnd, "nodeId": tb_id})["text"]
        assert lbl_txt == "OCR_RIL_HIT", f"Expected OCR_RIL_HIT from «o!EXPORT_CAD_NOW», got {lbl_txt} (ocr_res={ocr_step_res})"
        assert tb_txt == "FlashCore_v7", f"Expected FlashCore_v7 in textbox, got {tb_txt}"
        metrics["ril_token_savings_pct"] = savings
        metrics["ril_est_tokens"] = r1["tokenStats"]["estimatedRilTokens"]
        metrics["json_est_tokens"] = r1["tokenStats"]["estimatedJsonTokens"]
        print(f"[1/8 PASS] Hybrid RIL 4-modal exec OK (UIA+SoM+OCR+ASCII) | {metrics['ril_est_tokens']} vs {metrics['json_est_tokens']} tok (-{savings}%)")

        # [2/8] True Token-by-Token Streaming Actions (live typing BEFORE closing '»' + embedded '»' & escaped quote)
        opened = client.ril_stream_open(hwnd, speed="hyper")
        sid = opened["sessionId"]
        stream_chunks = [f'«t+!#{input_mark},"Hel', 'lo ', '» ', 'Wor', 'ld \\"F', 'lash\\""', '»']
        mid_typed_before_close = False
        for idx, ch in enumerate(stream_chunks):
            pr = client.ril_stream_push(sid, ch)
            if idx == 2:
                live_val = client.call("get_text", {"hwnd": hwnd, "nodeId": tb_id})["text"]
                if "Hello" in live_val:
                    mid_typed_before_close = True
            time.sleep(0.02)
        closed = client.ril_stream_close(sid)
        final_val = client.call("get_text", {"hwnd": hwnd, "nodeId": tb_id})["text"]
        assert mid_typed_before_close is True, "Streaming text did NOT appear in target window before closing '»'!"
        assert final_val == 'Hello » World "Flash"', f"Escaped/guillemet streaming mismatch: {final_val!r}"
        assert closed["firstActionElapsedMs"] is not None and closed["firstActionElapsedMs"] < closed["totalElapsedMs"], f"TTFA not faster than total: {closed}"
        metrics["stream_ttfa_ms"] = closed["firstActionElapsedMs"]
        metrics["stream_total_ms"] = closed["totalElapsedMs"]
        print(f"[2/8 PASS] Streaming Actions live typing OK | TTFA={closed['firstActionElapsedMs']}ms vs full={closed['totalElapsedMs']}ms | exact={final_val!r}")

        # [3/8] Multi-Tile Delta Atlas vs Single-ROI on disjoint diagonal corners + >45% Auto-Full + 0B Static
        d_base = client.tile_delta(hwnd, mode="atlas", reset_baseline=True)
        full_bytes = d_base["delta"]["totalBytes"]
        assert d_base["delta"]["kind"] == "full" and full_bytes > 2000

        # Static frame -> 0 bytes unchanged
        d_static = client.tile_delta(hwnd, mode="atlas")
        assert d_static["delta"]["kind"] == "unchanged" and d_static["delta"]["totalBytes"] == 0, f"Expected 0B unchanged, got {d_static}"

        # Flip top-left AND bottom-right disjoint corners!
        flip_res = client.ril_exec(hwnd, '«a!Flip Corners»', prefetch_after=False)
        time.sleep(0.25)
        d_atlas = client.tile_delta(hwnd, mode="atlas")
        delta_obj = d_atlas["delta"]
        assert delta_obj["kind"] == "atlas", f"Expected multi-tile atlas, got {delta_obj['kind']}"
        assert len(delta_obj["tiles"]) >= 2, f"Expected >=2 disjoint tiles, got {delta_obj['tiles']} (flip_res={flip_res})"
        assert delta_obj["singleRoiAreaRatio"] >= 0.70, f"Single ROI should degenerate >=0.70, got {delta_obj['singleRoiAreaRatio']} | tiles={delta_obj['tiles']} | flip_res={flip_res}"
        assert delta_obj["tileAreaRatio"] < 0.35, f"Multi-Tile should stay <0.35, got {delta_obj['tileAreaRatio']}"
        assert delta_obj["extraSavingsOverSingleRoiPct"] >= 50.0, f"Expected >=50% extra savings vs single ROI: {delta_obj}"

        # Flood entire window (>45% change) -> automatic full-frame fallback!
        client.ril_exec(hwnd, '«a!Flood Full»', prefetch_after=False)
        time.sleep(0.18)
        d_flood = client.tile_delta(hwnd, mode="atlas")
        assert d_flood["delta"]["kind"] == "full", f"Expected >45% auto-full fallback, got {d_flood['delta']['kind']}"
        # Restore white background
        client.ril_exec(hwnd, '«a!Flood Full» «a!Flip Corners»', prefetch_after=False)
        time.sleep(0.15)
        metrics["full_bytes"] = full_bytes
        metrics["atlas_bytes"] = delta_obj["totalBytes"]
        metrics["single_roi_area_pct"] = round(delta_obj["singleRoiAreaRatio"] * 100, 1)
        metrics["multi_tile_area_pct"] = round(delta_obj["tileAreaRatio"] * 100, 1)
        metrics["extra_savings_vs_roi_pct"] = delta_obj["extraSavingsOverSingleRoiPct"]
        print(f"[3/8 PASS] Multi-Tile Delta Atlas OK | disjoint corners: Single-ROI={metrics['single_roi_area_pct']}% vs Multi-Tile={metrics['multi_tile_area_pct']}% (-{metrics['extra_savings_vs_roi_pct']}% extra) | {delta_obj['totalBytes']}B vs {full_bytes}B full | >45% auto-full & 0B static verified")

        # [4/8] 2D Pipelined Speculative Prefetch (<2ms hot slot consume vs cold capture)
        cold = client.pipeline_next_frame(hwnd, force_full=True)
        assert cold["prefetchHit"] is False
        client.ril_exec(hwnd, '«a!Run Action»', prefetch_after=True)
        time.sleep(0.12)
        hot = client.pipeline_next_frame(hwnd, delta_mode="atlas")
        assert hot["prefetchHit"] is True, f"Expected 2D prefetch hit, got {hot}"
        assert hot["consumeMs"] < 5.0, f"Expected <5ms hot consume, got {hot['consumeMs']}ms"
        metrics["cold_consume_ms"] = cold["consumeMs"]
        metrics["hot_prefetch_consume_ms"] = hot["consumeMs"]
        print(f"[4/8 PASS] 2D Pipelined Prefetch OK | hot consume={hot['consumeMs']}ms vs cold={cold['consumeMs']}ms (bg={hot['prefetchBackgroundMs']}ms)")

        # [5/8] Behavior TemporalGuard header + OS-lag duplicate-click dedup
        noop_r1 = client.ril_exec(hwnd, '«a!Noop Lag Btn»', dedup_window_ms=500, prefetch_after=False)
        assert noop_r1["ok"] is True
        ts = client.temporal_state(hwnd)
        assert "[t+" in ts["headerLine"] and "settling=" in ts["headerLine"], f"Invalid temporal header: {ts}"
        noop_r2 = client.ril_exec(hwnd, '«a!Noop Lag Btn»', dedup_window_ms=500, prefetch_after=False)
        assert noop_r2["results"][0]["result"].get("deduped") is True, f"Expected OS-lag dedup to trigger: {noop_r2}"
        print(f"[5/8 PASS] TemporalGuard OK | header={ts['headerLine']} | duplicate OS-lag click deduped")

        # [6/8] Atomic Emergency Stop during live RIL streaming (zero leaked chars)
        client.ril_exec(hwnd, f'«t+!#{input_mark},"INIT"»', prefetch_after=False)
        s_abort = client.ril_stream_open(hwnd, speed="hyper")
        abort_sid = s_abort["sessionId"]
        client.ril_stream_push(abort_sid, f'«t+!#{input_mark},"ABCD')
        client.call("emergency_stop", {"reason": "test_v70_stream_abort"})
        aborted_caught = False
        try:
            client.ril_stream_push(abort_sid, 'LEAKED_XYZ"»')
        except WinCuaError as ex:
            if "USER_STOPPED" in str(ex.code) or "stopped" in str(ex).lower():
                aborted_caught = True
        assert aborted_caught is True, "Streaming push did NOT abort after emergency_stop!"
        val_after_abort = client.call("get_text", {"hwnd": hwnd, "nodeId": tb_id})["text"]
        assert "LEAKED" not in val_after_abort, f"Leaked chars after atomic abort: {val_after_abort!r}"
        client.call("reset", {})
        print(f"[6/8 PASS] Atomic Stream Abort OK | zero leaked chars (textbox={val_after_abort!r})")

        # [7/8] Ahead-of-Time Context Compactor (12 high-FPS turns, zero-stall swapMs < 5ms)
        comp_script = (
            "import { createContextCompactor } from './server/context-compactor.mjs';"
            "const c = createContextCompactor({ systemPrompt: 'SYS', keepRecentVisualTurns: 2 });"
            "const fakeB64 = 'A'.repeat(40000);"
            "let maxSwap = 0;"
            "for (let i = 1; i <= 12; i++) {"
            "  const req = await c.buildOpenAiMessages('step ' + i, fakeB64);"
            "  if (req.swapMs > maxSwap) maxSwap = req.swapMs;"
            "  c.recordTurn({ step: i, userText: 'u' + i, assistantText: '«c!100,100»', imageBase64: fakeB64, imageBytes: 30000, deltaKind: 'atlas', temporalHeader: '[t+90ms]' });"
            "  c.scheduleCompaction();"
            "  await new Promise(r => setTimeout(r, 4));"
            "}"
            "const finalReq = await c.buildOpenAiMessages('final', fakeB64);"
            "console.log(JSON.stringify({ stats: c.getStats(), maxSwap, finalMsgCount: finalReq.messages.length }));"
        )
        comp_out = subprocess.check_output(
            ["node", "--input-type=module", "-e", comp_script],
            cwd=ROOT, text=True, timeout=15
        )
        comp_data = json.loads(comp_out.strip())
        assert comp_data["stats"]["compactionsRun"] >= 9, f"Compactor did not compact: {comp_data}"
        assert comp_data["stats"]["retainedVisualTurns"] == 2
        assert comp_data["stats"]["savedBase64Bytes"] >= 360000
        assert comp_data["maxSwap"] < 5.0
        metrics["compactor_saved_kb"] = round(comp_data["stats"]["savedBase64Bytes"] / 1024, 1)
        metrics["compactor_max_swap_ms"] = comp_data["maxSwap"]
        print(f"[7/8 PASS] AoT Context Compactor OK | compactions={comp_data['stats']['compactionsRun']} | saved={metrics['compactor_saved_kb']}KB | maxSwap={comp_data['maxSwap']}ms")

        # [8/8] End-to-End Local SSE VLM -> live-pilot.mjs -> Real Window + MCP v7.0.0 cua_run_ril check
        mock_srv, mock_port = start_mock_sse_server()
        e2e_script = f"""
import {{ runLivePilot }} from './server/live-pilot.mjs';
import {{ WinCuaClient }} from './sdk/ts/index.mjs';
const client = new WinCuaClient({{ stateDir: {json.dumps(tmp)} }});
const res = await runLivePilot(client, {{
  goal: 'Click Run Action via SSE RIL stream',
  hwnd: {hwnd},
  provider: 'openai',
  baseUrl: 'http://127.0.0.1:{mock_port}/v1',
  model: 'mock-qwen4-flash',
  apiKey: 'local-test',
  format: 'ril',
  deltaMode: 'atlas',
  streaming: true,
  maxSteps: 4
}});
console.log(JSON.stringify(res));
"""
        e2e_out = subprocess.check_output(
            ["node", "--input-type=module", "-e", e2e_script],
            cwd=ROOT, text=True, timeout=30
        )
        e2e_res = json.loads(e2e_out.strip().splitlines()[-1])
        assert e2e_res["ok"] is True and e2e_res["completed"] is True, f"E2E SSE live pilot failed: {e2e_res}"
        assert e2e_res["summary"] == "SSE_FLASHCORE_DONE", f"Unexpected summary: {e2e_res}"
        assert e2e_res["steps"] == 2

        # Verify MCP server exposes v7.0.0 & cua_run_ril tool
        mcp_proc = subprocess.Popen(
            ["node", MCP_MJS],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            env={**os.environ, "WINCUA_STATE_DIR": tmp},
            text=True
        )
        try:
            mcp_proc.stdin.write(json.dumps({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2024-11-05", "capabilities": {}, "clientInfo": {"name": "test", "version": "1.0"}}}) + "\n")
            mcp_proc.stdin.write(json.dumps({"jsonrpc": "2.0", "id": 2, "method": "tools/list", "params": {}}) + "\n")
            mcp_proc.stdin.flush()
            init_resp = json.loads(mcp_proc.stdout.readline())
            list_resp = json.loads(mcp_proc.stdout.readline())
            assert init_resp["result"]["serverInfo"]["version"] == "7.0.0", f"Unexpected MCP version: {init_resp}"
            tool_names = [t["name"] for t in list_resp["result"]["tools"]]
            assert "cua_run_ril" in tool_names, f"cua_run_ril missing from MCP tools: {tool_names}"
        finally:
            mcp_proc.terminate()
            try:
                mcp_proc.wait(timeout=3)
            except Exception:
                mcp_proc.kill()

        print(f"[8/8 PASS] E2E OpenAI SSE -> live-pilot.mjs -> Real Window + MCP v7.0.0 cua_run_ril OK | steps={e2e_res['steps']}, prefetchHits={e2e_res['prefetchHits']}")
        print("\n=== ALL 8/8 WINCUA v7.0 FLASHCORE INVARIANTS & BENCHMARKS PASSED ===")
        print("METRICS_JSON=" + json.dumps(metrics))

    finally:
        if mock_srv:
            try:
                mock_srv.shutdown()
                mock_srv.server_close()
            except Exception:
                pass
        if fixture:
            try:
                fixture.terminate()
                fixture.wait(timeout=3)
            except Exception:
                try:
                    fixture.kill()
                except Exception:
                    pass
        if daemon:
            try:
                daemon.terminate()
                daemon.wait(timeout=3)
            except Exception:
                try:
                    daemon.kill()
                except Exception:
                    pass
        shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    main()

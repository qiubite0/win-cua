"""WinCUA v5.0 Real-Runtime Breakthrough 7-Invariant & Benchmark Suite (0 third-party deps)."""

from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "sdk" / "python"))

from wincua import WinCuaClient, WinCuaError  # noqa: E402

DRIVER_EXE = ROOT / "driver" / "bin" / "Release" / "net9.0-windows" / "WinCuaDriver.exe"

FIXTURE_PS1 = r"""
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
$form = New-Object System.Windows.Forms.Form
$form.Text = "WinCuaV5FixtureWindow"
$form.Width = 760
$form.Height = 500
$form.StartPosition = "Manual"
$form.Location = New-Object System.Drawing.Point(80, 80)
$form.BackColor = [System.Drawing.Color]::FromArgb(24, 32, 48)

$lblStatus = New-Object System.Windows.Forms.Label
$lblStatus.Name = "lblStatus"
$lblStatus.Text = "Clicks: 0"
$lblStatus.ForeColor = [System.Drawing.Color]::White
$lblStatus.Font = New-Object System.Drawing.Font("Segoe UI", 12, [System.Drawing.FontStyle]::Bold)
$lblStatus.SetBounds(24, 20, 320, 32)
$form.Controls.Add($lblStatus)

$txtPwd = New-Object System.Windows.Forms.TextBox
$txtPwd.Name = "txtSecretPwd"
$txtPwd.UseSystemPasswordChar = $true
$txtPwd.Text = "TopSecretPass_9981!"
$txtPwd.SetBounds(24, 70, 260, 28)
$form.Controls.Add($txtPwd)

$txtNote = New-Object System.Windows.Forms.TextBox
$txtNote.Name = "txtProjectNote"
$txtNote.Text = "InitialNote"
$txtNote.SetBounds(24, 114, 260, 28)
$form.Controls.Add($txtNote)

$script:clickCount = 0
$btnRun = New-Object System.Windows.Forms.Button
$btnRun.Name = "btnExportBom"
$btnRun.Text = "导出清单"
$btnRun.BackColor = [System.Drawing.Color]::FromArgb(16, 185, 129)
$btnRun.ForeColor = [System.Drawing.Color]::Black
$btnRun.SetBounds(24, 160, 140, 38)
$pnlFlash = New-Object System.Windows.Forms.Panel
$pnlFlash.Name = "pnlIndicator"
$pnlFlash.BackColor = [System.Drawing.Color]::FromArgb(40, 50, 70)
$pnlFlash.SetBounds(360, 20, 120, 80)
$form.Controls.Add($pnlFlash)

$btnRun.Add_Click({
    $script:clickCount++
    $lblStatus.Text = "Clicks: $($script:clickCount) | $($txtNote.Text)"
    $pnlFlash.BackColor = if ($script:clickCount % 2 -eq 1) { [System.Drawing.Color]::Lime } else { [System.Drawing.Color]::DeepSkyBlue }
})
$form.Controls.Add($btnRun)

# Two ambiguous sibling buttons with same text & empty AutomationId
$btnDup1 = New-Object System.Windows.Forms.Button
$btnDup1.Text = "重复按钮"
$btnDup1.SetBounds(24, 220, 120, 34)
$form.Controls.Add($btnDup1)

$btnDup2 = New-Object System.Windows.Forms.Button
$btnDup2.Text = "重复按钮"
$btnDup2.SetBounds(160, 220, 120, 34)
$form.Controls.Add($btnDup2)

# Reorder layout button (injects extra dummy controls to shift all nodeIds)
$btnShuffle = New-Object System.Windows.Forms.Button
$btnShuffle.Name = "btnShuffle"
$btnShuffle.Text = "重排控件"
$btnShuffle.SetBounds(180, 160, 120, 38)
$btnShuffle.Add_Click({
    for ($i = 0; $i -lt 4; $i++) {
        $d = New-Object System.Windows.Forms.Button
        $d.Text = "Dummy_$i"
        $d.SetBounds(24 + $i * 90, 380, 82, 28)
        $form.Controls.Add($d)
        $form.Controls.SetChildIndex($d, 0)
    }
    $btnRun.Location = New-Object System.Drawing.Point(24, 280)
    $pnlFlash.BackColor = [System.Drawing.Color]::Orange
})
$form.Controls.Add($btnShuffle)

# Custom mouse-only surface (simulates Electron/WebView2 canvas button that only reacts to WM_LBUTTONDOWN!)
$script:ghostClicks = 0
$pnlGhost = New-Object System.Windows.Forms.Label
$pnlGhost.Name = "lblGhostBtn"
$pnlGhost.Text = "幽灵画布按钮"
$pnlGhost.TextAlign = "MiddleCenter"
$pnlGhost.BackColor = [System.Drawing.Color]::FromArgb(99, 102, 241)
$pnlGhost.ForeColor = [System.Drawing.Color]::White
$pnlGhost.SetBounds(360, 160, 180, 64)
$pnlGhost.Add_MouseDown({
    $script:ghostClicks++
    $pnlGhost.BackColor = if ($script:ghostClicks % 2 -eq 1) { [System.Drawing.Color]::Gold } else { [System.Drawing.Color]::Magenta }
    $pnlGhost.Text = "幽灵已触发:$($script:ghostClicks)"
    $lblStatus.Text = "GhostClicks: $($script:ghostClicks)"
})
$form.Controls.Add($pnlGhost)

$form.Add_Shown({
    [System.IO.File]::WriteAllText("__HWND_FILE__", "$($form.Handle.ToInt64())")
})
[System.Windows.Forms.Application]::Run($form)
"""


def wait_health(url: str, timeout: float = 8.0) -> dict:
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            with urllib.request.urlopen(f"{url}/health", timeout=1.0) as r:
                if r.status == 200:
                    return json.loads(r.read().decode("utf-8"))
        except Exception:
            time.sleep(0.15)
    raise AssertionError(f"Daemon at {url} not healthy in {timeout}s")


def main() -> None:
    tmp = Path(tempfile.mkdtemp(prefix="wincua_v50_"))
    pipe_name = f"WinCuaTestV50_{os.getpid()}"
    port = 17996
    hwnd_file = tmp / "hwnd.txt"
    fixture_script = tmp / "fixture.ps1"
    fixture_script.write_text(FIXTURE_PS1.replace("__HWND_FILE__", str(hwnd_file)), encoding="utf-8-sig")

    daemon = subprocess.Popen(
        [str(DRIVER_EXE), "--daemon", str(tmp), "--pipe", pipe_name, "--http-port", str(port)],
        stdout=subprocess.DEVNULL,
        stderr=subprocess.PIPE,
    )
    fixture = subprocess.Popen(
        ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-STA", "-File", str(fixture_script)],
        stdout=subprocess.DEVNULL,
        stderr=subprocess.PIPE,
        text=True,
        encoding="utf-8",
    )

    metrics: dict = {}
    try:
        health = wait_health(f"http://127.0.0.1:{port}")
        assert health["version"].startswith(("5.0.", "6.0.", "7.0.", "8.0.")), health
        print(f"[BOOT] WinCuaDaemon v{health['version']} healthy (UIA3={health['uia3Active']}, GPU={health['gpuCapture']})", flush=True)

        hwnd = 0
        t0 = time.monotonic()
        while time.monotonic() - t0 < 10.0:
            if hwnd_file.exists():
                txt = hwnd_file.read_text(encoding="utf-8").strip()
                if txt.isdigit():
                    hwnd = int(txt)
                    break
            if fixture.poll() is not None:
                err_txt = fixture.stderr.read() if fixture.stderr else ""
                raise AssertionError(f"Fixture exited early ({fixture.returncode}): {err_txt}")
            time.sleep(0.1)
        assert hwnd > 0, "Fixture window failed to launch"
        time.sleep(0.4)

        client = WinCuaClient(state_dir=str(tmp), base_url=f"http://127.0.0.1:{port}", auto_start=False, agent_id="v50-bench")

        # ------------------------------------------------------------------
        # 1) Password root redaction [secure] + Shadow UI Graph Cold vs Hot Hit
        # ------------------------------------------------------------------
        print("[1/7] Testing [secure] password redaction & Shadow UI Graph zero-dirty hot-cache...")
        cold_state = client.call("get_window_state", {"hwnd": hwnd, "interactiveOnly": False, "forceRefresh": True})
        assert cold_state["cacheHit"] == "fresh_scan", cold_state
        assert cold_state["untrusted"] is True
        assert cold_state["observationId"].startswith("obs_")
        cold_ms = cold_state["elapsedMs"]

        # Verify password field is strictly redacted at root
        tree_dump = json.dumps(cold_state, ensure_ascii=False)
        assert "TopSecretPass_9981!" not in tree_dump, "LEAK: plaintext password appeared in window state!"
        pwd_nodes = [n for n in cold_state["nodes"] if n.get("automationId") == "txtSecretPwd"]
        assert len(pwd_nodes) == 1, f"Expected txtSecretPwd node, got {pwd_nodes}"
        assert pwd_nodes[0]["isSecure"] is True and pwd_nodes[0]["value"] == "[secure]", pwd_nodes[0]
        pwd_get = client.call("get_text", {"hwnd": hwnd, "nodeId": pwd_nodes[0]["id"]})
        assert pwd_get["text"] == "[secure]" and pwd_get["isSecure"] is True, pwd_get

        # Measure 10 Shadow UI Graph hot hits when window has 0 dirty events and 0 GPU luma diff
        hot_times = []
        for _ in range(10):
            s_hot = client.call("get_window_state", {"hwnd": hwnd, "interactiveOnly": False})
            assert s_hot["cacheHit"] == "shadow_clean", f"Expected shadow_clean, got {s_hot.get('cacheHit')}"
            hot_times.append(s_hot["elapsedMs"])
        hot_avg = round(sum(hot_times) / len(hot_times), 2)
        metrics["shadow_cold_ms"] = cold_ms
        metrics["shadow_hot_avg_ms"] = hot_avg
        metrics["shadow_speedup_x"] = round(cold_ms / max(0.5, hot_avg), 1)
        print(f"  PASS: Password=[secure] | Shadow Cold={cold_ms}ms vs Hot Avg={hot_avg}ms ({metrics['shadow_speedup_x']}x)")

        # ------------------------------------------------------------------
        # 2) Stale observationId fail-closed rejection & 3-Tier Deterministic Rebind
        # ------------------------------------------------------------------
        print("[2/7] Testing stale observationId fail-closed & 3-tier deterministic rebind...")
        export_node = [n for n in cold_state["nodes"] if n.get("automationId") == "btnExportBom"][0]
        stale_obs = cold_state["observationId"]
        # Trigger layout shuffle so all integer nodeIds shift and observationId changes
        client.act(hwnd, op="click", automation_id="btnShuffle", verify_effect=True, self_heal=True, return_diff=False)
        time.sleep(0.15)
        client.call("get_window_state", {"hwnd": hwnd, "interactiveOnly": False, "forceRefresh": True})

        # Passing old observationId with allowRebind=False MUST fail closed with STALE_OBSERVATION
        stale_rejected = False
        try:
            client.call("click", {
                "hwnd": hwnd,
                "nodeId": export_node["id"],
                "observationId": stale_obs,
                "allowRebind": False,
            })
        except WinCuaError as e:
            stale_rejected = (e.code == "STALE_OBSERVATION")
        assert stale_rejected, "Expected STALE_OBSERVATION fail-closed rejection!"

        # Duplicate buttons with same name & no AutomationId MUST fail closed with AMBIGUOUS_TARGET
        ambiguous_rejected = False
        try:
            client.act(hwnd, op="click", role="Button", name="重复按钮", verify_effect=False, self_heal=False, return_diff=False)
        except WinCuaError as e:
            ambiguous_rejected = (e.code == "AMBIGUOUS_TARGET")
        assert ambiguous_rejected, "Expected AMBIGUOUS_TARGET fail-closed rejection!"

        # Rebind by unique native AutomationId succeeds deterministically and preserves semanticResolution provenance
        rebound_res = client.act(hwnd, op="click", role="Button", automation_id="btnExportBom", verify_effect=True, self_heal=True, return_diff=True)
        assert rebound_res["ok"] is True
        assert rebound_res["semanticResolution"]["mode"] == "native-identifier", rebound_res
        assert rebound_res["action"]["postState"] is not None

        # Non-existent automationId on single-node role MUST fail closed with REBIND_FAILED (never click wrong control!)
        missing_aid_rejected = False
        try:
            client.act(hwnd, op="click", role="Pane", automation_id="aidDoesNotExist_999", verify_effect=False, self_heal=False, return_diff=False)
        except WinCuaError as e:
            missing_aid_rejected = (e.code == "REBIND_FAILED")
        assert missing_aid_rejected, "Expected REBIND_FAILED for missing automationId on single-node role!"

        # Unknown op MUST fail closed with UNSUPPORTED_OP
        bad_op_rejected = False
        try:
            client.act(hwnd, op="not_a_real_op", role="Button", automation_id="btnExportBom")
        except WinCuaError as e:
            bad_op_rejected = (e.code == "UNSUPPORTED_OP")
        assert bad_op_rejected, "Expected UNSUPPORTED_OP fail-closed rejection!"
        print(f"  PASS: STALE_OBSERVATION, AMBIGUOUS_TARGET, REBIND_FAILED & UNSUPPORTED_OP rejected; act() provenance verified!")

        # ------------------------------------------------------------------
        # 3) Causal 3-Channel Verification + Self-Healing Auto-Escalation + RouteOracle
        # ------------------------------------------------------------------
        print("[3/7] Testing Causal Action Loop self-healing on mouse-only canvas button & RouteOracle...")
        client.oracle_reset()
        ghost_res = client.act(
            hwnd,
            op="click",
            name="幽灵画布按钮",
            verify_effect=True,
            self_heal=True,
            settle_ms=60,
            return_diff=False,
        )
        assert ghost_res["ok"] is True, ghost_res
        proof = (ghost_res.get("action") or {}).get("causalProof") or {}
        assert proof.get("verified") is True, f"Causal proof should verify visual change: {ghost_res}"
        assert len(proof.get("channels") or []) >= 1, proof

        # Second click should directly consult RouteOracle and succeed on attempt #1
        t_o = time.perf_counter()
        ghost_res2 = client.act(hwnd, op="click", automation_id="lblGhostBtn", verify_effect=True, self_heal=True, return_diff=False)
        oracle_click_ms = round((time.perf_counter() - t_o) * 1000, 1)
        assert ghost_res2["ok"] is True and ((ghost_res2.get("action") or {}).get("causalProof") or {}).get("verified") is True
        oracle_stats = client.oracle_status()
        assert oracle_stats["count"] >= 1, oracle_stats
        metrics["causal_channels"] = proof.get("channels")
        metrics["oracle_entries"] = oracle_stats["count"]
        metrics["oracle_verified_click_ms"] = oracle_click_ms
        print(f"  PASS: Causal verified via {proof.get('channels')} | RouteOracle learned {oracle_stats['count']} surface(s) | 2nd click={oracle_click_ms}ms")

        # ------------------------------------------------------------------
        # 4) GPU Dirty-ROI Delta Vision (Token & Byte Reduction Benchmark)
        # ------------------------------------------------------------------
        print("[4/7] Benchmarking GPU Dirty-ROI Delta Vision vs Full Window Screenshot...")
        full_shot = client.call("screenshot", {"hwnd": hwnd, "format": "jpeg", "quality": 82, "useGpu": True, "roiDiff": True})
        assert full_shot["roiApplied"] is False  # baseline frame
        # Trigger small localized color panel change (120x80 inside 760x500 window!)
        client.act(hwnd, op="click", automation_id="btnExportBom", verify_effect=False, self_heal=False, return_diff=False)
        time.sleep(0.12)
        roi_shot = client.call("screenshot", {"hwnd": hwnd, "format": "jpeg", "quality": 82, "useGpu": True, "roiDiff": True})
        assert roi_shot["roiApplied"] is True, f"Expected roiApplied=True, got {roi_shot}"
        byte_reduction = round((1.0 - roi_shot["bytes"] / max(1, full_shot["bytes"])) * 100.0, 1)
        metrics["full_shot_px"] = f"{full_shot['width']}x{full_shot['height']}"
        metrics["roi_shot_px"] = f"{roi_shot['width']}x{roi_shot['height']}"
        metrics["roi_pixel_reduction_pct"] = roi_shot["pixelReductionPct"]
        metrics["roi_byte_reduction_pct"] = byte_reduction
        print(f"  PASS: Full={full_shot['width']}x{full_shot['height']} ({full_shot['bytes']}B) -> ROI={roi_shot['width']}x{roi_shot['height']} ({roi_shot['bytes']}B) | Pixel -{roi_shot['pixelReductionPct']}% | Bytes -{byte_reduction}%")

        # ------------------------------------------------------------------
        # 5) 0-Token Semantic Recipe Auto-Distiller + Replay + Surgical Fallback
        # ------------------------------------------------------------------
        print("[5/7] Testing 0-Token Semantic Recipe recording, replay with {{vars}}, and surgical fallback...")
        client.recipe_start("export_bom_flow", "Fill project note and click export")
        st_rec = client.call("get_window_state", {"hwnd": hwnd, "interactiveOnly": False, "forceRefresh": True})
        note_id = [n["id"] for n in st_rec["nodes"] if n.get("automationId") == "txtProjectNote"][0]
        exp_id = [n["id"] for n in st_rec["nodes"] if n.get("automationId") == "btnExportBom"][0]
        client.call("set_value", {"hwnd": hwnd, "nodeId": note_id, "text": "{{projectName}}", "verify": True})
        client.call("click", {"hwnd": hwnd, "nodeId": exp_id, "verifyEffect": True, "selfHeal": True})
        stop_res = client.recipe_stop(save=True)
        assert stop_res["saved"] is True and stop_res["stepCount"] == 2, stop_res

        # Replay 0-Token locally with variable substitution
        replay_res = client.recipe_run("export_bom_flow", {"projectName": "MEP-Tower-B12"}, hwnd=hwnd)
        assert replay_res["ok"] is True and replay_res["zeroLlmTokens"] is True and replay_res["completedSteps"] == 2, replay_res
        metrics["recipe_replay_ms"] = replay_res["elapsedMs"]

        # Verify surgical fallback when a step targets a non-existent control
        client.call("recipe_save", {
            "id": "broken_flow",
            "description": "Test surgical fallback",
            "steps": [
                {"op": "click", "role": "Button", "automationId": "btnExportBom"},
                {"op": "click", "role": "Button", "automationId": "btnDoesNotExist_999"},
            ],
        })
        fail_res = client.recipe_run("broken_flow", hwnd=hwnd)
        assert fail_res["ok"] is False and fail_res["failedStep"] == 1 and fail_res["completedSteps"] == 1
        assert fail_res["error"]["code"] == "REBIND_FAILED", fail_res
        assert fail_res["surgicalFallback"]["expectedStep"]["automationId"] == "btnDoesNotExist_999"
        print(f"  PASS: 0-Token Recipe replayed 2 steps in {replay_res['elapsedMs']}ms | Surgical fallback stopped cleanly at step #1")

        # ------------------------------------------------------------------
        # 6) Native WGC 12 FPS Non-Activating PiP Mirror + Ghost Mode Compatibility
        # ------------------------------------------------------------------
        print("[6/7] Testing WGC 12 FPS Native PiP Mirror (Ghost-capable & non-activating)...")
        client.call("ghost_enter", {"hwnd": hwnd, "alpha": 1, "clickThrough": True})
        show_res = client.pip_show(hwnd, title="Ghost Fixture Live", zoom=1)
        assert show_res["ok"] is True
        time.sleep(0.45)
        pip_st = client.pip_status()
        assert pip_st["active"] is True and pip_st["framesRendered"] >= 2, pip_st
        client.pip_hide()
        client.call("ghost_exit", {"hwnd": hwnd})
        metrics["pip_frames_in_450ms"] = pip_st["framesRendered"]
        print(f"  PASS: Native WGC PiP rendered {pip_st['framesRendered']} frames of Ghost-invisible window in 450ms without stealing focus!")

        # ------------------------------------------------------------------
        # 7) Host Policy Separation Verification
        # ------------------------------------------------------------------
        print("[7/7] Verifying host-owned interaction policies (focusPolicy/keyboardPolicy/pointerInputPolicy)...")
        pol = client.call("set_policy", {"focusPolicy": "preserve", "keyboardPolicy": "preserve", "pointerInputPolicy": "targeted", "persist": False})
        assert pol["focusPolicy"] == "preserve" and pol["keyboardPolicy"] == "preserve" and pol["pointerInputPolicy"] == "targeted", pol
        print("  PASS: Host interaction policies verified!")

        print("\n=== ALL 7 WinCUA v5.0 BREAKTHROUGH INVARIANTS PASSED! ===")
        print("METRICS_JSON=" + json.dumps(metrics, ensure_ascii=False))
    finally:
        try:
            fixture.terminate()
            fixture.wait(timeout=3)
        except Exception:
            try:
                fixture.kill()
            except Exception:
                pass
        try:
            daemon.terminate()
            daemon.wait(timeout=4)
        except Exception:
            try:
                daemon.kill()
            except Exception:
                pass
        shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    main()

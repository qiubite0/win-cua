"""Zero-dependency Python SDK for WinCUA v6.0 OmniStream (Unrestricted Real-Time OS Kernel)."""

from __future__ import annotations

import asyncio
import json
import os
import subprocess
import time
import urllib.error
import urllib.request
import uuid
from contextlib import contextmanager
from pathlib import Path
from typing import Any, Dict, Iterator, List, Optional, Union


class WinCuaError(RuntimeError):
    def __init__(self, code: str, message: str, details: Any = None) -> None:
        super().__init__(f"[{code}] {message}")
        self.code = code
        self.message = message
        self.details = details


def _default_plugin_root() -> Path:
    env_root = os.environ.get("WINCUA_ROOT")
    if env_root:
        return Path(env_root)
    return Path(__file__).resolve().parents[3]


class WinHandle:
    """Ergonomic handle wrapping a Windows HWND."""

    def __init__(self, client: "WinCuaClient", hwnd: int) -> None:
        self.client = client
        self.hwnd = int(hwnd)

    def info(self) -> Dict[str, Any]:
        return self.client.call("window_info", {"hwnd": self.hwnd})

    def state(
        self,
        *,
        diff_only: bool = False,
        include_dialogs: bool = True,
        include_screenshot: bool = False,
        max_depth: int = 6,
        max_nodes: int = 250,
    ) -> Dict[str, Any]:
        return self.client.call(
            "get_window_state",
            {
                "hwnd": self.hwnd,
                "diffOnly": diff_only,
                "includeDialogs": include_dialogs,
                "includeScreenshot": include_screenshot,
                "maxDepth": max_depth,
                "maxNodes": max_nodes,
            },
        )

    def tree(self, *, max_depth: int = 6, max_nodes: int = 300, interactive_only: bool = False) -> Dict[str, Any]:
        return self.client.call(
            "get_tree",
            {"hwnd": self.hwnd, "maxDepth": max_depth, "maxNodes": max_nodes, "interactiveOnly": interactive_only},
        )

    def find(
        self,
        *,
        role: Optional[str] = None,
        name: Optional[str] = None,
        name_contains: Optional[str] = None,
        automation_id: Optional[str] = None,
        refresh: bool = False,
    ) -> List[Dict[str, Any]]:
        res = self.client.call(
            "find_nodes",
            {
                "hwnd": self.hwnd,
                "role": role,
                "name": name,
                "nameContains": name_contains,
                "automationId": automation_id,
                "refresh": refresh,
            },
        )
        return res.get("nodes", [])

    def click(
        self,
        *,
        node_id: Optional[int] = None,
        x: Optional[int] = None,
        y: Optional[int] = None,
        button: str = "left",
        clicks: int = 1,
        mode: str = "auto",
        force: bool = False,
    ) -> Dict[str, Any]:
        return self.client.call(
            "click",
            {
                "hwnd": self.hwnd,
                "nodeId": node_id,
                "x": x,
                "y": y,
                "button": button,
                "clicks": clicks,
                "mode": mode,
                "force": force,
            },
        )

    def set_value(self, node_id: int, text: str, *, verify: bool = True) -> Dict[str, Any]:
        return self.client.call("set_value", {"hwnd": self.hwnd, "nodeId": node_id, "text": text, "verify": verify})

    def type_text(self, text: str, *, node_id: Optional[int] = None, clear_first: bool = False, mode: str = "auto") -> Dict[str, Any]:
        return self.client.call(
            "type_text",
            {"hwnd": self.hwnd, "nodeId": node_id, "text": text, "clearFirst": clear_first, "mode": mode},
        )

    def send_keys(self, keys: str, *, node_id: Optional[int] = None) -> Dict[str, Any]:
        return self.client.call("send_keys", {"hwnd": self.hwnd, "nodeId": node_id, "keys": keys})

    def screenshot(
        self,
        *,
        fmt: str = "jpeg",
        quality: int = 82,
        include_base64: bool = False,
        annotate: bool = False,
    ) -> Dict[str, Any]:
        return self.client.call(
            "screenshot",
            {
                "hwnd": self.hwnd,
                "format": fmt,
                "quality": quality,
                "includeBase64": include_base64,
                "annotate": annotate,
            },
        )

    def enter_ghost_mode(self, *, alpha: int = 1, click_through: bool = True) -> Dict[str, Any]:
        return self.client.call("ghost_enter", {"hwnd": self.hwnd, "alpha": alpha, "clickThrough": click_through})

    def exit_ghost_mode(self) -> Dict[str, Any]:
        return self.client.call("ghost_exit", {"hwnd": self.hwnd})

    def wait_visual_stable(self, *, quiet_ms: int = 500, timeout_ms: int = 8000) -> Dict[str, Any]:
        return self.client.call("wait_visual_stable", {"hwnd": self.hwnd, "quietMs": quiet_ms, "timeoutMs": timeout_ms})


class WinCuaClient:
    """Synchronous zero-dependency WinCUA v6.0 OmniStream client over authenticated loopback HTTP."""

    def __init__(
        self,
        *,
        base_url: Optional[str] = None,
        token: Optional[str] = None,
        state_dir: Optional[Union[str, Path]] = None,
        agent_id: str = "python-sdk",
        session_id: Optional[str] = None,
        auto_start: bool = True,
        timeout_sec: float = 30.0,
    ) -> None:
        self._plugin_root = _default_plugin_root()
        self.state_dir = Path(state_dir) if state_dir else (self._plugin_root / "state")
        self.agent_id = agent_id
        self.session_id = session_id or f"py-{uuid.uuid4().hex[:12]}"
        self.timeout_sec = timeout_sec
        self._base_url = base_url.rstrip("/") if base_url else None
        self._token = token
        self._req_id = 0
        self._active_batch_token: Optional[str] = None

        if auto_start and not self._base_url:
            self._ensure_daemon_ready()
        self._refresh_connection_info()

    def _refresh_connection_info(self) -> None:
        info_path = self.state_dir / "daemon.json"
        token_path = self.state_dir / "daemon-token.txt"
        if not self._base_url and info_path.exists():
            try:
                info = json.loads(info_path.read_text(encoding="utf-8"))
                if info.get("httpUrl"):
                    self._base_url = str(info["httpUrl"]).rstrip("/")
            except Exception:
                pass
        if not self._base_url:
            self._base_url = "http://127.0.0.1:17892"
        if not self._token and token_path.exists():
            self._token = token_path.read_text(encoding="utf-8").strip()

    def _is_healthy(self) -> bool:
        self._refresh_connection_info()
        try:
            req = urllib.request.Request(f"{self._base_url}/health", method="GET")
            with urllib.request.urlopen(req, timeout=1.0) as resp:
                return resp.status == 200
        except Exception:
            return False

    def _ensure_daemon_ready(self) -> None:
        if self._is_healthy():
            return
        exe = self._plugin_root / "driver" / "bin" / "Release" / "net9.0-windows" / "WinCuaDriver.exe"
        if not exe.exists():
            raise WinCuaError("DRIVER_NOT_BUILT", f"WinCuaDriver.exe not found at {exe}")
        env = os.environ.copy()
        env.pop("ELECTRON_RUN_AS_NODE", None)
        creationflags = getattr(subprocess, "DETACHED_PROCESS", 0) | getattr(subprocess, "CREATE_NO_WINDOW", 0)
        subprocess.Popen([str(exe), "--daemon", str(self.state_dir)], env=env, creationflags=creationflags)
        deadline = time.monotonic() + 7.0
        while time.monotonic() < deadline:
            time.sleep(0.15)
            if self._is_healthy():
                return
        raise WinCuaError("DAEMON_CONNECT_FAILED", "Timed out waiting for WinCuaDaemon HTTP listener.")

    def call(self, method: str, params: Optional[Dict[str, Any]] = None, *, timeout_sec: Optional[float] = None) -> Any:
        self._refresh_connection_info()
        self._req_id += 1
        payload_params = dict(params or {})
        if self._active_batch_token and method not in ("begin_batch", "end_batch"):
            payload_params.setdefault("_batchToken", self._active_batch_token)

        body = json.dumps({"id": f"py-{self._req_id}", "method": method, "params": payload_params}).encode("utf-8")
        headers = {
            "Content-Type": "application/json",
            "X-WinCua-Session": self.session_id,
        }
        if self._token:
            headers["Authorization"] = f"Bearer {self._token}"

        req = urllib.request.Request(f"{self._base_url}/rpc", data=body, headers=headers, method="POST")
        try:
            with urllib.request.urlopen(req, timeout=timeout_sec or self.timeout_sec) as resp:
                data = json.loads(resp.read().decode("utf-8"))
        except urllib.error.HTTPError as he:
            raw = he.read().decode("utf-8", errors="replace")
            try:
                err = json.loads(raw).get("error", {})
                raise WinCuaError(err.get("code", f"HTTP_{he.code}"), err.get("message", raw), err.get("details")) from None
            except WinCuaError:
                raise
            except Exception:
                raise WinCuaError(f"HTTP_{he.code}", raw) from None
        except Exception as ex:
            raise WinCuaError("TRANSPORT_ERROR", str(ex)) from ex

        if not data.get("ok"):
            err = data.get("error") or {}
            raise WinCuaError(err.get("code", "DRIVER_ERROR"), err.get("message", "Unknown error"), err.get("details"))
        return data.get("result")

    @contextmanager
    def session(
        self,
        *,
        hwnd: int = 0,
        lease_ttl_ms: int = 60000,
        final: bool = True,
    ) -> Iterator["WinCuaClient"]:
        started = time.monotonic()
        res = self.call(
            "begin_batch",
            {"hwnd": hwnd, "agentId": self.agent_id, "leaseTtlMs": lease_ttl_ms},
        )
        self._active_batch_token = res.get("batchToken")
        ok = False
        try:
            yield self
            ok = True
        finally:
            self._active_batch_token = None
            try:
                self.call(
                    "end_batch",
                    {
                        "success": ok,
                        "elapsedMs": int((time.monotonic() - started) * 1000),
                        "final": final,
                    },
                    timeout_sec=5.0,
                )
            except Exception:
                pass

    def ping(self) -> Dict[str, Any]:
        return self.call("ping")

    def status(self) -> Dict[str, Any]:
        return self.call("status")

    def doctor(self) -> Dict[str, Any]:
        return self.call("doctor")

    def desktop_digest(self) -> Dict[str, Any]:
        return self.call("desktop_digest")

    def list_windows(
        self,
        *,
        process: Optional[str] = None,
        title_contains: Optional[str] = None,
        include_minimized: bool = False,
    ) -> List[Dict[str, Any]]:
        return self.call(
            "list_windows",
            {"process": process, "titleContains": title_contains, "includeMinimized": include_minimized},
        )

    def find_window(self, *, process: Optional[str] = None, title_contains: Optional[str] = None) -> WinHandle:
        wins = self.list_windows(process=process, title_contains=title_contains)
        if not wins:
            raise WinCuaError("WINDOW_NOT_FOUND", f"No visible window matched process={process!r}, title={title_contains!r}")
        return WinHandle(self, wins[0]["hwnd"])

    def window(self, hwnd: int) -> WinHandle:
        return WinHandle(self, hwnd)

    def run_steps(
        self,
        steps: List[Dict[str, Any]],
        *,
        target_hwnd: int = 0,
        stop_on_error: bool = True,
        final: bool = True,
        timeout_sec: float = 90.0,
    ) -> Dict[str, Any]:
        return self.call(
            "run_steps",
            {
                "steps": steps,
                "targetHwnd": target_hwnd,
                "stopOnError": stop_on_error,
                "final": final,
                "agentId": self.agent_id,
            },
            timeout_sec=timeout_sec,
        )

    def prune_captures(self, *, keep: int = 80, max_mb: int = 30) -> Dict[str, Any]:
        return self.call("prune_captures", {"keep": keep, "maxMB": max_mb})

    def restore_all_ghost_windows(self) -> Dict[str, Any]:
        return self.call("ghost_restore_all")

    def pip_show(self, hwnd: int, *, title: Optional[str] = None, zoom: int = 1) -> Dict[str, Any]:
        return self.call("pip_control", {"action": "show", "hwnd": hwnd, "title": title, "zoom": zoom})

    def pip_hide(self) -> Dict[str, Any]:
        return self.call("pip_control", {"action": "hide"})

    def pip_status(self) -> Dict[str, Any]:
        return self.call("pip_control", {"action": "status"})

    def oracle_status(self) -> Dict[str, Any]:
        return self.call("route_oracle_status")

    def oracle_reset(self) -> Dict[str, Any]:
        return self.call("route_oracle_reset")

    def recipe_start(self, recipe_id: str, description: str = "", process: Optional[str] = None) -> Dict[str, Any]:
        return self.call("recipe_record_start", {"id": recipe_id, "description": description, "process": process})

    def recipe_stop(self, save: bool = True) -> Dict[str, Any]:
        return self.call("recipe_record_stop", {"save": save})

    def recipe_list(self) -> Dict[str, Any]:
        return self.call("recipe_list")

    def recipe_run(self, recipe_id: str, vars: Optional[Dict[str, str]] = None, *, hwnd: Optional[int] = None) -> Dict[str, Any]:
        return self.call("recipe_run", {"id": recipe_id, "vars": vars or {}, "hwnd": hwnd}, timeout_sec=90.0)

    def recipe_delete(self, recipe_id: str) -> Dict[str, Any]:
        return self.call("recipe_delete", {"id": recipe_id})

    def act(self, hwnd: int, *, op: str = "click", role: Optional[str] = None, name: Optional[str] = None,
            automation_id: Optional[str] = None, text: Optional[str] = None, verify_effect: bool = True,
            self_heal: bool = True, settle_ms: int = 80, return_diff: bool = True) -> Dict[str, Any]:
        return self.call("act", {
            "hwnd": hwnd, "op": op, "role": role, "name": name, "automationId": automation_id,
            "text": text, "verifyEffect": verify_effect, "selfHeal": self_heal,
            "settleMs": settle_ms, "returnDiff": return_diff,
        })

    # WinCUA v6.0 OmniStream helpers
    def set_speed(self, preset: str = "fast", **kwargs: Any) -> Dict[str, Any]:
        return self.call("set_speed_profile", {"preset": preset, **kwargs})

    def stream_start(self, hwnd: int, *, fps: int = 15, idle_timeout_ms: int = 15000, include_jpeg: bool = True) -> Dict[str, Any]:
        return self.call("stream_start", {"hwnd": hwnd, "fps": fps, "idleTimeoutMs": idle_timeout_ms, "includeJpeg": include_jpeg})

    def stream_stop(self, hwnd: int = 0) -> Dict[str, Any]:
        return self.call("stream_stop", {"hwnd": hwnd})

    def stream_poll(self, since_seq: int = 0, *, hwnd: int = 0, limit: int = 20) -> Dict[str, Any]:
        return self.call("stream_poll", {"sinceSeq": since_seq, "hwnd": hwnd, "limit": limit})

    def stream_status(self) -> Dict[str, Any]:
        return self.call("stream_status")

    def audio_start(self, *, sample_rate: int = 16000, vad_threshold: float = 0.015) -> Dict[str, Any]:
        return self.call("audio_start", {"sampleRate": sample_rate, "vadThreshold": vad_threshold})

    def audio_stop(self) -> Dict[str, Any]:
        return self.call("audio_stop")

    def audio_status(self) -> Dict[str, Any]:
        return self.call("audio_status")

    def ocr_window(self, hwnd: int, *, lang: Optional[str] = None) -> Dict[str, Any]:
        return self.call("ocr_window", {"hwnd": hwnd, "lang": lang})

    def click_text(self, hwnd: int, query: str, *, regex: bool = False, occurrence: int = 0) -> Dict[str, Any]:
        return self.call("click_text", {"hwnd": hwnd, "query": query, "regex": regex, "occurrence": occurrence})

    def burst(self, hwnd: int, actions: List[Dict[str, Any]], *, speed: str = "hyper", stop_on_error: bool = False) -> Dict[str, Any]:
        return self.call("burst", {"hwnd": hwnd, "actions": actions, "speed": speed, "stopOnError": stop_on_error}, timeout_sec=120.0)

    def parallel_windows(self, tasks: List[Dict[str, Any]]) -> Dict[str, Any]:
        return self.call("parallel_windows", {"tasks": tasks}, timeout_sec=120.0)

    def coach(self, hwnd: int, items: List[Dict[str, Any]], *, clear_existing: bool = True) -> Dict[str, Any]:
        return self.call("coach_annotate", {"hwnd": hwnd, "items": items, "clearExisting": clear_existing})

    def coach_clear(self) -> Dict[str, Any]:
        return self.call("coach_clear")

    def steer_push(self, kind: str = "redirect", text: Optional[str] = None, *, speed: Optional[str] = None) -> Dict[str, Any]:
        return self.call("steer_push", {"kind": kind, "text": text, "speed": speed})

    def watch_file(self, directory: str, *, filter: str = "*.*", watch_id: Optional[str] = None) -> Dict[str, Any]:
        return self.call("watch_file", {"id": watch_id, "directory": directory, "filter": filter})

    def drag(self, hwnd: int, x1: int, y1: int, x2: int, y2: int, *, steps: int = 16, duration_ms: int = 220) -> Dict[str, Any]:
        return self.call("drag", {"hwnd": hwnd, "x1": x1, "y1": y1, "x2": x2, "y2": y2, "steps": steps, "durationMs": duration_ms})

    # --- v7.0 FlashCore APIs ---
    def ril_exec(self, hwnd: int, ril: str, *, coord_space: str = "norm1000", speed: Optional[str] = None, stop_on_error: bool = True, dedup_window_ms: int = 0, prefetch_after: bool = True) -> Dict[str, Any]:
        return self.call("ril_exec", {"hwnd": hwnd, "ril": ril, "coordSpace": coord_space, "speed": speed, "stopOnError": stop_on_error, "dedupWindowMs": dedup_window_ms, "prefetchAfter": prefetch_after}, timeout_sec=120.0)

    def ril_stream_open(self, hwnd: int, *, coord_space: str = "norm1000", speed: Optional[str] = None, stop_on_error: bool = False, dedup_window_ms: int = 0, prefetch_after: bool = True) -> Dict[str, Any]:
        return self.call("ril_stream_open", {"hwnd": hwnd, "coordSpace": coord_space, "speed": speed, "stopOnError": stop_on_error, "dedupWindowMs": dedup_window_ms, "prefetchAfter": prefetch_after})

    def ril_stream_push(self, session_id: str, chunk: str, *, flush: bool = False) -> Dict[str, Any]:
        return self.call("ril_stream_push", {"sessionId": session_id, "chunk": chunk, "flush": flush})

    def ril_stream_close(self, session_id: str) -> Dict[str, Any]:
        return self.call("ril_stream_close", {"sessionId": session_id})

    def tile_delta(self, hwnd: int, *, mode: str = "atlas", max_width: int = 1024, quality: int = 72, reset_baseline: bool = False, full_fallback_ratio: float = 0.45, max_clusters: int = 4) -> Dict[str, Any]:
        return self.call("tile_delta", {"hwnd": hwnd, "mode": mode, "maxWidth": max_width, "quality": quality, "resetBaseline": reset_baseline, "fullFallbackRatio": full_fallback_ratio, "maxClusters": max_clusters})

    def pipeline_prefetch(self, hwnd: int, *, delta_mode: str = "atlas", max_width: int = 1024, quality: int = 72, wait_change_ms: int = 60) -> Dict[str, Any]:
        return self.call("pipeline_prefetch", {"hwnd": hwnd, "deltaMode": delta_mode, "maxWidth": max_width, "quality": quality, "waitChangeMs": wait_change_ms})

    def pipeline_next_frame(self, hwnd: int, *, delta_mode: str = "atlas", max_width: int = 1024, quality: int = 72, max_age_ms: int = 800, force_full: bool = False, wait_change_ms: int = 0) -> Dict[str, Any]:
        return self.call("pipeline_next_frame", {"hwnd": hwnd, "deltaMode": delta_mode, "maxWidth": max_width, "quality": quality, "maxAgeMs": max_age_ms, "forceFull": force_full, "waitChangeMs": wait_change_ms})

    def temporal_state(self, hwnd: int) -> Dict[str, Any]:
        return self.call("temporal_state", {"hwnd": hwnd})

    # --- v8.0 HyperMind APIs ---
    def zoom_inspect(self, hwnd: int, x1: float, y1: float, x2: float, y2: float, *, coord_space: str = "norm1000", upscale: float = 2.0, quality: int = 86, draw_sub_grid: bool = True) -> Dict[str, Any]:
        return self.call("zoom_inspect", {"hwnd": hwnd, "x1": x1, "y1": y1, "x2": x2, "y2": y2, "coordSpace": coord_space, "upscale": upscale, "quality": quality, "drawSubGrid": draw_sub_grid})

    def loop_guard_status(self, hwnd: int = 0) -> Dict[str, Any]:
        return self.call("loop_guard_status", {"hwnd": hwnd})

    def loop_guard_reset(self, hwnd: int = 0) -> Dict[str, Any]:
        return self.call("loop_guard_reset", {"hwnd": hwnd})

    def interface_learn(self, process: str, name: str, payload: str, *, description: str = "", kind: str = "ril", params: Optional[List[str]] = None, window_class: Optional[str] = None) -> Dict[str, Any]:
        return self.call("interface_learn", {"process": process, "name": name, "payload": payload, "description": description, "kind": kind, "params": params or [], "windowClass": window_class})

    def interface_list(self, process: Optional[str] = None) -> Dict[str, Any]:
        return self.call("interface_list", {"process": process})

    def interface_invoke(self, hwnd: int, name: str, vars: Optional[Dict[str, str]] = None, *, process: Optional[str] = None, speed: Optional[str] = None) -> Dict[str, Any]:
        return self.call("interface_invoke", {"hwnd": hwnd, "name": name, "vars": vars or {}, "process": process, "speed": speed}, timeout_sec=120.0)

    def interface_delete(self, process: str, name: str) -> Dict[str, Any]:
        return self.call("interface_delete", {"process": process, "name": name})

    def grounder_configure(self, endpoint_url: Optional[str] = None, *, model: Optional[str] = None, api_key: Optional[str] = None, format: Optional[str] = None, timeout_ms: Optional[int] = None, enabled: Optional[bool] = None) -> Dict[str, Any]:
        return self.call("grounder_configure", {"endpointUrl": endpoint_url, "model": model, "apiKey": api_key, "format": format, "timeoutMs": timeout_ms, "enabled": enabled})

    def grounder_status(self) -> Dict[str, Any]:
        return self.call("grounder_status")

    def ground_visual(self, hwnd: int, query: str, *, click_after: bool = False, button: str = "left", clicks: int = 1) -> Dict[str, Any]:
        return self.call("ground_visual", {"hwnd": hwnd, "query": query, "clickAfter": click_after, "button": button, "clicks": clicks})


class AsyncWinCuaClient:
    """Asyncio wrapper over WinCuaClient with zero third-party dependencies."""

    def __init__(self, **kwargs: Any) -> None:
        self._sync = WinCuaClient(**kwargs)

    async def call(self, method: str, params: Optional[Dict[str, Any]] = None, *, timeout_sec: Optional[float] = None) -> Any:
        return await asyncio.to_thread(self._sync.call, method, params, timeout_sec=timeout_sec)

    async def doctor(self) -> Dict[str, Any]:
        return await asyncio.to_thread(self._sync.doctor)

    async def desktop_digest(self) -> Dict[str, Any]:
        return await asyncio.to_thread(self._sync.desktop_digest)

    async def list_windows(self, **kwargs: Any) -> List[Dict[str, Any]]:
        return await asyncio.to_thread(self._sync.list_windows, **kwargs)

    async def run_steps(self, steps: List[Dict[str, Any]], **kwargs: Any) -> Dict[str, Any]:
        return await asyncio.to_thread(self._sync.run_steps, steps, **kwargs)

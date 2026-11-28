using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace WinCuaDriver
{
    public static class Program
    {
        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        private static Mutex? _execMutex;
        private static bool _holdsExecMutex;
        private static System.Collections.Generic.HashSet<long>? _batchWindowBaseline;

        // CRITICAL: UIA clients MUST run on an MTA thread; STA without a message pump causes 2000ms COM timeouts on every Pattern call!
        [MTAThread]
        public static int Main(string[] args)
        {
            Win32Input.EnableDpiAwareness();
            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = new UTF8Encoding(false);

            var stateDir = args.Length > 0 && !string.IsNullOrWhiteSpace(args[0])
                ? args[0]
                : Path.Combine(AppContext.BaseDirectory, "state");

            Directory.CreateDirectory(stateDir);
            var policyPath = Path.Combine(stateDir, "policy.json");
            var captureDir = Path.Combine(stateDir, "captures");

            _execMutex = new Mutex(false, @"Local\WinCuaDriver_ExecLock");

            var guard = new SafetyGuard(policyPath);
            using var hud = new OverlayHud(guard.OverlayEnabled);
            guard.AttachHud(hud);
            var uia = new UiaEngine(guard, hud);

            string? line;
            while ((line = Console.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                string reqId = "";
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    reqId = root.TryGetProperty("id", out var idEl) ? idEl.ToString() : "";
                    var method = root.GetProperty("method").GetString() ?? "";
                    var p = root.TryGetProperty("params", out var pEl) ? pEl : default;

                    object? result = Dispatch(method, p, guard, uia, captureDir);
                    WriteJson(new { id = reqId, ok = true, result });
                }
                catch (CuaException cex)
                {
                    WriteJson(new
                    {
                        id = reqId,
                        ok = false,
                        error = new { code = cex.Code, message = cex.Message, details = cex.Details }
                    });
                }
                catch (Exception ex)
                {
                    WriteJson(new
                    {
                        id = reqId,
                        ok = false,
                        error = new { code = "INTERNAL_ERROR", message = ex.Message }
                    });
                }
            }

            ReleaseExecLock();
            return 0;
        }

        private static object? Dispatch(string method, JsonElement p, SafetyGuard guard, UiaEngine uia, string captureDir)
        {
            switch (method)
            {
                case "ping":
                    return new { alive = true, pid = Environment.ProcessId, busy = _holdsExecMutex };

                case "status":
                    return new
                    {
                        driverPid = Environment.ProcessId,
                        batchLocked = _holdsExecMutex,
                        apartment = Thread.CurrentThread.GetApartmentState().ToString(),
                        safety = guard.GetStatus()
                    };

                case "set_policy":
                    return guard.UpdatePolicy(
                        GetNullableBool(p, "requireAuthForWrite"),
                        GetNullableBool(p, "allowPhysicalFallback"),
                        GetNullableBool(p, "stopOnLockScreen"),
                        GetString(p, "humanYieldMode"),
                        GetNullableInt(p, "humanResumeIdleMs"),
                        GetNullableInt(p, "standbyAfterBatchMs"),
                        GetNullableBool(p, "overlayEnabled"),
                        GetBool(p, "persist", true));

                case "authorize":
                    return guard.Authorize(
                        GetString(p, "processName") ?? "",
                        GetString(p, "scope") ?? "session",
                        GetBool(p, "allow", true));

                case "reset":
                    uia.ClearCaches();
                    guard.ResetHumanInterrupt();
                    ReleaseExecLock();
                    return new { ok = true };

                case "begin_batch":
                {
                    AcquireExecLock();
                    try
                    {
                        var hwnd = GetHwnd(p, "hwnd", required: false);
                        _batchWindowBaseline = uia.CaptureVisibleWindowSet();
                        guard.BeginBatch(hwnd);
                        return new { ok = true };
                    }
                    catch
                    {
                        ReleaseExecLock();
                        throw;
                    }
                }

                case "end_batch":
                {
                    var activeTarget = guard.ActiveTargetRootHwnd;
                    var appeared = uia.DiffNewWindows(_batchWindowBaseline, activeTarget, null);
                    var activeDialogs = activeTarget != IntPtr.Zero ? uia.FindDialogs(activeTarget, _batchWindowBaseline) : new System.Collections.Generic.List<object>();

                    // If a new popup/window appeared during this batch, seamlessly move the standby rainbow glow to it!
                    IntPtr preferredNext = IntPtr.Zero;
                    string? standbyHint = null;
                    if (activeDialogs.Count > 0)
                    {
                        dynamic d = activeDialogs[0];
                        preferredNext = new IntPtr((long)d.hwnd);
                        string t = (string)d.title;
                        standbyHint = string.IsNullOrWhiteSpace(t) ? "检测到新弹窗 · 等待接管…" : $"发现弹窗 [{t}] · 等待继续…";
                    }
                    else if (appeared.Count > 0)
                    {
                        dynamic a = appeared[0];
                        preferredNext = new IntPtr((long)a.hwnd);
                        string t = (string)a.title;
                        standbyHint = string.IsNullOrWhiteSpace(t) ? "发现新窗口 · 等待控制…" : $"发现新窗 [{t}] · 等待继续…";
                    }

                    guard.EndBatch(
                        GetBool(p, "success", true),
                        GetInt(p, "elapsedMs", 0),
                        GetBool(p, "final", false),
                        GetNullableInt(p, "standbyMs"),
                        preferredNext,
                        standbyHint);
                    ReleaseExecLock();
                    return new { ok = true, appearedWindows = appeared, activeDialogs };
                }

                case "snapshot_windows":
                    _batchWindowBaseline = uia.CaptureVisibleWindowSet();
                    return new { ok = true, count = _batchWindowBaseline.Count };

                case "diff_new_windows":
                    return uia.DiffNewWindows(
                        _batchWindowBaseline,
                        GetHwnd(p, "ownerHwnd", required: false),
                        GetString(p, "process"));

                case "resolve_active":
                    return uia.ResolveActiveWindow(GetHwnd(p, "hwnd", required: true), _batchWindowBaseline);

                case "finish_hud":
                    guard.EndBatch(true, 0, isFinal: true, standbyOverrideMs: 0, preferredNextHwnd: IntPtr.Zero, standbyHint: null);
                    return new { ok = true };

                case "list_apps":
                    return uia.ListApps();

                case "list_windows":
                    return uia.ListWindows(
                        GetString(p, "process"),
                        GetString(p, "titleContains"),
                        GetBool(p, "includeMinimized", false));

                case "window_info":
                    return uia.GetWindowInfo(GetHwnd(p, "hwnd", required: true));

                case "get_tree":
                    return uia.GetTree(
                        GetHwnd(p, "hwnd", required: true),
                        GetInt(p, "maxDepth", 8),
                        GetInt(p, "maxNodes", 400),
                        GetBool(p, "interactiveOnly", false));

                case "find_nodes":
                    return uia.FindNodes(
                        GetHwnd(p, "hwnd", required: true),
                        GetString(p, "role"),
                        GetString(p, "name"),
                        GetString(p, "nameContains"),
                        GetString(p, "automationId"),
                        GetString(p, "valueContains"),
                        GetBool(p, "refresh", false));

                case "click":
                    return uia.Click(
                        GetHwnd(p, "hwnd", required: true),
                        GetNullableInt(p, "nodeId"),
                        GetNullableInt(p, "x"),
                        GetNullableInt(p, "y"),
                        GetString(p, "button") ?? "left",
                        GetInt(p, "clicks", 1),
                        GetString(p, "mode") ?? "auto");

                case "set_value":
                    return uia.SetValue(
                        GetHwnd(p, "hwnd", required: true),
                        GetInt(p, "nodeId", -1),
                        GetString(p, "text") ?? "",
                        GetBool(p, "verify", true));

                case "type_text":
                    return uia.TypeText(
                        GetHwnd(p, "hwnd", required: true),
                        GetNullableInt(p, "nodeId"),
                        GetString(p, "text") ?? "",
                        GetBool(p, "clearFirst", false),
                        GetString(p, "mode") ?? "auto");

                case "get_text":
                    return uia.GetText(
                        GetHwnd(p, "hwnd", required: true),
                        GetInt(p, "nodeId", -1));

                case "send_keys":
                    return uia.SendKeys(
                        GetHwnd(p, "hwnd", required: true),
                        GetNullableInt(p, "nodeId"),
                        GetString(p, "keys") ?? "");

                case "scroll":
                    return uia.Scroll(
                        GetHwnd(p, "hwnd", required: true),
                        GetNullableInt(p, "nodeId"),
                        GetString(p, "direction") ?? "down",
                        GetInt(p, "amount", 3));

                case "window_action":
                    return uia.WindowAction(
                        GetHwnd(p, "hwnd", required: true),
                        GetString(p, "action") ?? "");

                case "screenshot":
                    return uia.Screenshot(
                        GetHwnd(p, "hwnd", required: true),
                        captureDir,
                        GetNullableInt(p, "x"),
                        GetNullableInt(p, "y"),
                        GetNullableInt(p, "width"),
                        GetNullableInt(p, "height"),
                        GetInt(p, "maxWidth", 1280),
                        GetBool(p, "includeBase64", false),
                        GetBool(p, "annotate", false));

                case "find_dialogs":
                    return uia.FindDialogs(GetHwnd(p, "hwnd", required: true), _batchWindowBaseline);

                case "progress":
                    uia.ReportProgress(
                        GetHwnd(p, "hwnd", required: false),
                        GetString(p, "text") ?? "",
                        GetNullableDouble(p, "ratio"));
                    return new { ok = true };

                default:
                    throw new CuaException("UNKNOWN_METHOD", $"Unknown driver method '{method}'.");
            }
        }

        private static void AcquireExecLock()
        {
            if (_holdsExecMutex)
            {
                throw new CuaException("BUSY_CONCURRENT", "Another CUA batch is currently executing. Concurrent execution is forbidden.");
            }
            try
            {
                bool acquired = _execMutex != null && _execMutex.WaitOne(0);
                if (!acquired)
                {
                    throw new CuaException("BUSY_CONCURRENT", "Another process is currently running a CUA batch. Concurrent execution is forbidden.");
                }
                _holdsExecMutex = true;
            }
            catch (AbandonedMutexException)
            {
                _holdsExecMutex = true;
            }
        }

        private static void ReleaseExecLock()
        {
            if (_holdsExecMutex)
            {
                try { _execMutex?.ReleaseMutex(); } catch { }
                _holdsExecMutex = false;
            }
        }

        private static void WriteJson(object payload)
        {
            var json = JsonSerializer.Serialize(payload, JsonOpts);
            Console.Out.WriteLine(json);
            Console.Out.Flush();
        }

        private static string? GetString(JsonElement p, string prop)
        {
            if (p.ValueKind != JsonValueKind.Object) return null;
            return p.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        }

        private static int GetInt(JsonElement p, string prop, int defaultVal)
        {
            if (p.ValueKind != JsonValueKind.Object) return defaultVal;
            return p.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : defaultVal;
        }

        private static int? GetNullableInt(JsonElement p, string prop)
        {
            if (p.ValueKind != JsonValueKind.Object) return null;
            return p.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;
        }

        private static double? GetNullableDouble(JsonElement p, string prop)
        {
            if (p.ValueKind != JsonValueKind.Object) return null;
            return p.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) ? n : null;
        }

        private static bool GetBool(JsonElement p, string prop, bool defaultVal)
        {
            if (p.ValueKind != JsonValueKind.Object) return defaultVal;
            if (!p.TryGetProperty(prop, out var v)) return defaultVal;
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            return defaultVal;
        }

        private static bool? GetNullableBool(JsonElement p, string prop)
        {
            if (p.ValueKind != JsonValueKind.Object) return null;
            if (!p.TryGetProperty(prop, out var v)) return null;
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            return null;
        }

        private static IntPtr GetHwnd(JsonElement p, string prop, bool required)
        {
            if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty(prop, out var v))
            {
                if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n))
                    return new IntPtr(n);
                if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var s))
                    return new IntPtr(s);
            }
            if (required)
            {
                throw new CuaException("INVALID_ARGUMENT", $"Missing required integer handle '{prop}'.");
            }
            return IntPtr.Zero;
        }
    }
}

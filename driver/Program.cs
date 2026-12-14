using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace WinCuaDriver
{
    public static class Program
    {
        public const string Version = "5.0.0";

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        private static Mutex? _execMutex;
        private static bool _holdsExecMutex;
        private static HashSet<long>? _batchWindowBaseline;
        private static DaemonServer? _daemon;
        private static readonly object _baselineLock = new object();

        // CRITICAL: UIA clients MUST run on an MTA thread; STA without a message pump causes 2000ms COM timeouts on every Pattern call!
        [MTAThread]
        public static int Main(string[] args)
        {
            Win32Input.EnableDpiAwareness();
            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = new UTF8Encoding(false);

            bool daemonMode = false;
            string? stateArg = null;
            string permissionModeRaw = Environment.GetEnvironmentVariable("WINCUA_PERMISSION_MODE") ?? "standard";
            string? manifestPath = Environment.GetEnvironmentVariable("WINCUA_MANIFEST_PATH");
            bool approveManifest = string.Equals(Environment.GetEnvironmentVariable("WINCUA_APPROVE_MANIFEST"), "1", StringComparison.OrdinalIgnoreCase);
            string pipeName = DaemonServer.DefaultPipeName;
            int httpPort = DaemonServer.DefaultHttpPort;

            for (int i = 0; i < args.Length; i++)
            {
                var a = args[i];
                if (string.Equals(a, "--daemon", StringComparison.OrdinalIgnoreCase))
                    daemonMode = true;
                else if (string.Equals(a, "--stdio", StringComparison.OrdinalIgnoreCase))
                    daemonMode = false;
                else if (string.Equals(a, "--permission-mode", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    permissionModeRaw = args[++i];
                else if ((string.Equals(a, "--manifest", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(a, "--capability-manifest", StringComparison.OrdinalIgnoreCase)) && i + 1 < args.Length)
                    manifestPath = args[++i];
                else if (string.Equals(a, "--approve-manifest", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(a, "--approve-capability-manifest", StringComparison.OrdinalIgnoreCase))
                    approveManifest = true;
                else if (string.Equals(a, "--pipe", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    pipeName = args[++i];
                else if (string.Equals(a, "--http-port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[++i], out var hp))
                    httpPort = hp;
                else if (!a.StartsWith("--", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(stateArg))
                    stateArg = a;
            }

            var stateDir = !string.IsNullOrWhiteSpace(stateArg)
                ? stateArg
                : Path.Combine(AppContext.BaseDirectory, "state");

            Directory.CreateDirectory(stateDir);
            var policyPath = Path.Combine(stateDir, "policy.json");
            var captureDir = Path.Combine(stateDir, "captures");
            Directory.CreateDirectory(captureDir);

            CapabilityEnforcer capabilities;
            try
            {
                capabilities = new CapabilityEnforcer(
                    CapabilityEnforcer.ParseMode(permissionModeRaw),
                    manifestPath,
                    approveManifest,
                    stateDir,
                    captureDir);
            }
            catch (CuaException cex)
            {
                Console.Error.WriteLine($"[WinCuaDriver] Startup rejected ({cex.Code}): {cex.Message}");
                return 2;
            }

            if (daemonMode)
            {
                var mutexName = @"Local\WinCuaDaemon_Single_" + pipeName;
                using var singleMutex = new Mutex(false, mutexName, out var createdNew);
                if (!createdNew)
                {
                    return 0;
                }

                var guard = new SafetyGuard(policyPath);
                guard.AttachCapabilities(capabilities);
                using var hud = new OverlayHud(guard.OverlayEnabled);
                guard.AttachHud(hud);
                using var uia = new UiaEngine(guard, hud, stateDir);

                using var daemon = new DaemonServer(
                    stateDir,
                    captureDir,
                    guard,
                    uia,
                    (m, p, cid) => Dispatch(m, p, guard, uia, captureDir, cid),
                    pipeName,
                    httpPort);
                _daemon = daemon;
                daemon.RunBlocking();
                _daemon = null;
                return 0;
            }

            // Legacy stdio mode (backwards compatible)
            _execMutex = new Mutex(false, @"Local\WinCuaDriver_ExecLock");
            var stdioGuard = new SafetyGuard(policyPath);
            stdioGuard.AttachCapabilities(capabilities);
            using var stdioHud = new OverlayHud(stdioGuard.OverlayEnabled);
            stdioGuard.AttachHud(stdioHud);
            using var stdioUia = new UiaEngine(stdioGuard, stdioHud, stateDir);

            string? line;
            while ((line = Console.ReadLine()) != null)
            {
                line = line.TrimStart('\uFEFF');
                if (string.IsNullOrWhiteSpace(line)) continue;
                string reqId = "";
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    reqId = root.TryGetProperty("id", out var idEl) ? idEl.ToString() : "";
                    var method = root.GetProperty("method").GetString() ?? "";
                    var p = root.TryGetProperty("params", out var pEl) ? pEl : default;

                    object? result = Dispatch(method, p, stdioGuard, stdioUia, captureDir, "stdio");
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

            ReleaseStdioExecLock();
            return 0;
        }

        private static HashSet<long>? GetBaseline()
        {
            lock (_baselineLock) { return _batchWindowBaseline; }
        }

        private static void SetBaseline(HashSet<long>? baseline)
        {
            lock (_baselineLock) { _batchWindowBaseline = baseline; }
        }

        private static object? Dispatch(string method, JsonElement p, SafetyGuard guard, UiaEngine uia, string captureDir, string clientId)
        {
            var batchToken = GetString(p, "_batchToken");
            if (!string.IsNullOrEmpty(batchToken) && _daemon != null)
            {
                _daemon.ValidateBatchToken(clientId, batchToken);
            }
            else if (_daemon != null && !string.Equals(method, "begin_batch", StringComparison.OrdinalIgnoreCase))
            {
                _daemon.TouchLeaseIfOwner(clientId);
            }

            bool isLocalAdminShutdown = string.Equals(method, "shutdown", StringComparison.OrdinalIgnoreCase) &&
                                        _daemon != null &&
                                        _daemon.IsValidAdminStopKey(GetString(p, "adminStopKey"));

            guard.Capabilities?.EnsureMethodAllowed(method, actor: clientId, isLocalAdminShutdown: isLocalAdminShutdown);

            switch (method)
            {
                case "ping":
                    return new
                    {
                        alive = true,
                        version = Version,
                        pid = Environment.ProcessId,
                        daemonMode = _daemon != null,
                        pipeName = _daemon?.PipeName,
                        httpPort = _daemon?.HttpPort,
                        isElevated = SafetyGuard.IsElevated,
                        uia3Active = uia.IsUia3Active,
                        gpuCapture = uia.GpuCaptureStatus,
                        permissionMode = guard.Capabilities?.Mode.ToString().ToLowerInvariant() ?? "standard",
                        busy = _daemon != null ? _daemon.IsBatchLocked : _holdsExecMutex,
                        queuedCount = _daemon?.QueuedCount ?? 0
                    };

                case "status":
                    return new
                    {
                        version = Version,
                        driverPid = Environment.ProcessId,
                        daemonMode = _daemon != null,
                        pipeName = _daemon?.PipeName,
                        httpPort = _daemon?.HttpPort,
                        isElevated = SafetyGuard.IsElevated,
                        uia3Active = uia.IsUia3Active,
                        gpuCapture = uia.GpuCaptureStatus,
                        batchLocked = _daemon != null ? _daemon.IsBatchLocked : _holdsExecMutex,
                        connectedClients = _daemon?.ConnectedClients ?? 1,
                        queuedCount = _daemon?.QueuedCount ?? 0,
                        activeAgent = _daemon?.ActiveAgentId,
                        apartment = Thread.CurrentThread.GetApartmentState().ToString(),
                        autopilot = uia.Watcher.GetAutoPilotStatus(),
                        triggers = uia.Watcher.ListTriggers(),
                        ghostWindows = Win32Input.ListGhostWindows(),
                        permission = guard.Capabilities?.GetSummary(),
                        safety = guard.GetStatus()
                    };

                case "doctor":
                {
                    var (capCount, capBytes) = Win32Input.GetCaptureStats(captureDir);
                    var issues = new List<string>();
                    if (!uia.IsUia3Active) issues.Add("UIA 3.0 COM not active; verify driver/lib/Interop.UIAutomationClient.dll");
                    if (!uia.IsGpuCaptureActive) issues.Add("WGC GPU capture unavailable; falling back to PrintWindow");
                    if (capBytes > 40L * 1024 * 1024) issues.Add($"state/captures holds {capCount} files ({capBytes / (1024.0 * 1024.0):F1} MB); run 'wincua gc'");
                    return new
                    {
                        ok = issues.Count == 0,
                        version = Version,
                        driverPid = Environment.ProcessId,
                        isElevated = SafetyGuard.IsElevated,
                        uia3Active = uia.IsUia3Active,
                        gpuCapture = uia.GpuCaptureStatus,
                        pipeName = _daemon?.PipeName,
                        httpPort = _daemon?.HttpPort,
                        httpReady = _daemon?.IsHttpReady ?? false,
                        batchLocked = _daemon != null ? _daemon.IsBatchLocked : _holdsExecMutex,
                        activeAgent = _daemon?.ActiveAgentId,
                        connectedClients = _daemon?.ConnectedClients ?? 1,
                        ghostWindowCount = Win32Input.ListGhostWindows().Count,
                        captures = new { count = capCount, totalBytes = capBytes, totalMB = Math.Round(capBytes / (1024.0 * 1024.0), 2) },
                        permission = guard.Capabilities?.GetSummary(),
                        issues
                    };
                }

                case "prune_captures":
                {
                    int keep = Math.Clamp(GetInt(p, "keep", 80), 0, 1000);
                    long maxMb = Math.Clamp(GetInt(p, "maxMB", 30), 1, 500);
                    var (deleted, remaining, remainingBytes) = Win32Input.PruneOldCaptures(captureDir, keep, maxMb * 1024L * 1024L);
                    return new { ok = true, deleted, remaining, remainingBytes, remainingMB = Math.Round(remainingBytes / (1024.0 * 1024.0), 2) };
                }

                case "mint_studio_ticket":
                    if (_daemon == null) throw new CuaException("DAEMON_REQUIRED", "Studio ticket requires daemon mode.");
                    return _daemon.MintStudioTicket();

                case "set_policy":
                    return guard.UpdatePolicy(
                        GetNullableBool(p, "requireAuthForWrite"),
                        GetNullableBool(p, "allowPhysicalFallback"),
                        GetNullableBool(p, "stopOnLockScreen"),
                        GetString(p, "humanYieldMode"),
                        GetNullableInt(p, "humanResumeIdleMs"),
                        GetNullableInt(p, "standbyAfterBatchMs"),
                        GetNullableBool(p, "overlayEnabled"),
                        GetBool(p, "persist", true),
                        GetNullableBool(p, "dangerGuardEnabled"),
                        GetString(p, "focusPolicy"),
                        GetString(p, "keyboardPolicy"),
                        GetString(p, "pointerInputPolicy"));

                case "authorize":
                    return guard.Authorize(
                        GetString(p, "processName") ?? "",
                        GetString(p, "scope") ?? "session",
                        GetBool(p, "allow", true));

                case "emergency_stop":
                    guard.RequestEmergencyStop(GetString(p, "reason") ?? "外部触发紧急终止");
                    return new { ok = true, stopped = true };

                case "shutdown":
                    _daemon?.RequestShutdown();
                    return new { ok = true, shuttingDown = true };

                case "reset":
                    uia.ClearCaches();
                    guard.ResetHumanInterrupt();
                    if (_daemon != null) _daemon.ReleaseBatchSlot(clientId, force: GetBool(p, "force", false));
                    else ReleaseStdioExecLock();
                    return new { ok = true };

                case "begin_batch":
                {
                    var agentId = GetString(p, "agentId") ?? "agent";
                    var queueWaitMs = GetInt(p, "queueWaitMs", 60000);
                    var leaseTtlMs = GetInt(p, "leaseTtlMs", 60000);
                    string batchTokenOut = "";
                    if (_daemon != null)
                        batchTokenOut = _daemon.AcquireBatchSlotAsync(clientId, agentId, queueWaitMs, leaseTtlMs).GetAwaiter().GetResult();
                    else
                        AcquireStdioExecLock();

                    try
                    {
                        var hwnd = GetHwnd(p, "hwnd", required: false);
                        SetBaseline(uia.CaptureVisibleWindowSet());
                        guard.BeginBatch(hwnd, agentId);
                        return new { ok = true, agentId, batchToken = batchTokenOut, clientId, queuedCount = _daemon?.QueuedCount ?? 0 };
                    }
                    catch
                    {
                        if (_daemon != null) _daemon.ReleaseBatchSlot(clientId);
                        else ReleaseStdioExecLock();
                        throw;
                    }
                }

                case "end_batch":
                {
                    var activeTarget = guard.ActiveTargetRootHwnd;
                    var baseline = GetBaseline();
                    var appeared = uia.DiffNewWindows(baseline, activeTarget, null);
                    var activeDialogs = activeTarget != IntPtr.Zero ? uia.FindDialogs(activeTarget, baseline) : new List<object>();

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
                    if (_daemon != null) _daemon.ReleaseBatchSlot(clientId);
                    else ReleaseStdioExecLock();
                    return new { ok = true, appearedWindows = appeared, activeDialogs };
                }

                case "run_steps":
                    return ExecuteDeclarativeSteps(p, guard, uia, captureDir, clientId);

                case "snapshot_windows":
                {
                    var snap = uia.CaptureVisibleWindowSet();
                    SetBaseline(snap);
                    return new { ok = true, count = snap.Count };
                }

                case "diff_new_windows":
                    return uia.DiffNewWindows(
                        GetBaseline(),
                        GetHwnd(p, "ownerHwnd", required: false),
                        GetString(p, "process"));

                case "resolve_active":
                    return uia.ResolveActiveWindow(GetHwnd(p, "hwnd", required: true), GetBaseline());

                case "finish_hud":
                    guard.EndBatch(true, 0, isFinal: true, standbyOverrideMs: 0, preferredNextHwnd: IntPtr.Zero, standbyHint: null);
                    uia.ClearCaches();
                    uia.Watcher.ReleaseIdleResources();
                    uia.Gpu.ReleaseIdleSessionsNow();
                    try { GC.Collect(2, GCCollectionMode.Optimized, false); } catch { }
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
                        GetInt(p, "maxDepth", 6),
                        GetInt(p, "maxNodes", 300),
                        GetBool(p, "interactiveOnly", false),
                        GetInt(p, "budgetMs", 1800));

                case "get_window_state":
                    return uia.GetWindowState(
                        GetHwnd(p, "hwnd", required: true),
                        captureDir,
                        GetInt(p, "maxDepth", 6),
                        GetInt(p, "maxNodes", 250),
                        GetBool(p, "interactiveOnly", true),
                        GetInt(p, "budgetMs", 1500),
                        GetBool(p, "includeDialogs", true),
                        GetBool(p, "includeScreenshot", false),
                        GetBool(p, "diffOnly", false),
                        GetBaseline(),
                        GetBool(p, "forceRefresh", false),
                        GetBool(p, "roiDiff", false));

                case "inspect_dialog":
                    return uia.InspectDialog(
                        GetHwnd(p, "hwnd", required: true),
                        GetBool(p, "useCache", true));

                case "click_dialog_button":
                    return uia.ClickDialogButton(
                        GetHwnd(p, "hwnd", required: true),
                        GetString(p, "buttonRegex"),
                        GetBool(p, "fallbackFirst", false),
                        GetBool(p, "force", false));

                case "wait_dialog":
                    return uia.WaitDialogEventDriven(
                        GetHwnd(p, "hwnd", required: true),
                        GetBaseline(),
                        GetInt(p, "timeoutMs", 5000),
                        GetBool(p, "includeNewWindows", false),
                        GetBool(p, "inspectDetected", true));

                case "autopilot_arm":
                {
                    var rules = ParseAutoPilotRules(p);
                    return uia.Watcher.ArmRules(
                        rules,
                        GetBool(p, "replace", false),
                        GetBool(p, "sweepExisting", true));
                }

                case "autopilot_disarm":
                    return uia.Watcher.DisarmRules(GetString(p, "ruleId"));

                case "autopilot_status":
                    return uia.Watcher.GetAutoPilotStatus();

                case "autopilot_history":
                    return new { ok = true, entries = uia.Watcher.GetHistory(GetBool(p, "clear", false)) };

                case "find_nodes":
                    return uia.FindNodes(
                        GetHwnd(p, "hwnd", required: true),
                        GetString(p, "role"),
                        GetString(p, "name"),
                        GetString(p, "nameContains"),
                        GetString(p, "automationId"),
                        GetString(p, "valueContains"),
                        GetBool(p, "refresh", false),
                        GetString(p, "className"));

                case "click":
                    return uia.Click(
                        GetHwnd(p, "hwnd", required: true),
                        GetNullableInt(p, "nodeId"),
                        GetNullableInt(p, "x"),
                        GetNullableInt(p, "y"),
                        GetString(p, "button") ?? "left",
                        GetInt(p, "clicks", 1),
                        GetString(p, "mode") ?? "auto",
                        GetBool(p, "force", false),
                        GetString(p, "targetHandle"),
                        GetString(p, "observationId"),
                        GetBool(p, "allowRebind", true),
                        GetBool(p, "verifyEffect", false),
                        GetBool(p, "selfHeal", false),
                        GetInt(p, "settleMs", 0),
                        GetBool(p, "returnDiff", false),
                        captureDir);

                case "set_value":
                    return uia.SetValue(
                        GetHwnd(p, "hwnd", required: true),
                        GetInt(p, "nodeId", -1),
                        GetString(p, "text") ?? "",
                        GetBool(p, "verify", true),
                        GetString(p, "targetHandle"),
                        GetString(p, "observationId"),
                        GetBool(p, "allowRebind", true),
                        GetInt(p, "settleMs", 0),
                        GetBool(p, "returnDiff", false),
                        captureDir);

                case "type_text":
                    return uia.TypeText(
                        GetHwnd(p, "hwnd", required: true),
                        GetNullableInt(p, "nodeId"),
                        GetString(p, "text") ?? "",
                        GetBool(p, "clearFirst", false),
                        GetString(p, "mode") ?? "auto",
                        GetString(p, "targetHandle"),
                        GetString(p, "observationId"),
                        GetBool(p, "allowRebind", true),
                        GetInt(p, "settleMs", 0),
                        GetBool(p, "returnDiff", false),
                        captureDir);

                case "act":
                    return uia.ActSemantic(
                        GetHwnd(p, "hwnd", required: true),
                        GetString(p, "op") ?? "click",
                        GetString(p, "role"),
                        GetString(p, "name"),
                        GetString(p, "automationId"),
                        GetString(p, "text"),
                        GetString(p, "keys"),
                        GetBool(p, "verifyEffect", true),
                        GetBool(p, "selfHeal", true),
                        GetInt(p, "settleMs", 80),
                        GetBool(p, "returnDiff", true),
                        captureDir);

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
                        GetBool(p, "annotate", false),
                        GetString(p, "format") ?? "png",
                        GetInt(p, "quality", 82),
                        GetBool(p, "useGpu", true),
                        GetBool(p, "roiDiff", false));

                case "pip_control":
                {
                    var action = (GetString(p, "action") ?? "status").Trim().ToLowerInvariant();
                    if (action == "show")
                        return uia.Hud.ShowPip(GetHwnd(p, "hwnd", required: true), GetString(p, "title"), GetNullableInt(p, "zoom"), GetBool(p, "force", true));
                    if (action == "hide" || action == "off")
                        return uia.Hud.HidePip();
                    return uia.Hud.GetPipStatus();
                }

                case "route_oracle_status":
                    return uia.Oracle.GetStats();

                case "route_oracle_reset":
                    return uia.Oracle.Reset();

                case "recipe_record_start":
                    return uia.Recipes.StartRecording(GetString(p, "id") ?? "", GetString(p, "description"), GetString(p, "process"));

                case "recipe_record_stop":
                    return uia.Recipes.StopRecording(GetBool(p, "save", true));

                case "recipe_list":
                    return uia.Recipes.ListRecipes();

                case "recipe_get":
                    return uia.Recipes.GetRecipe(GetString(p, "id") ?? "");

                case "recipe_delete":
                    return uia.Recipes.DeleteRecipe(GetString(p, "id") ?? "");

                case "recipe_save":
                {
                    var steps = new List<SemanticRecipeStep>();
                    if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("steps", out var stArr) && stArr.ValueKind == JsonValueKind.Array)
                    {
                        steps = JsonSerializer.Deserialize<List<SemanticRecipeStep>>(stArr.GetRawText(), JsonOpts) ?? new List<SemanticRecipeStep>();
                    }
                    return uia.Recipes.SaveRecipe(GetString(p, "id") ?? "", GetString(p, "description") ?? "", GetString(p, "process"), steps);
                }

                case "recipe_run":
                {
                    Dictionary<string, string>? vars = null;
                    if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("vars", out var vEl) && vEl.ValueKind == JsonValueKind.Object)
                    {
                        vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var kv in vEl.EnumerateObject())
                            vars[kv.Name] = kv.Value.ValueKind == JsonValueKind.String ? (kv.Value.GetString() ?? "") : kv.Value.ToString();
                    }
                    return uia.Recipes.RunRecipe(
                        GetString(p, "id") ?? "",
                        GetHwnd(p, "hwnd", required: false),
                        vars,
                        uia,
                        captureDir,
                        GetBool(p, "surgicalScreenshotOnFail", true));
                }

                case "capture_monitor":
                    return uia.CaptureMonitor(
                        GetInt(p, "monitorIndex", 0),
                        captureDir,
                        GetInt(p, "maxWidth", 1920),
                        GetString(p, "format") ?? "jpeg",
                        GetInt(p, "quality", 82),
                        GetBool(p, "includeBase64", false));

                case "wait_visual_stable":
                    return uia.WaitVisualStable(
                        GetHwnd(p, "hwnd", required: true),
                        GetInt(p, "quietMs", 500),
                        GetInt(p, "timeoutMs", 8000),
                        GetInt(p, "intervalMs", 40),
                        GetNullableDouble(p, "maxDiff") ?? 0.008,
                        GetNullableInt(p, "x"),
                        GetNullableInt(p, "y"),
                        GetNullableInt(p, "width"),
                        GetNullableInt(p, "height"));

                case "wait_visual_change":
                    return uia.WaitVisualChange(
                        GetHwnd(p, "hwnd", required: true),
                        GetInt(p, "timeoutMs", 8000),
                        GetInt(p, "intervalMs", 20),
                        GetNullableDouble(p, "minDiff") ?? 0.012,
                        GetNullableInt(p, "x"),
                        GetNullableInt(p, "y"),
                        GetNullableInt(p, "width"),
                        GetNullableInt(p, "height"));

                case "benchmark_capture":
                    return uia.BenchmarkCapture(
                        GetHwnd(p, "hwnd", required: true),
                        captureDir,
                        GetInt(p, "frames", 30));

                case "ghost_enter":
                    return uia.EnterGhostMode(
                        GetHwnd(p, "hwnd", required: true),
                        (byte)Math.Clamp(GetInt(p, "alpha", 1), 1, 255),
                        GetBool(p, "clickThrough", true));

                case "ghost_exit":
                    return uia.ExitGhostMode(GetHwnd(p, "hwnd", required: true));

                case "ghost_restore_all":
                    return uia.RestoreAllGhostWindows();

                case "wake_accessibility":
                    return uia.WakeAccessibility(GetHwnd(p, "hwnd", required: true));

                case "element_at_point":
                    return uia.ElementAtPoint(GetNullableInt(p, "x"), GetNullableInt(p, "y"));

                case "desktop_digest":
                    return uia.DesktopDigest();

                case "trigger_add":
                    return uia.Watcher.AddTrigger(new DesktopTriggerRule
                    {
                        Id = GetString(p, "id") ?? string.Empty,
                        Kind = GetString(p, "kind") ?? "window",
                        Process = GetString(p, "process"),
                        Pattern = GetString(p, "pattern"),
                        Hwnd = GetHwnd(p, "hwnd", required: false).ToInt64(),
                        RegionX = GetNullableInt(p, "x"),
                        RegionY = GetNullableInt(p, "y"),
                        RegionW = GetNullableInt(p, "width"),
                        RegionH = GetNullableInt(p, "height"),
                        MinDiff = GetNullableDouble(p, "minDiff") ?? 0.015,
                        IntervalMs = GetInt(p, "intervalMs", 150),
                        MaxHits = GetInt(p, "maxHits", 50),
                        ExpiresAtTick = Environment.TickCount64 + Math.Clamp(GetInt(p, "ttlMs", 600_000), 1000, 86_400_000)
                    });

                case "trigger_remove":
                    return uia.Watcher.RemoveTrigger(GetString(p, "id"));

                case "trigger_list":
                    return uia.Watcher.ListTriggers();

                case "trigger_events":
                    return new { ok = true, events = uia.Watcher.GetTriggerEvents(GetBool(p, "clear", false)) };

                case "find_dialogs":
                    return uia.FindDialogs(GetHwnd(p, "hwnd", required: true), GetBaseline());

                case "progress":
                    uia.ReportProgress(
                        GetHwnd(p, "hwnd", required: false),
                        GetString(p, "text") ?? "",
                        GetNullableDouble(p, "ratio"));
                    return new { ok = true };

                case "uia_pattern":
                    return uia.PerformPatternAction(
                        GetHwnd(p, "hwnd", required: true),
                        GetInt(p, "nodeId", -1),
                        GetString(p, "action") ?? "",
                        GetNullableBool(p, "desiredBool"),
                        GetNullableDouble(p, "desiredNumber"));

                case "paste_text":
                    return uia.PasteText(
                        GetHwnd(p, "hwnd", required: true),
                        GetNullableInt(p, "nodeId"),
                        GetString(p, "text") ?? "",
                        GetBool(p, "clearFirst", false),
                        GetBool(p, "restoreClipboard", true));

                case "paste_files":
                    return uia.PasteFiles(
                        GetHwnd(p, "hwnd", required: true),
                        GetNullableInt(p, "nodeId"),
                        GetStringArray(p, "files"),
                        GetBool(p, "restoreClipboard", true));

                case "drag":
                    return uia.Drag(
                        GetHwnd(p, "hwnd", required: true),
                        GetInt(p, "fromX", 0),
                        GetInt(p, "fromY", 0),
                        GetInt(p, "toX", 0),
                        GetInt(p, "toY", 0),
                        GetInt(p, "steps", 12),
                        GetString(p, "mode") ?? "auto");

                case "clipboard_get":
                    return uia.ClipboardGetText();

                case "clipboard_set":
                    return uia.ClipboardSetText(GetString(p, "text") ?? "");

                case "clipboard_set_files":
                    return uia.ClipboardSetFiles(GetStringArray(p, "files"));

                case "list_monitors":
                    return uia.ListMonitors();

                case "move_resize":
                    return uia.MoveResizeWindow(
                        GetHwnd(p, "hwnd", required: true),
                        GetInt(p, "x", 0),
                        GetInt(p, "y", 0),
                        GetInt(p, "width", 800),
                        GetInt(p, "height", 600));

                case "move_to_monitor":
                    return uia.MoveWindowToMonitor(
                        GetHwnd(p, "hwnd", required: true),
                        GetInt(p, "monitorIndex", 0),
                        GetString(p, "snap"));

                case "process_launch":
                    return uia.LaunchProcess(
                        GetString(p, "fileName") ?? "",
                        GetString(p, "arguments"),
                        GetString(p, "workingDir"),
                        GetBool(p, "stripElectron", true),
                        GetBool(p, "enableAccessibility", false));

                case "process_list":
                    return uia.ListProcesses(GetString(p, "filter"));

                case "process_kill":
                    return uia.KillProcess(
                        GetNullableInt(p, "pid"),
                        GetString(p, "processName"));

                case "find_image":
                    return uia.FindImageInWindow(
                        GetHwnd(p, "hwnd", required: true),
                        captureDir,
                        GetString(p, "templatePath") ?? "",
                        GetNullableDouble(p, "threshold") ?? 0.86,
                        GetInt(p, "maxMatches", 5),
                        GetNullableInt(p, "x"),
                        GetNullableInt(p, "y"),
                        GetNullableInt(p, "width"),
                        GetNullableInt(p, "height"));

                case "compare_frames":
                    return uia.CompareWindowFrames(
                        GetString(p, "pathA") ?? "",
                        GetString(p, "pathB") ?? "");

                default:
                    throw new CuaException("UNKNOWN_METHOD", $"Unknown driver method '{method}'.");
            }
        }

        /// <summary>
        /// Stateless atomic declarative batch executor (inspired by cua-driver run_steps).
        /// Safe for HTTP SDKs (zero deadlock risk) and serves as the primary execution mode under bounded manifests.
        /// </summary>
        private static object ExecuteDeclarativeSteps(JsonElement p, SafetyGuard guard, UiaEngine uia, string captureDir, string clientId)
        {
            if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("steps", out var stepsEl) || stepsEl.ValueKind != JsonValueKind.Array)
                throw new CuaException("INVALID_ARGUMENT", "run_steps requires a 'steps' array.");

            var agentId = GetString(p, "agentId") ?? "run-steps";
            bool stopOnError = GetBool(p, "stopOnError", true);
            bool finalFlag = GetBool(p, "final", true);
            long activeHwnd = GetHwnd(p, "targetHwnd", required: false).ToInt64();
            var sw = System.Diagnostics.Stopwatch.StartNew();

            bool acquiredHere = false;
            if (_daemon != null)
            {
                if (!_daemon.IsOwner(clientId))
                {
                    _daemon.AcquireBatchSlotAsync(clientId, agentId, GetInt(p, "queueWaitMs", 60000), 120000).GetAwaiter().GetResult();
                    acquiredHere = true;
                }
            }
            else if (!_holdsExecMutex)
            {
                AcquireStdioExecLock();
                acquiredHere = true;
            }

            var results = new List<object>();
            bool allOk = true;
            try
            {
                if (acquiredHere)
                {
                    SetBaseline(uia.CaptureVisibleWindowSet());
                    guard.BeginBatch(new IntPtr(activeHwnd), agentId);
                }

                int idx = 0;
                foreach (var step in stepsEl.EnumerateArray())
                {
                    if (step.ValueKind != JsonValueKind.Object) continue;
                    string op = (GetString(step, "op") ?? GetString(step, "method") ?? "").Trim();
                    if (string.IsNullOrEmpty(op))
                        throw new CuaException("INVALID_ARGUMENT", $"Step #{idx} missing 'op' or 'method'.");

                    try
                    {
                        object? stepResult;
                        if (string.Equals(op, "sleep", StringComparison.OrdinalIgnoreCase))
                        {
                            int ms = Math.Clamp(GetInt(step, "ms", 100), 1, 30000);
                            Thread.Sleep(ms);
                            stepResult = new { ok = true, sleptMs = ms };
                        }
                        else if (string.Equals(op, "find_window", StringComparison.OrdinalIgnoreCase))
                        {
                            guard.Capabilities?.EnsureMethodAllowed("list_windows", actor: clientId);
                            var wins = uia.ListWindows(GetString(step, "process"), GetString(step, "titleContains"), GetBool(step, "includeMinimized", false));
                            if (wins.Count == 0)
                                throw new CuaException("WINDOW_NOT_FOUND", $"Step #{idx} find_window matched no window.");
                            dynamic first = wins[0];
                            activeHwnd = (long)first.hwnd;
                            stepResult = wins[0];
                        }
                        else
                        {
                            // Inject activeHwnd if step omitted hwnd and resolve optional inline selector -> nodeId
                            var stepArgs = NormalizeStepParams(step, activeHwnd, op, uia, guard, clientId);
                            stepResult = Dispatch(op, stepArgs, guard, uia, captureDir, clientId);
                        }

                        results.Add(new { step = idx, op, ok = true, result = stepResult });
                    }
                    catch (CuaException cex)
                    {
                        allOk = false;
                        results.Add(new { step = idx, op, ok = false, error = new { code = cex.Code, message = cex.Message } });
                        if (stopOnError) break;
                    }
                    catch (Exception ex)
                    {
                        allOk = false;
                        results.Add(new { step = idx, op, ok = false, error = new { code = "STEP_ERROR", message = ex.Message } });
                        if (stopOnError) break;
                    }
                    idx++;
                }
            }
            finally
            {
                if (acquiredHere)
                {
                    try { guard.EndBatch(allOk, sw.ElapsedMilliseconds, finalFlag, null, IntPtr.Zero, null); } catch { }
                    if (_daemon != null) _daemon.ReleaseBatchSlot(clientId);
                    else ReleaseStdioExecLock();
                }
            }

            return new
            {
                ok = allOk,
                agentId,
                activeHwnd = activeHwnd != 0 ? activeHwnd : (long?)null,
                elapsedMs = sw.ElapsedMilliseconds,
                stepsExecuted = results.Count,
                results
            };
        }

        private static JsonElement NormalizeStepParams(JsonElement step, long activeHwnd, string op, UiaEngine uia, SafetyGuard guard, string clientId)
        {
            var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in step.EnumerateObject())
            {
                if (string.Equals(prop.Name, "op", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(prop.Name, "method", StringComparison.OrdinalIgnoreCase))
                    continue;
                dict[prop.Name] = prop.Value;
            }

            if (!dict.ContainsKey("hwnd") && activeHwnd != 0)
            {
                dict["hwnd"] = activeHwnd;
            }

            if (step.TryGetProperty("selector", out var selEl) && selEl.ValueKind == JsonValueKind.Object && !dict.ContainsKey("nodeId"))
            {
                long targetH = activeHwnd;
                if (step.TryGetProperty("hwnd", out var hEl) && hEl.ValueKind == JsonValueKind.Number && hEl.TryGetInt64(out var hv))
                    targetH = hv;
                if (targetH != 0)
                {
                    guard.Capabilities?.EnsureMethodAllowed("find_nodes", actor: clientId);
                    dynamic found = uia.FindNodes(
                        new IntPtr(targetH),
                        GetString(selEl, "role"),
                        GetString(selEl, "name"),
                        GetString(selEl, "nameContains"),
                        GetString(selEl, "automationId"),
                        GetString(selEl, "valueContains"),
                        GetBool(selEl, "refresh", true),
                        GetString(selEl, "className"));
                    var nodes = found.nodes as IEnumerable<NodeSnapshot>;
                    var firstNode = nodes?.FirstOrDefault();
                    if (firstNode == null)
                        throw new CuaException("NODE_NOT_FOUND", $"Selector in step '{op}' matched 0 controls.");
                    dict["nodeId"] = firstNode.Id;
                }
            }

            var json = JsonSerializer.Serialize(dict, JsonOpts);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }

        private static void AcquireStdioExecLock()
        {
            if (_holdsExecMutex)
                throw new CuaException("BUSY_CONCURRENT", "Another CUA batch is currently executing.");
            try
            {
                bool acquired = _execMutex != null && _execMutex.WaitOne(0);
                if (!acquired)
                    throw new CuaException("BUSY_CONCURRENT", "Another process is currently running a CUA batch.");
                _holdsExecMutex = true;
            }
            catch (AbandonedMutexException)
            {
                _holdsExecMutex = true;
            }
        }

        private static void ReleaseStdioExecLock()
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

        private static string[] GetStringArray(JsonElement p, string prop)
        {
            if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty(prop, out var v) || v.ValueKind != JsonValueKind.Array)
                return Array.Empty<string>();
            var list = new List<string>();
            foreach (var item in v.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
                }
            }
            return list.ToArray();
        }

        private static List<AutoPilotRule> ParseAutoPilotRules(JsonElement p)
        {
            var list = new List<AutoPilotRule>();
            if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("rules", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return list;
            long now = Environment.TickCount64;
            int defaultTtl = GetInt(p, "ttlMs", 300_000);
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                int ttl = GetInt(item, "ttlMs", defaultTtl);
                list.Add(new AutoPilotRule
                {
                    Id = GetString(item, "id") ?? string.Empty,
                    Process = GetString(item, "process"),
                    TitleRegex = GetString(item, "titleRegex"),
                    BodyRegex = GetString(item, "bodyRegex"),
                    ButtonRegex = GetString(item, "buttonRegex"),
                    Action = GetString(item, "action") ?? "clickButton",
                    Keys = GetString(item, "keys"),
                    MaxHits = GetInt(item, "maxHits", 50),
                    ExpiresAtTick = now + Math.Clamp(ttl <= 0 ? 300_000 : ttl, 1000, 86_400_000)
                });
            }
            return list;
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
                throw new CuaException("INVALID_ARGUMENT", $"Missing required integer handle '{prop}'.");
            return IntPtr.Zero;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace WinCuaDriver
{
    public static class Program
    {
        public const string Version = "8.0.0";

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
                        grounder = uia.Grounder.GetStatus(),
                        loopGuard = uia.Loops.GetStatus(IntPtr.Zero),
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
                        GetString(p, "pointerInputPolicy"),
                        GetString(p, "speedProfile"),
                        GetNullableBool(p, "doubleEscStopEnabled"),
                        GetNullableBool(p, "ephemeralPrivacy"),
                        GetNullableBool(p, "redactPasswords"));

                case "set_speed_profile":
                    return guard.SetSpeedProfile(
                        GetString(p, "preset") ?? GetString(p, "speed") ?? GetString(p, "profile"),
                        GetNullableDouble(p, "cursorPxPerSec"),
                        GetNullableInt(p, "settleMs"),
                        GetNullableInt(p, "clickHoldMs"),
                        GetNullableInt(p, "typeIntervalMs"),
                        GetNullableBool(p, "nonBlockingCursor"),
                        GetBool(p, "persist", false));

                case "steer_push":
                    return guard.PushSteer(
                        GetString(p, "kind") ?? "redirect",
                        GetString(p, "text") ?? GetString(p, "message"),
                        GetString(p, "speed"),
                        GetString(p, "source"));

                case "steer_poll":
                    return guard.PollSteer(GetBool(p, "consume", true));

                case "steer_clear":
                    return guard.ClearSteer();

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
                        GetBool(p, "roiDiff", false),
                        GetString(p, "annotateMode"),
                        GetNullableBool(p, "ephemeral"));

                // --- v6.0 OmniStream: Warm Video Stream, Native RAM OCR, Continuous Gestures, CoachOverlay, Audio, OS Reactor, Burst & Parallel ---
                case "stream_start":
                    return uia.Stream.StartStream(
                        GetHwnd(p, "hwnd", required: true),
                        GetInt(p, "fps", 15),
                        GetInt(p, "idleTimeoutMs", 15000),
                        GetNullableDouble(p, "minDiff") ?? 0.004,
                        GetBool(p, "includeJpeg", true),
                        GetInt(p, "quality", 72),
                        GetInt(p, "maxWidth", 1280),
                        GetString(p, "deltaMode") ?? "atlas");

                case "stream_stop":
                    return uia.Stream.StopStream(GetHwnd(p, "hwnd", required: false));

                case "stream_poll":
                    return uia.Stream.PollEvents(GetLong(p, "sinceSeq", 0), GetLong(p, "hwnd", 0), GetInt(p, "limit", 20));

                case "stream_status":
                    return uia.Stream.GetStatus();

                case "ocr_window":
                    return uia.OcrWindow(
                        GetHwnd(p, "hwnd", required: true),
                        GetNullableInt(p, "x"), GetNullableInt(p, "y"), GetNullableInt(p, "width"), GetNullableInt(p, "height"),
                        GetString(p, "lang"));

                case "find_text":
                    return uia.FindTextInWindow(
                        GetHwnd(p, "hwnd", required: true),
                        GetString(p, "query") ?? GetString(p, "text") ?? "",
                        GetBool(p, "regex", false),
                        GetNullableInt(p, "x"), GetNullableInt(p, "y"), GetNullableInt(p, "width"), GetNullableInt(p, "height"),
                        GetString(p, "lang"));

                case "click_text":
                    return uia.ClickTextInWindow(
                        GetHwnd(p, "hwnd", required: true),
                        GetString(p, "query") ?? GetString(p, "text") ?? "",
                        GetBool(p, "regex", false),
                        GetInt(p, "occurrence", 0),
                        GetString(p, "button") ?? "left",
                        GetInt(p, "clicks", 1),
                        GetNullableInt(p, "x"), GetNullableInt(p, "y"), GetNullableInt(p, "width"), GetNullableInt(p, "height"),
                        GetString(p, "lang"));

                case "wait_text":
                    return uia.WaitTextInWindow(
                        GetHwnd(p, "hwnd", required: true),
                        GetString(p, "query") ?? GetString(p, "text") ?? "",
                        GetBool(p, "regex", false),
                        GetInt(p, "timeoutMs", 8000),
                        GetInt(p, "intervalMs", 120),
                        GetNullableInt(p, "x"), GetNullableInt(p, "y"), GetNullableInt(p, "width"), GetNullableInt(p, "height"),
                        GetString(p, "lang"));

                case "hover":
                    return uia.Hover(GetHwnd(p, "hwnd", required: true), GetNullableInt(p, "nodeId"), GetNullableInt(p, "x"), GetNullableInt(p, "y"), GetInt(p, "durationMs", 0));

                case "drag":
                    return uia.Drag(
                        GetHwnd(p, "hwnd", required: true),
                        GetNullableInt(p, "x1") ?? GetInt(p, "fromX", 0),
                        GetNullableInt(p, "y1") ?? GetInt(p, "fromY", 0),
                        GetNullableInt(p, "x2") ?? GetInt(p, "toX", 0),
                        GetNullableInt(p, "y2") ?? GetInt(p, "toY", 0),
                        GetString(p, "button") ?? "left",
                        GetInt(p, "steps", 16),
                        GetInt(p, "durationMs", 220));

                case "drag_path":
                {
                    var pts = new List<(int x, int y)>();
                    if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("points", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in arr.EnumerateArray())
                            pts.Add((GetInt(el, "x", 0), GetInt(el, "y", 0)));
                    }
                    return uia.DragPath(GetHwnd(p, "hwnd", required: true), pts, GetString(p, "button") ?? "left", GetInt(p, "stepsPerSegment", 12), GetInt(p, "durationMs", 300));
                }

                case "mouse_down":
                    return uia.MouseButtonState(GetHwnd(p, "hwnd", required: false), GetInt(p, "x", 0), GetInt(p, "y", 0), GetString(p, "button") ?? "left", down: true);

                case "mouse_up":
                    return uia.MouseButtonState(GetHwnd(p, "hwnd", required: false), GetInt(p, "x", 0), GetInt(p, "y", 0), GetString(p, "button") ?? "left", down: false);

                case "key_down":
                    return uia.KeyState(GetString(p, "key") ?? "", down: true);

                case "key_up":
                    return uia.KeyState(GetString(p, "key") ?? "", down: false);

                case "hold_key":
                    return uia.HoldKey(GetString(p, "key") ?? "", GetInt(p, "durationMs", 300));

                case "zoom":
                    return uia.Zoom(GetHwnd(p, "hwnd", required: false), GetInt(p, "x", 0), GetInt(p, "y", 0), GetInt(p, "deltaSteps", 2));

                case "coach_annotate":
                {
                    var hwnd = GetHwnd(p, "hwnd", required: false);
                    var items = new List<(string? id, string? role, string? name, string? automationId, int? x, int? y, int? width, int? height, string? shape, string? label, string? stepBadge, string? accentColor, string? bgColor, string? textColor, int ttlMs)>();
                    if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in arr.EnumerateArray())
                        {
                            items.Add((
                                GetString(el, "id"), GetString(el, "role"), GetString(el, "name"), GetString(el, "automationId"),
                                GetNullableInt(el, "x"), GetNullableInt(el, "y"), GetNullableInt(el, "width"), GetNullableInt(el, "height"),
                                GetString(el, "shape"), GetString(el, "label"), GetString(el, "stepBadge"),
                                GetString(el, "accentColor"), GetString(el, "bgColor"), GetString(el, "textColor"),
                                GetInt(el, "ttlMs", 20000)));
                        }
                    }
                    else
                    {
                        items.Add((
                            GetString(p, "id"), GetString(p, "role"), GetString(p, "name"), GetString(p, "automationId"),
                            GetNullableInt(p, "x"), GetNullableInt(p, "y"), GetNullableInt(p, "width"), GetNullableInt(p, "height"),
                            GetString(p, "shape"), GetString(p, "label"), GetString(p, "stepBadge"),
                            GetString(p, "accentColor"), GetString(p, "bgColor"), GetString(p, "textColor"),
                            GetInt(p, "ttlMs", 20000)));
                    }
                    return uia.CoachAnnotate(hwnd, items, GetBool(p, "clearExisting", false));
                }

                case "coach_clear":
                    return uia.Hud.ClearCoachAnnotations();

                case "coach_status":
                    return uia.Hud.GetCoachStatus();

                case "coach_wait_click":
                {
                    var hwnd = GetHwnd(p, "hwnd", required: false);
                    var rect = new System.Drawing.Rectangle(GetInt(p, "x", 0), GetInt(p, "y", 0), Math.Max(20, GetInt(p, "width", 80)), Math.Max(20, GetInt(p, "height", 40)));
                    return uia.CoachWaitUserClick(hwnd, rect, GetInt(p, "timeoutMs", 30000), GetBool(p, "clearOnClick", true));
                }

                case "audio_start":
                    return uia.Audio.Start(GetInt(p, "sampleRate", 16000), GetNullableDouble(p, "vadThreshold") ?? 0.015, GetBool(p, "emitSilence", false));

                case "audio_stop":
                    return uia.Audio.Stop();

                case "audio_status":
                    return uia.Audio.GetStatus();

                case "audio_poll":
                    return uia.Audio.Poll(GetLong(p, "sinceSeq", 0), GetInt(p, "limit", 20), GetBool(p, "voiceOnly", false));

                case "watch_file":
                    return uia.OsReactor.AddFileWatch(GetString(p, "id"), GetString(p, "directory") ?? "", GetString(p, "filter") ?? "*.*", GetBool(p, "includeSubdirectories", false));

                case "unwatch_file":
                    return uia.OsReactor.RemoveFileWatch(GetString(p, "id") ?? "");

                case "wait_file":
                    return uia.OsReactor.WaitForFile(GetString(p, "directory") ?? "", GetString(p, "filter") ?? "*.*", GetInt(p, "timeoutMs", 15000), guard.BatchToken);

                case "watch_clipboard":
                    return uia.OsReactor.SetClipboardWatch(GetBool(p, "enabled", true));

                case "os_events_poll":
                    return uia.OsReactor.PollEvents(GetLong(p, "sinceSeq", 0), GetString(p, "kind"), GetInt(p, "limit", 40));

                case "os_events_status":
                    return uia.OsReactor.GetStatus();

                case "burst":
                    return ExecuteBurstPipeline(p, guard, uia, captureDir);

                case "parallel_windows":
                    return ExecuteParallelWindowsRpc(p, guard, uia, captureDir);

                // --- v7.0 FlashCore: Hybrid RIL, Streaming Actions, Multi-Tile Delta Atlas, 2D Pipeline Prefetch & TemporalGuard ---
                case "ril_exec":
                    return uia.Ril.ExecuteBatch(
                        GetString(p, "ril") ?? GetString(p, "text") ?? GetString(p, "commands") ?? string.Empty,
                        new RilExecOptions
                        {
                            Hwnd = GetHwnd(p, "hwnd", required: false),
                            CoordSpace = GetString(p, "coordSpace") ?? "norm1000",
                            Speed = GetString(p, "speed"),
                            StopOnError = GetBool(p, "stopOnError", true),
                            DedupWindowMs = GetInt(p, "dedupWindowMs", 0),
                            PrefetchAfter = GetBool(p, "prefetchAfter", true),
                            CaptureDir = captureDir
                        });

                case "ril_stream_open":
                    return uia.Ril.OpenStream(new RilExecOptions
                    {
                        Hwnd = GetHwnd(p, "hwnd", required: false),
                        CoordSpace = GetString(p, "coordSpace") ?? "norm1000",
                        Speed = GetString(p, "speed"),
                        StopOnError = GetBool(p, "stopOnError", false),
                        DedupWindowMs = GetInt(p, "dedupWindowMs", 0),
                        PrefetchAfter = GetBool(p, "prefetchAfter", true),
                        CaptureDir = captureDir
                    });

                case "ril_stream_push":
                    return uia.Ril.PushStreamChunk(
                        GetString(p, "sessionId") ?? string.Empty,
                        GetString(p, "chunk") ?? string.Empty,
                        GetBool(p, "flush", false));

                case "ril_stream_close":
                    return uia.Ril.CloseStream(GetString(p, "sessionId") ?? string.Empty);

                case "tile_delta":
                    return uia.GetTileDelta(
                        GetHwnd(p, "hwnd", required: true),
                        GetString(p, "mode") ?? "atlas",
                        GetInt(p, "maxWidth", 1024),
                        GetInt(p, "quality", 72),
                        GetBool(p, "resetBaseline", false),
                        GetNullableDouble(p, "fullFallbackRatio") ?? 0.45,
                        GetInt(p, "maxClusters", 4));

                case "pipeline_prefetch":
                {
                    var pfHwnd = GetHwnd(p, "hwnd", required: true);
                    uia.Stream.TriggerPostActionPrefetch(
                        pfHwnd,
                        GetString(p, "deltaMode") ?? "atlas",
                        GetInt(p, "maxWidth", 1024),
                        GetInt(p, "quality", 72),
                        GetInt(p, "waitChangeMs", 60));
                    return new { ok = true, hwnd = pfHwnd.ToInt64(), triggered = true };
                }

                case "pipeline_next_frame":
                    return uia.Stream.ConsumePipelinedFrame(
                        GetHwnd(p, "hwnd", required: true),
                        GetString(p, "deltaMode") ?? "atlas",
                        GetInt(p, "maxWidth", 1024),
                        GetInt(p, "quality", 72),
                        GetInt(p, "maxAgeMs", 800),
                        GetBool(p, "forceFull", false),
                        GetInt(p, "waitChangeMs", 0));

                case "temporal_state":
                    return uia.Stream.GetTemporalState(GetHwnd(p, "hwnd", required: true));

                // --- v8.0 HyperMind: Lossless Zoom Inspect, LoopGuard, InterfaceForge & Tier-5 Local Grounder ---
                case "zoom_inspect":
                    return uia.ZoomInspect(
                        GetHwnd(p, "hwnd", required: true),
                        GetNullableDouble(p, "x1") ?? 0,
                        GetNullableDouble(p, "y1") ?? 0,
                        GetNullableDouble(p, "x2") ?? 1000,
                        GetNullableDouble(p, "y2") ?? 1000,
                        GetString(p, "coordSpace") ?? "norm1000",
                        GetNullableDouble(p, "upscale") ?? 2.0,
                        GetInt(p, "quality", 86),
                        GetBool(p, "drawSubGrid", true));

                case "loop_guard_status":
                    return uia.Loops.GetStatus(GetHwnd(p, "hwnd", required: false));

                case "loop_guard_reset":
                    return uia.Loops.Reset(GetHwnd(p, "hwnd", required: false));

                case "interface_learn":
                {
                    var paramNames = GetStringArray(p, "params")?.ToList();
                    return uia.Interfaces.Learn(
                        GetString(p, "process") ?? string.Empty,
                        GetString(p, "name") ?? string.Empty,
                        GetString(p, "description") ?? string.Empty,
                        GetString(p, "kind") ?? "ril",
                        GetString(p, "payload") ?? string.Empty,
                        paramNames,
                        GetString(p, "windowClass"));
                }

                case "interface_list":
                    return uia.Interfaces.List(GetString(p, "process"));

                case "interface_delete":
                    return uia.Interfaces.Delete(
                        GetString(p, "process") ?? string.Empty,
                        GetString(p, "name") ?? string.Empty);

                case "interface_invoke":
                {
                    Dictionary<string, string>? vars = null;
                    if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("vars", out var vEl) && vEl.ValueKind == JsonValueKind.Object)
                    {
                        vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var kv in vEl.EnumerateObject())
                            vars[kv.Name] = kv.Value.ValueKind == JsonValueKind.String ? (kv.Value.GetString() ?? "") : kv.Value.ToString();
                    }
                    return uia.InvokeEvolvingInterface(
                        GetHwnd(p, "hwnd", required: true),
                        GetString(p, "process"),
                        GetString(p, "name") ?? string.Empty,
                        vars,
                        captureDir,
                        GetString(p, "speed"));
                }

                case "grounder_configure":
                    return uia.Grounder.Configure(
                        GetString(p, "endpointUrl") ?? GetString(p, "url"),
                        GetString(p, "model"),
                        GetString(p, "apiKey"),
                        GetString(p, "format"),
                        GetNullableInt(p, "timeoutMs"),
                        GetNullableBool(p, "enabled"),
                        GetNullableBool(p, "allowRemote"));

                case "grounder_status":
                    return uia.Grounder.GetStatus();

                case "ground_visual":
                    return uia.GroundVisual(
                        GetHwnd(p, "hwnd", required: true),
                        GetString(p, "query") ?? GetString(p, "text") ?? string.Empty,
                        GetBool(p, "clickAfter", false),
                        GetString(p, "button") ?? "left",
                        GetInt(p, "clicks", 1),
                        captureDir);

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
                    return uia.Recipes.StartRecording(GetString(p, "id") ?? GetString(p, "name") ?? "", GetString(p, "description"), GetString(p, "process"));

                case "recipe_record_stop":
                    return uia.Recipes.StopRecording(GetBool(p, "save", true));

                case "recipe_list":
                    return uia.Recipes.ListRecipes();

                case "recipe_get":
                    return uia.Recipes.GetRecipe(GetString(p, "id") ?? GetString(p, "name") ?? "");

                case "recipe_delete":
                    return uia.Recipes.DeleteRecipe(GetString(p, "id") ?? GetString(p, "name") ?? "");

                case "recipe_save":
                {
                    var steps = new List<SemanticRecipeStep>();
                    if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("steps", out var stArr) && stArr.ValueKind == JsonValueKind.Array)
                    {
                        steps = JsonSerializer.Deserialize<List<SemanticRecipeStep>>(stArr.GetRawText(), JsonOpts) ?? new List<SemanticRecipeStep>();
                    }
                    return uia.Recipes.SaveRecipe(GetString(p, "id") ?? GetString(p, "name") ?? "", GetString(p, "description") ?? "", GetString(p, "process"), steps);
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
                    var rHwnd = GetHwnd(p, "hwnd", required: false);
                    if (rHwnd == IntPtr.Zero) rHwnd = GetHwnd(p, "targetHwnd", required: false);
                    return uia.Recipes.RunRecipe(
                        GetString(p, "id") ?? GetString(p, "name") ?? "",
                        rHwnd,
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

        private static object ExecuteBurstPipeline(JsonElement p, SafetyGuard guard, UiaEngine uia, string captureDir, bool allowSpeedOverride = true)
        {
            if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("actions", out var arr) || arr.ValueKind != JsonValueKind.Array)
                throw new CuaException("INVALID_ARGUMENT", "burst requires an 'actions' array.");

            IntPtr defaultHwnd = GetHwnd(p, "hwnd", required: false);
            bool stopOnError = GetBool(p, "stopOnError", true);
            string? speedOverride = allowSpeedOverride ? GetString(p, "speed") : null;
            var prevSpeed = guard.Speed;
            if (!string.IsNullOrWhiteSpace(speedOverride))
                guard.SetSpeedProfile(speedOverride);

            var sw = Stopwatch.StartNew();
            var results = new List<object>();
            var steered = new List<SteerDirective>();
            bool allOk = true;
            int idx = 0;

            try
            {
                foreach (var act in arr.EnumerateArray())
                {
                    guard.ThrowIfStopped();
                    var dirs = guard.DrainSteerDirectives();
                    if (dirs.Count > 0)
                    {
                        steered.AddRange(dirs);
                        if (dirs.Any(d => d.Kind == "abort" || d.Kind == "stop"))
                            throw new CuaException("USER_STOPPED", "Aborted by live steer directive.");
                        if (dirs.Any(d => d.Kind == "skip"))
                        {
                            results.Add(new { step = idx++, skipped = true, reason = "steer_skip" });
                            continue;
                        }
                    }

                    string op = (GetString(act, "op") ?? GetString(act, "type") ?? "click").Trim().ToLowerInvariant();
                    IntPtr h = GetHwnd(act, "hwnd", required: false);
                    if (h == IntPtr.Zero) h = defaultHwnd;

                    var stepSw = Stopwatch.StartNew();
                    try
                    {
                        object stepRes = op switch
                        {
                            "click" => uia.Click(
                                h,
                                GetNullableInt(act, "nodeId"),
                                GetNullableInt(act, "x"),
                                GetNullableInt(act, "y"),
                                GetString(act, "button") ?? "left",
                                GetInt(act, "clicks", 1),
                                GetString(act, "mode") ?? "auto",
                                force: true,
                                allowRebind: GetBool(act, "allowRebind", true),
                                targetHandle: GetString(act, "targetHandle"),
                                observationId: GetString(act, "observationId"),
                                verifyEffect: GetBool(act, "verifyEffect", false),
                                selfHeal: GetBool(act, "selfHeal", false),
                                settleMs: GetInt(act, "settleMs", guard.Speed.SettleMs),
                                returnDiff: false,
                                captureDir: captureDir),
                            "act" => uia.ActSemantic(
                                h,
                                GetString(act, "action") ?? "click",
                                GetString(act, "role"),
                                GetString(act, "name"),
                                GetString(act, "automationId"),
                                GetString(act, "text"),
                                GetString(act, "keys"),
                                verifyEffect: GetBool(act, "verifyEffect", false),
                                selfHeal: GetBool(act, "selfHeal", true),
                                settleMs: GetInt(act, "settleMs", guard.Speed.SettleMs),
                                returnDiff: false,
                                captureDir: captureDir),
                            "click_text" => uia.ClickTextInWindow(
                                h, GetString(act, "query") ?? GetString(act, "text") ?? "", GetBool(act, "regex", false),
                                GetInt(act, "occurrence", 0), GetString(act, "button") ?? "left", GetInt(act, "clicks", 1),
                                GetNullableInt(act, "x"), GetNullableInt(act, "y"), GetNullableInt(act, "width"), GetNullableInt(act, "height"),
                                GetString(act, "lang")),
                            "set_value" or "setvalue" => uia.SetValue(h, GetInt(act, "nodeId", -1), GetString(act, "text") ?? "", GetBool(act, "verify", false)),
                            "type_text" or "typetext" => uia.TypeText(h, GetNullableInt(act, "nodeId"), GetString(act, "text") ?? "", GetBool(act, "clearFirst", false), GetString(act, "mode") ?? "auto"),
                            "send_keys" or "sendkeys" => uia.SendKeys(h, GetNullableInt(act, "nodeId"), GetString(act, "keys") ?? ""),
                            "hover" => uia.Hover(h, GetNullableInt(act, "nodeId"), GetNullableInt(act, "x"), GetNullableInt(act, "y"), GetInt(act, "durationMs", 0)),
                            "drag" => uia.Drag(h, GetInt(act, "x1", 0), GetInt(act, "y1", 0), GetInt(act, "x2", 0), GetInt(act, "y2", 0), GetString(act, "button") ?? "left", GetInt(act, "steps", 12), GetInt(act, "durationMs", 150)),
                            "scroll" => uia.Scroll(h, GetNullableInt(act, "nodeId"), GetString(act, "direction") ?? "down", GetInt(act, "amount", 3)),
                            "sleep" or "wait" => SleepCancelable(GetInt(act, "ms", 20), guard),
                            _ => throw new CuaException("UNSUPPORTED_OP", $"Unsupported burst op '{op}'.")
                        };
                        results.Add(new { step = idx, op, ok = true, elapsedMs = stepSw.ElapsedMilliseconds, result = stepRes });
                    }
                    catch (CuaException cex) when (cex.Code == "USER_STOPPED")
                    {
                        allOk = false;
                        results.Add(new { step = idx, op, ok = false, code = cex.Code, error = cex.Message, elapsedMs = stepSw.ElapsedMilliseconds });
                        throw;
                    }
                    catch (Exception ex)
                    {
                        allOk = false;
                        results.Add(new { step = idx, op, ok = false, error = ex.Message, elapsedMs = stepSw.ElapsedMilliseconds });
                        if (stopOnError) break;
                    }
                    idx++;
                }
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(speedOverride))
                    guard.SetSpeedProfile(prevSpeed.Name, prevSpeed.CursorPxPerSec, prevSpeed.SettleMs, prevSpeed.ClickHoldMs, prevSpeed.TypeIntervalMs, prevSpeed.NonBlockingCursor);
            }

            sw.Stop();
            if (defaultHwnd != IntPtr.Zero && results.Count > 0)
            {
                uia.Stream.RecordAction(defaultHwnd, $"burst({results.Count})", $"burst:{results.Count}");
                if (GetBool(p, "prefetchAfter", false))
                    uia.Stream.TriggerPostActionPrefetch(defaultHwnd);
            }
            double totalMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
            double avgMs = results.Count > 0 ? Math.Round(sw.Elapsed.TotalMilliseconds / results.Count, 3) : 0.0;
            double cpm = sw.Elapsed.TotalMilliseconds > 0.01 ? Math.Round(results.Count * 60000.0 / sw.Elapsed.TotalMilliseconds, 1) : 0.0;

            return new
            {
                ok = allOk,
                count = results.Count,
                elapsedMs = totalMs,
                avgStepMs = avgMs,
                actionsPerMin = cpm,
                speed = speedOverride ?? guard.Speed.Name,
                steered,
                results
            };
        }

        private static object SleepCancelable(int ms, SafetyGuard guard)
        {
            int clamped = Math.Clamp(ms, 0, 30000);
            var ct = guard.BatchToken;
            if (clamped > 0)
            {
                try { ct.WaitHandle.WaitOne(clamped); }
                catch (ObjectDisposedException) { }
            }
            guard.ThrowIfStopped();
            return new { sleptMs = clamped };
        }

        private static object ExecuteParallelWindowsRpc(JsonElement p, SafetyGuard guard, UiaEngine uia, string captureDir)
        {
            if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("tasks", out var arr) || arr.ValueKind != JsonValueKind.Array)
                throw new CuaException("INVALID_ARGUMENT", "parallel_windows requires a 'tasks' array of { hwnd, actions }.");

            var taskSpecs = arr.EnumerateArray().Select(el => el.Clone()).ToList();
            var sw = Stopwatch.StartNew();
            var results = new object[taskSpecs.Count];
            CuaException? stopEx = null;

            try
            {
                System.Threading.Tasks.Parallel.For(0, taskSpecs.Count, new System.Threading.Tasks.ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Clamp(taskSpecs.Count, 1, 6),
                    CancellationToken = guard.BatchToken
                }, i =>
                {
                    var spec = taskSpecs[i];
                    try
                    {
                        results[i] = new
                        {
                            index = i,
                            hwnd = GetLong(spec, "hwnd", 0),
                            ok = true,
                            burst = ExecuteBurstPipeline(spec, guard, uia, captureDir, allowSpeedOverride: false)
                        };
                    }
                    catch (CuaException cex) when (cex.Code == "USER_STOPPED")
                    {
                        Interlocked.CompareExchange(ref stopEx, cex, null);
                    }
                    catch (Exception ex)
                    {
                        results[i] = new
                        {
                            index = i,
                            hwnd = GetLong(spec, "hwnd", 0),
                            ok = false,
                            error = ex.Message
                        };
                    }
                });
            }
            catch (OperationCanceledException)
            {
                throw new CuaException("USER_STOPPED", "parallel_windows aborted by user.");
            }

            if (stopEx != null) throw stopEx;
            guard.ThrowIfStopped();

            sw.Stop();
            return new
            {
                ok = results.All(r => r != null && (bool)((dynamic)r).ok),
                taskCount = taskSpecs.Count,
                elapsedMs = sw.ElapsedMilliseconds,
                results
            };
        }

        private static long GetLong(JsonElement p, string prop, long defaultVal)
        {
            if (p.ValueKind != JsonValueKind.Object) return defaultVal;
            if (!p.TryGetProperty(prop, out var v)) return defaultVal;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)) return n;
            if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var s)) return s;
            return defaultVal;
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

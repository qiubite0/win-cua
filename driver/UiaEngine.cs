using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using UIAutomationClient;

namespace WinCuaDriver
{
    public sealed class NodeSnapshot
    {
        public int Id { get; set; }
        public int ParentId { get; set; }
        public int Depth { get; set; }
        public string Role { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string AutomationId { get; set; } = string.Empty;
        public string ClassName { get; set; } = string.Empty;
        public string? Value { get; set; }
        public bool IsSecure { get; set; }
        public string? TargetHandle { get; set; }
        public bool IsEnabled { get; set; }
        public bool IsOffscreen { get; set; }
        public string? ToggleState { get; set; }
        public bool? IsSelected { get; set; }
        public long NativeHwnd { get; set; }
        public NodeRect Rect { get; set; } = new NodeRect();
        public List<string> Patterns { get; set; } = new List<string>();
    }

    public sealed class NodeRect
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    public sealed class TargetDescriptor
    {
        public int NodeId { get; set; }
        public string TargetHandle { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string NormalizedName { get; set; } = string.Empty;
        public string AutomationId { get; set; } = string.Empty;
        public string ClassName { get; set; } = string.Empty;
        public long NativeHwnd { get; set; }
        public List<string> AncestorFingerprint { get; set; } = new List<string>();
    }

    public sealed class WindowCache
    {
        public Dictionary<int, IUIAutomationElement> Elements { get; } = new Dictionary<int, IUIAutomationElement>();
        public Dictionary<int, NodeSnapshot> SnapshotMap { get; } = new Dictionary<int, NodeSnapshot>();
        public List<NodeSnapshot> Snapshots { get; } = new List<NodeSnapshot>();
        public Dictionary<string, string> StateFingerprints { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public Dictionary<int, TargetDescriptor> DescriptorsByNodeId { get; } = new Dictionary<int, TargetDescriptor>();
        public Dictionary<string, TargetDescriptor> DescriptorsByHandle { get; } = new Dictionary<string, TargetDescriptor>(StringComparer.Ordinal);
        public string ObservationId { get; set; } = string.Empty;
        public DateTime ExpiresAtUtc { get; set; }
        public uint Pid { get; set; }
        public long DirtyGen { get; set; }
        public bool InteractiveOnly { get; set; }
        public string EngineMode { get; set; } = "UIA3";
        public bool Truncated { get; set; }
        public byte[]? LumaGrid32 { get; set; }
        public Win32Input.RECT WindowRect { get; set; }
        public DateTime CapturedAtUtc { get; set; }
    }

    public sealed class SomMarkCacheItem
    {
        public int Mark { get; init; }
        public string Source { get; init; } = "uia";
        public int? NodeId { get; init; }
        public string? TargetHandle { get; init; }
        public string? ObservationId { get; init; }
        public string? Role { get; init; }
        public string? AutomationId { get; init; }
        public long NativeHwnd { get; init; }
        public string Label { get; init; } = string.Empty;
        public int CenterX { get; init; }
        public int CenterY { get; init; }
    }

    public sealed class UiaEngine : IDisposable
    {
        private readonly SafetyGuard _guard;
        private readonly OverlayHud _hud;
        private readonly Uia3Engine _uia3;
        private readonly GpuCaptureEngine _gpu;
        private readonly DialogWatcher _watcher;
        private readonly RouteOracle _routeOracle;
        private readonly RecipeEngine _recipeEngine;
        private readonly StreamEngine _stream;
        private readonly NativeOcrEngine _nativeOcr;
        private readonly AudioCaptureEngine _audio;
        private readonly OsEventReactor _osReactor;
        private readonly RilEngine _ril;
        private readonly LoopGuard _loopGuard;
        private readonly InterfaceForge _interfaces;
        private readonly LocalGrounderClient _grounder;
        private readonly Dictionary<long, WindowCache> _windowCaches = new Dictionary<long, WindowCache>();
        private readonly Dictionary<long, byte[]> _lastShotLuma = new Dictionary<long, byte[]>();
        private readonly Dictionary<long, Dictionary<int, SomMarkCacheItem>> _lastSomMarks = new Dictionary<long, Dictionary<int, SomMarkCacheItem>>();
        private readonly object _cacheLock = new object();
        private static int _captureWriteCounter;

        private static readonly HashSet<string> InteractiveRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Button", "Edit", "Document", "CheckBox", "RadioButton", "ComboBox",
            "ListItem", "MenuItem", "TabItem", "TreeItem", "Hyperlink", "Slider",
            "Spinner", "SplitButton", "DataItem", "MenuBar", "ToolBar"
        };

        private static readonly HashSet<string> ButtonLikeRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Button", "CheckBox", "RadioButton"
        };

        public UiaEngine(SafetyGuard guard, OverlayHud hud, string? stateDir = null)
        {
            _guard = guard;
            _hud = hud;
            _uia3 = new Uia3Engine();
            _gpu = new GpuCaptureEngine();
            _watcher = new DialogWatcher(guard, hud, _uia3, _gpu);
            var effectiveStateDir = !string.IsNullOrWhiteSpace(stateDir)
                ? stateDir
                : System.IO.Path.Combine(AppContext.BaseDirectory, "state");
            _routeOracle = new RouteOracle(effectiveStateDir);
            _recipeEngine = new RecipeEngine(effectiveStateDir);
            _nativeOcr = new NativeOcrEngine();
            _audio = new AudioCaptureEngine();
            _osReactor = new OsEventReactor();
            _stream = new StreamEngine(
                h => CaptureRawFrameDirect(h, waitNewFrameMs: 16),
                h => _watcher.GetWindowDirtyGen(h));
            _loopGuard = new LoopGuard();
            _interfaces = new InterfaceForge(effectiveStateDir);
            _grounder = new LocalGrounderClient();
            _ril = new RilEngine(guard, this);
            _hud.CapturePipFrame = h => TryCaptureFrameWithFallback(h, waitNewFrameMs: 12);
        }

        public bool TryResolveSomMark(IntPtr hwnd, int markId, out SomMarkCacheItem item)
        {
            item = null!;
            if (hwnd == IntPtr.Zero || markId <= 0) return false;
            SomMarkCacheItem? found = null;
            WindowCache? liveCache = null;
            lock (_cacheLock)
            {
                if (_lastSomMarks.TryGetValue(hwnd.ToInt64(), out var map) && map.TryGetValue(markId, out var raw))
                    found = raw;
                _windowCaches.TryGetValue(hwnd.ToInt64(), out liveCache);
            }
            if (found == null) return false;

            // Invariant guard: if _windowCaches[hwnd] was rebuilt (e.g. interactiveOnly=true -> false BFS),
            // re-bind the cached SoM mark to the current live NodeId using stable identity (TargetHandle / NativeHwnd / AutomationId / Role+Coords).
            int? resolvedNodeId = found.NodeId;
            if (found.Source == "uia" && liveCache != null &&
                !string.IsNullOrEmpty(found.ObservationId) &&
                !string.Equals(liveCache.ObservationId, found.ObservationId, StringComparison.Ordinal))
            {
                NodeSnapshot? matched = null;
                if (!string.IsNullOrEmpty(found.TargetHandle))
                    matched = liveCache.Snapshots.FirstOrDefault(s => string.Equals(s.TargetHandle, found.TargetHandle, StringComparison.Ordinal));
                if (matched == null && found.NativeHwnd != 0)
                    matched = liveCache.Snapshots.FirstOrDefault(s => s.NativeHwnd == found.NativeHwnd);
                if (matched == null && !string.IsNullOrEmpty(found.AutomationId))
                    matched = liveCache.Snapshots.FirstOrDefault(s => string.Equals(s.AutomationId, found.AutomationId, StringComparison.Ordinal) &&
                                                                      (string.IsNullOrEmpty(found.Role) || string.Equals(s.Role, found.Role, StringComparison.OrdinalIgnoreCase)));
                if (matched == null && !string.IsNullOrEmpty(found.Role))
                {
                    matched = liveCache.Snapshots
                        .Where(s => string.Equals(s.Role, found.Role, StringComparison.OrdinalIgnoreCase) &&
                                    (string.IsNullOrEmpty(found.Label) || string.Equals(s.Name, found.Label, StringComparison.Ordinal)))
                        .OrderBy(s => Math.Abs((s.Rect.X + s.Rect.Width / 2) - found.CenterX) + Math.Abs((s.Rect.Y + s.Rect.Height / 2) - found.CenterY))
                        .FirstOrDefault();
                }
                if (matched != null)
                {
                    resolvedNodeId = matched.Id;
                }
                else
                {
                    // Never allow a stale numeric NodeId to silently hit an unrelated control
                    resolvedNodeId = null;
                }
            }

            item = new SomMarkCacheItem
            {
                Mark = found.Mark,
                Source = found.Source,
                NodeId = resolvedNodeId,
                TargetHandle = found.TargetHandle,
                ObservationId = liveCache?.ObservationId ?? found.ObservationId,
                Role = found.Role,
                AutomationId = found.AutomationId,
                NativeHwnd = found.NativeHwnd,
                Label = found.Label,
                CenterX = found.CenterX,
                CenterY = found.CenterY
            };
            return true;
        }

        public object GetTileDelta(
            IntPtr hwnd,
            string mode = "atlas",
            int maxWidth = 1024,
            int quality = 72,
            bool resetBaseline = false,
            double fullFallbackRatio = 0.45,
            int maxClusters = 4)
        {
            var sw = Stopwatch.StartNew();
            _guard.ThrowIfStopped();
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            _guard.UpdateActiveTarget(hwnd);
            if (!Win32Input.IsWindow(hwnd))
                throw new CuaException("WINDOW_NOT_FOUND", $"Window 0x{hwnd.ToInt64():X} does not exist.");

            var frame = TryCaptureFrameWithFallback(hwnd, waitNewFrameMs: 24);
            if (frame == null || frame.Width <= 0 || frame.Height <= 0)
                throw new CuaException("CAPTURE_FAILED", $"Failed to capture frame for window 0x{hwnd.ToInt64():X}.");

            long hKey = hwnd.ToInt64();
            byte[] curGrid = VisionEngine.ComputeLumaGrid32(frame);
            byte[]? prevGrid = null;
            lock (_cacheLock)
            {
                if (!resetBaseline)
                    _lastShotLuma.TryGetValue(hKey, out prevGrid);
                _lastShotLuma[hKey] = curGrid;
            }

            var payload = VisionEngine.EncodeMultiTileDelta(frame, prevGrid, mode, maxWidth, quality, padPx: 20, minLumaDelta: 14, fullFallbackRatio: fullFallbackRatio, maxClusters: maxClusters);
            if (payload.DiffRatio >= 0.004)
                _stream.MarkVisualChange(hwnd, payload.DiffRatio);
            sw.Stop();
            return new
            {
                ok = true,
                hwnd = hKey,
                method = frame.Engine,
                elapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                temporal = _stream.GetTemporalState(hwnd),
                delta = payload
            };
        }

        private GpuFrame? CaptureRawFrameDirect(IntPtr hwnd, int waitNewFrameMs = 24)
        {
            if (_gpu.IsAvailable)
            {
                var gpuFrame = _gpu.TryCaptureWindow(hwnd, waitNewFrameMs);
                if (gpuFrame != null && gpuFrame.Width > 0 && gpuFrame.Height > 0)
                    return gpuFrame;
            }
            return Win32Input.CaptureWindowToBgraFrame(hwnd);
        }

        private GpuFrame? TryCaptureFrameWithFallback(IntPtr hwnd, int waitNewFrameMs = 24)
        {
            var warm = _stream.TryGetWarmFrame(hwnd, maxAgeMs: 90);
            if (warm != null && warm.Width > 0 && warm.Height > 0)
                return warm;
            return CaptureRawFrameDirect(hwnd, waitNewFrameMs);
        }

        public bool IsUia3Active => _uia3.IsUia3;
        public bool IsGpuCaptureActive => _gpu.IsAvailable;
        public string GpuCaptureStatus => _gpu.StatusSummary;
        public GpuCaptureEngine Gpu => _gpu;
        public DialogWatcher Watcher => _watcher;
        public RouteOracle Oracle => _routeOracle;
        public RecipeEngine Recipes => _recipeEngine;
        public StreamEngine Stream => _stream;
        public NativeOcrEngine NativeOcr => _nativeOcr;
        public AudioCaptureEngine Audio => _audio;
        public OsEventReactor OsReactor => _osReactor;
        public RilEngine Ril => _ril;
        public LoopGuard Loops => _loopGuard;
        public InterfaceForge Interfaces => _interfaces;
        public LocalGrounderClient Grounder => _grounder;
        public OverlayHud Hud => _hud;

        // --- WinCUA v8.0 HyperMind: Lossless Zoom Inspect, LoopGuard, InterfaceForge & Tier-5 Local Grounder ---

        public object ZoomInspect(
            IntPtr hwnd,
            double x1,
            double y1,
            double x2,
            double y2,
            string coordSpace = "norm1000",
            double upscale = 2.0,
            int quality = 86,
            bool drawSubGrid = true)
        {
            var sw = Stopwatch.StartNew();
            _guard.ThrowIfStopped();
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            _guard.UpdateActiveTarget(hwnd);
            if (!Win32Input.IsWindow(hwnd))
                throw new CuaException("WINDOW_NOT_FOUND", $"Window 0x{hwnd.ToInt64():X} does not exist.");

            var frame = TryCaptureFrameWithFallback(hwnd, waitNewFrameMs: 24);
            if (frame == null || frame.Width <= 0 || frame.Height <= 0)
                throw new CuaException("CAPTURE_FAILED", $"Failed to capture native frame for zoom_inspect on window 0x{hwnd.ToInt64():X}.");

            var z = VisionEngine.ZoomInspectBgra(frame, x1, y1, x2, y2, coordSpace, upscale, quality, drawSubGrid);
            sw.Stop();
            return new
            {
                ok = true,
                zoomInspect = true,
                hwnd = hwnd.ToInt64(),
                method = frame.Engine,
                elapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                windowWidth = z.WindowWidth,
                windowHeight = z.WindowHeight,
                crop = new { x = z.CropPixelRect.X, y = z.CropPixelRect.Y, width = z.CropPixelRect.Width, height = z.CropPixelRect.Height },
                normX1 = z.NormX1,
                normY1 = z.NormY1,
                normX2 = z.NormX2,
                normY2 = z.NormY2,
                outputWidth = z.OutputWidth,
                outputHeight = z.OutputHeight,
                upscaleFactor = z.UpscaleFactor,
                mimeType = z.MimeType,
                bytes = z.Bytes,
                base64 = z.Base64
            };
        }

        public LoopCheckResult EvaluateLoopGuard(IntPtr hwnd, string actionSig, int repeatThreshold = 3)
        {
            long osEventGen = 0;
            try { if (hwnd != IntPtr.Zero) osEventGen = _watcher.GetWindowOsEventGen(hwnd); } catch { }
            byte[]? grid = null;
            try
            {
                // Always capture a fresh post-action frame so stale warm frames never mask real progress
                var f = CaptureRawFrameDirect(hwnd, waitNewFrameMs: 12);
                if (f != null && f.Width > 0 && f.Height > 0)
                    grid = VisionEngine.ComputeLumaGrid32(f);
            }
            catch { }
            return _loopGuard.RecordAndEvaluate(hwnd, actionSig, osEventGen, grid, repeatThreshold);
        }

        public object GroundVisual(IntPtr hwnd, string query, bool clickAfter = false, string button = "left", int clicks = 1, string? captureDir = null)
        {
            _guard.ThrowIfStopped();
            _guard.EnsureAuthorized(hwnd, isWrite: clickAfter);
            if (!Win32Input.IsWindow(hwnd))
                throw new CuaException("WINDOW_NOT_FOUND", $"Window 0x{hwnd.ToInt64():X} does not exist.");
            if (!_grounder.IsConfigured)
                throw new CuaException("GROUNDER_NOT_CONFIGURED", "Tier-5 Local Grounder is not configured. Call grounder_configure or set WINCUA_GROUNDER_URL.");

            var frame = TryCaptureFrameWithFallback(hwnd, waitNewFrameMs: 24);
            if (frame == null || frame.Width <= 0 || frame.Height <= 0)
                throw new CuaException("CAPTURE_FAILED", $"Failed to capture frame for ground_visual on window 0x{hwnd.ToInt64():X}.");

            var g = _grounder.GroundElement(frame, query);
            if (!g.Ok)
                throw new CuaException("GROUNDER_ERROR", g.Error ?? "Local grounder request failed.", g);
            if (!g.Found)
                return new { ok = true, found = false, query, grounder = g };

            object? clickRes = null;
            if (clickAfter)
            {
                clickRes = Click(hwnd, null, g.X, g.Y, button, clicks, "auto", force: true, allowRebind: false,
                    verifyEffect: false, selfHeal: false, settleMs: _guard.Speed.SettleMs, returnDiff: false, captureDir: captureDir);
            }
            return new
            {
                ok = true,
                found = true,
                query,
                x = g.X,
                y = g.Y,
                normX = g.NormX,
                normY = g.NormY,
                confidence = g.Confidence,
                elapsedMs = g.ElapsedMs,
                provider = g.Provider,
                clicked = clickAfter,
                click = clickRes
            };
        }

        public object InvokeEvolvingInterface(
            IntPtr hwnd,
            string? processOverride,
            string name,
            Dictionary<string, string>? vars,
            string captureDir,
            string? speed = null)
        {
            _guard.ThrowIfStopped();
            string proc = !string.IsNullOrWhiteSpace(processOverride)
                ? processOverride.Trim()
                : (hwnd != IntPtr.Zero ? SafetyGuard.GetProcessNameForWindow(hwnd) : string.Empty);

            var cap = _interfaces.GetCapability(proc, name);
            if (cap == null)
                throw new CuaException("INTERFACE_NOT_FOUND", $"No evolved interface '{name}' found for process '{proc}'.");

            string rendered = _interfaces.RenderPayload(cap, vars);
            var sw = Stopwatch.StartNew();
            bool ok = false;
            try
            {
                string kindNorm = cap.Kind.ToLowerInvariant();
                if (kindNorm == "steps")
                    throw new CuaException("UNSUPPORTED_INTERFACE_KIND", "Interface kind 'steps' is not supported by interface_invoke; learn as 'ril' or 'keys'.");

                object execRes = kindNorm switch
                {
                    "keys" => SendKeys(hwnd, null, rendered),
                    _ => _ril.ExecuteBatch(rendered, new RilExecOptions
                    {
                        Hwnd = hwnd,
                        CoordSpace = "norm1000",
                        Speed = speed,
                        StopOnError = true,
                        PrefetchAfter = true,
                        CaptureDir = captureDir
                    })
                };
                sw.Stop();
                bool batchOk = true;
                if (execRes.GetType().GetProperty("ok")?.GetValue(execRes) is bool bOk)
                    batchOk = bOk;
                ok = batchOk;
                _interfaces.RecordOutcome(cap.Process, cap.Name, batchOk, sw.Elapsed.TotalMilliseconds);
                return new
                {
                    ok = batchOk,
                    process = cap.Process,
                    capability = cap.Name,
                    version = cap.Version,
                    kind = cap.Kind,
                    renderedPayload = rendered,
                    elapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                    result = execRes
                };
            }
            catch
            {
                sw.Stop();
                if (!ok) _interfaces.RecordOutcome(cap.Process, cap.Name, false, sw.Elapsed.TotalMilliseconds);
                throw;
            }
        }

        private static void ReleaseCacheCom(WindowCache? cache)
        {
            if (cache?.Elements == null) return;
            foreach (var el in cache.Elements.Values)
            {
                try { if (el != null && Marshal.IsComObject(el)) Marshal.ReleaseComObject(el); } catch { }
            }
            cache.Elements.Clear();
        }

        private void SetWindowCache(long hwndKey, WindowCache next)
        {
            WindowCache? old = null;
            lock (_cacheLock)
            {
                if (_windowCaches.TryGetValue(hwndKey, out var prev) && !ReferenceEquals(prev, next))
                {
                    old = prev;
                }
                _windowCaches[hwndKey] = next;
            }
            ReleaseCacheCom(old);
        }

        private bool TryGetWindowCache(long hwndKey, out WindowCache cache)
        {
            lock (_cacheLock)
            {
                return _windowCaches.TryGetValue(hwndKey, out cache!);
            }
        }

        public void ClearCaches()
        {
            List<WindowCache> snapshot;
            lock (_cacheLock)
            {
                snapshot = _windowCaches.Values.ToList();
                _windowCaches.Clear();
            }
            foreach (var cache in snapshot) ReleaseCacheCom(cache);
        }

        public void Dispose()
        {
            ClearCaches();
            try { Win32Input.RestoreAllGhostWindows(); } catch { }
            try { _stream.Dispose(); } catch { }
            try { _audio.Dispose(); } catch { }
            try { _osReactor.Dispose(); } catch { }
            try { _nativeOcr.Dispose(); } catch { }
            try { _grounder.Dispose(); } catch { }
            _watcher.Dispose();
            _gpu.Dispose();
        }

        public List<object> ListWindows(string? processFilter, string? titleContains, bool includeMinimized)
        {
            _guard.EnsureScreenUnlockedIfConfigured();
            var results = new List<object>();
            var fg = GetForegroundWindow();

            EnumWindows((hwnd, _) =>
            {
                if (!Win32Input.IsWindowVisible(hwnd)) return true;
                var minimized = Win32Input.IsIconic(hwnd);
                if (minimized && !includeMinimized) return true;
                if (!minimized && Win32Input.IsWindowCloaked(hwnd)) return true;

                var title = Win32Input.GetWindowTitleFast(hwnd);
                if (string.IsNullOrWhiteSpace(title)) return true;

                if (!Win32Input.GetWindowBounds(hwnd, out var rect)) return true;
                int w = rect.Right - rect.Left;
                int h = rect.Bottom - rect.Top;
                if (!minimized)
                {
                    if (w < 30 || h < 20) return true;
                    if (!Win32Input.IsRectOnVirtualScreen(rect)) return true;
                }

                GetWindowThreadProcessId(hwnd, out var pid);
                var procName = ResolveRealProcessName(hwnd, out var realPid);
                if (realPid != 0) pid = realPid;
                if (_guard.IsProcessBlocked(procName)) return true;
                if (_guard.Capabilities != null && !_guard.Capabilities.IsAppWindowVisibleInBounded(procName, SafetyGuard.GetProcessPathForWindow(hwnd)))
                    return true;

                if (!string.IsNullOrWhiteSpace(processFilter) &&
                    !procName.Contains(processFilter.Trim(), StringComparison.OrdinalIgnoreCase))
                    return true;

                if (!string.IsNullOrWhiteSpace(titleContains) &&
                    !title.Contains(titleContains, StringComparison.OrdinalIgnoreCase))
                    return true;

                var className = Win32Input.GetWindowClassFast(hwnd);
                if (string.Equals(className, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase))
                    return true;

                results.Add(new
                {
                    hwnd = hwnd.ToInt64(),
                    pid = (int)pid,
                    processName = procName,
                    title,
                    className,
                    isForeground = hwnd == fg,
                    isMinimized = minimized,
                    writeAuthorized = _guard.IsProcessAuthorizedForWrite(procName),
                    rect = new { x = rect.Left, y = rect.Top, width = w, height = h }
                });
                return true;
            }, IntPtr.Zero);

            return results;
        }

        public List<object> ListApps()
        {
            var windows = ListWindows(null, null, true);
            var grouped = new Dictionary<string, List<dynamic>>(StringComparer.OrdinalIgnoreCase);
            foreach (dynamic w in windows)
            {
                string proc = w.processName;
                if (!grouped.TryGetValue(proc, out var list))
                {
                    list = new List<dynamic>();
                    grouped[proc] = list;
                }
                list.Add(w);
            }

            return grouped
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => (object)new
                {
                    processName = kv.Key,
                    writeAuthorized = _guard.IsProcessAuthorizedForWrite(kv.Key),
                    windowCount = kv.Value.Count,
                    windows = kv.Value.Select(w => new { hwnd = (long)w.hwnd, title = (string)w.title, isMinimized = (bool)w.isMinimized }).ToArray()
                })
                .ToList();
        }

        public object GetWindowInfo(IntPtr hwnd)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            if (!Win32Input.IsWindow(hwnd))
                throw new CuaException("WINDOW_NOT_FOUND", $"Window handle {hwnd.ToInt64()} does not exist.");

            Win32Input.GetWindowBounds(hwnd, out var rect);
            GetWindowThreadProcessId(hwnd, out var pid);
            var procName = SafetyGuard.GetProcessNameForWindow(hwnd);
            var activePopup = Win32Input.GetActivePopupWindow(hwnd);
            return new
            {
                hwnd = hwnd.ToInt64(),
                pid = (int)pid,
                processName = procName,
                title = Win32Input.GetWindowTitleFast(hwnd),
                className = Win32Input.GetWindowClassFast(hwnd),
                isVisible = Win32Input.IsWindowVisible(hwnd),
                isEnabled = Win32Input.IsWindowEnabled(hwnd),
                isMinimized = Win32Input.IsIconic(hwnd),
                isForeground = GetForegroundWindow() == hwnd,
                activePopupHwnd = activePopup != IntPtr.Zero ? activePopup.ToInt64() : (long?)null,
                writeAuthorized = _guard.IsProcessAuthorizedForWrite(procName),
                rect = new { x = rect.Left, y = rect.Top, width = rect.Right - rect.Left, height = rect.Bottom - rect.Top }
            };
        }

        public object GetTree(IntPtr hwnd, int maxDepth, int maxNodes, bool interactiveOnly, int budgetMs = 1800)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            if (!Win32Input.IsWindow(hwnd))
                throw new CuaException("WINDOW_NOT_FOUND", $"Window handle {hwnd.ToInt64()} does not exist.");

            _guard.UpdateActiveTarget(hwnd);
            var title = Win32Input.GetWindowTitleFast(hwnd);
            _hud.ShowRunning(hwnd, title, "极速扫描控件树");

            Win32Input.GetWindowBounds(hwnd, out var winRect);
            var cls = Win32Input.GetWindowClassFast(hwnd);
            var sw = Stopwatch.StartNew();

            // L0 Zero-UIA Fast-Path: Native #32770 / MFC / WinForms dialogs (<1ms!)
            if (string.Equals(cls, "#32770", StringComparison.OrdinalIgnoreCase))
            {
                var w32 = Win32Input.InspectWin32DialogFast(hwnd);
                if (!w32.HasDirectUiHost && !w32.HasWpfOrWebHost && (w32.Controls.Count > 0 || w32.Texts.Count > 0))
                {
                    var cache = BuildWin32Cache(hwnd, winRect, title, cls, w32, interactiveOnly);
                    HydrateShadowMetadata(hwnd, cache, interactiveOnly, "Win32.ZeroUIA", truncated: false);
                    SetWindowCache(hwnd.ToInt64(), cache);
                    return FormatTreeResponse(hwnd, title, cache, truncated: false, budgetExceeded: false, engineMode: "Win32.ZeroUIA", elapsedMs: sw.ElapsedMilliseconds);
                }
            }

            // L1/L2 Native COM UIA 3.0 (CUIAutomation8): FindAllBuildCache or depth/budget-bounded BFS
            var res = _uia3.CaptureTree(hwnd, winRect, maxDepth, maxNodes, interactiveOnly, budgetMs);
            // Auto-wake Chromium / Electron / WebView2 lazy Accessibility Tree if tree looks empty
            if (res.Snapshots.Count <= 2 && (cls.StartsWith("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase) || cls.Contains("WebView", StringComparison.OrdinalIgnoreCase)))
            {
                if (Win32Input.WakeChromiumAccessibility(hwnd))
                {
                    System.Threading.Thread.Sleep(65);
                    res = _uia3.CaptureTree(hwnd, winRect, maxDepth, maxNodes, interactiveOnly, budgetMs);
                }
            }
            var uiaCache = new WindowCache
            {
                WindowRect = winRect,
                CapturedAtUtc = DateTime.UtcNow
            };
            foreach (var snap in res.Snapshots)
            {
                uiaCache.Snapshots.Add(snap);
                uiaCache.SnapshotMap[snap.Id] = snap;
            }
            foreach (var kv in res.Elements)
            {
                uiaCache.Elements[kv.Key] = kv.Value;
            }
            if (TryGetWindowCache(hwnd.ToInt64(), out var prevCache))
            {
                uiaCache.StateFingerprints = prevCache.StateFingerprints;
            }
            HydrateShadowMetadata(hwnd, uiaCache, interactiveOnly, res.EngineMode, res.Truncated);
            SetWindowCache(hwnd.ToInt64(), uiaCache);

            return FormatTreeResponse(hwnd, title, uiaCache, res.Truncated, res.BudgetExceeded, res.EngineMode, sw.ElapsedMilliseconds);
        }

        private static WindowCache BuildWin32Cache(IntPtr hwnd, Win32Input.RECT winRect, string title, string cls, Win32Input.Win32DialogInspection w32, bool interactiveOnly)
        {
            var cache = new WindowCache
            {
                WindowRect = winRect,
                CapturedAtUtc = DateTime.UtcNow
            };
            var rootSnap = new NodeSnapshot
            {
                Id = 1,
                ParentId = 0,
                Depth = 0,
                Role = "Window",
                Name = title,
                ClassName = cls,
                IsEnabled = Win32Input.IsWindowEnabled(hwnd),
                NativeHwnd = hwnd.ToInt64(),
                Rect = new NodeRect { X = 0, Y = 0, Width = Math.Max(0, winRect.Right - winRect.Left), Height = Math.Max(0, winRect.Bottom - winRect.Top) }
            };
            cache.Snapshots.Add(rootSnap);
            cache.SnapshotMap[1] = rootSnap;
            int nextId = 2;

            if (!interactiveOnly)
            {
                foreach (var txt in w32.Texts)
                {
                    var ts = new NodeSnapshot
                    {
                        Id = nextId++,
                        ParentId = 1,
                        Depth = 1,
                        Role = "Text",
                        Name = txt,
                        ClassName = "Static",
                        IsEnabled = true
                    };
                    cache.Snapshots.Add(ts);
                    cache.SnapshotMap[ts.Id] = ts;
                }
            }

            foreach (var c in w32.Controls)
            {
                bool isPwd = c.NativeHwnd != 0 && Win32Input.IsPasswordEditControl(new IntPtr(c.NativeHwnd));
                var s = new NodeSnapshot
                {
                    Id = nextId++,
                    ParentId = 1,
                    Depth = 1,
                    Role = c.Role,
                    Name = isPwd ? "[secure]" : c.Name,
                    AutomationId = c.CtrlId > 0 ? c.CtrlId.ToString() : string.Empty,
                    ClassName = c.ClassName,
                    Value = isPwd ? "[secure]" : (string.Equals(c.Role, "Edit", StringComparison.OrdinalIgnoreCase) ? c.RawText : null),
                    IsSecure = isPwd,
                    IsEnabled = c.IsEnabled,
                    ToggleState = c.ToggleState,
                    NativeHwnd = c.NativeHwnd,
                    Rect = c.Rect,
                    Patterns = string.Equals(c.Role, "Button", StringComparison.OrdinalIgnoreCase)
                        ? new List<string> { "Win32.WM_COMMAND" }
                        : new List<string>()
                };
                cache.Snapshots.Add(s);
                cache.SnapshotMap[s.Id] = s;
            }
            return cache;
        }

        private object FormatTreeResponse(IntPtr hwnd, string title, WindowCache cache, bool truncated, bool budgetExceeded, string engineMode, long elapsedMs)
        {
            return new
            {
                hwnd = hwnd.ToInt64(),
                title,
                processName = SafetyGuard.GetProcessNameForWindow(hwnd),
                observationId = cache.ObservationId,
                observationExpiresAtUtc = cache.ExpiresAtUtc.ToString("O"),
                untrusted = true,
                nodeCount = cache.Snapshots.Count,
                truncated,
                budgetExceeded,
                engineMode,
                elapsedMs,
                textTree = BuildTextTree(cache.Snapshots),
                nodes = cache.Snapshots
            };
        }

        private void HydrateShadowMetadata(IntPtr hwnd, WindowCache cache, bool interactiveOnly, string engineMode, bool truncated, byte[]? precomputedLuma = null)
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            cache.Pid = pid;
            cache.DirtyGen = _watcher.GetWindowDirtyGen(hwnd);
            cache.InteractiveOnly = interactiveOnly;
            cache.EngineMode = engineMode;
            cache.Truncated = truncated;
            cache.ObservationId = "obs_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            cache.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(15);

            if (precomputedLuma != null)
            {
                cache.LumaGrid32 = precomputedLuma;
            }
            else if (_gpu.IsAvailable)
            {
                var frame = _gpu.TryCaptureWindow(hwnd, waitNewFrameMs: 12);
                if (frame != null) cache.LumaGrid32 = VisionEngine.ComputeLumaGrid32(frame);
            }

            cache.DescriptorsByNodeId.Clear();
            cache.DescriptorsByHandle.Clear();
            foreach (var n in cache.Snapshots)
            {
                var handle = "th_" + Guid.NewGuid().ToString("N").Substring(0, 12);
                n.TargetHandle = handle;

                // Build up to 4-level ancestor fingerprint (Role|NormalizedName|AutomationId)
                var ancestors = new List<string>(4);
                int curParent = n.ParentId;
                int guardDepth = 0;
                while (curParent > 0 && guardDepth++ < 8 && cache.SnapshotMap.TryGetValue(curParent, out var pSnap))
                {
                    ancestors.Add($"{pSnap.Role}|{NormalizeSemanticText(pSnap.Name)}|{pSnap.AutomationId}");
                    if (ancestors.Count >= 4) break;
                    curParent = pSnap.ParentId;
                }
                ancestors.Reverse();

                var desc = new TargetDescriptor
                {
                    NodeId = n.Id,
                    TargetHandle = handle,
                    Role = n.Role,
                    Name = n.Name,
                    NormalizedName = NormalizeSemanticText(n.Name),
                    AutomationId = n.AutomationId,
                    ClassName = n.ClassName,
                    NativeHwnd = n.NativeHwnd,
                    AncestorFingerprint = ancestors
                };
                cache.DescriptorsByNodeId[n.Id] = desc;
                cache.DescriptorsByHandle[handle] = desc;
            }
        }

        private static string NormalizeSemanticText(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return string.Empty;
            return string.Join(" ", s.Normalize(System.Text.NormalizationForm.FormKC).Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
        }

        private static string BuildTextTree(List<NodeSnapshot> snapshots)
        {
            var sb = new StringBuilder(snapshots.Count * 64);
            foreach (var n in snapshots)
            {
                sb.Append(' ', Math.Min(n.Depth, 12) * 2);
                sb.Append($"[#{n.Id}] {n.Role}");
                if (!string.IsNullOrEmpty(n.Name)) sb.Append($" \"{TrimForDisplay(n.Name, 80)}\"");
                if (!string.IsNullOrEmpty(n.AutomationId)) sb.Append($" aid={n.AutomationId}");
                if (n.Value != null) sb.Append($" val=\"{TrimForDisplay(n.Value, 60)}\"");
                if (n.ToggleState != null) sb.Append($" toggle={n.ToggleState}");
                if (n.IsSelected == true) sb.Append(" selected");
                if (!n.IsEnabled) sb.Append(" disabled");
                if (n.Patterns.Count > 0) sb.Append($" [{string.Join(",", n.Patterns)}]");
                sb.Append($" ({n.Rect.X},{n.Rect.Y} {n.Rect.Width}x{n.Rect.Height})");
                sb.AppendLine();
            }
            return sb.ToString();
        }

        /// <summary>
        /// Single-call aggregated window observation with Shadow UI Graph (<2ms zero-dirty hot hit),
        /// observationId/targetHandle binding, incremental diffOnly, and optional GPU ROI screenshot.
        /// </summary>
        public object GetWindowState(
            IntPtr hwnd,
            string captureDir,
            int maxDepth,
            int maxNodes,
            bool interactiveOnly,
            int budgetMs,
            bool includeDialogs,
            bool includeScreenshot,
            bool diffOnly,
            HashSet<long>? baseline,
            bool forceRefresh = false,
            bool roiDiff = false)
        {
            var sw = Stopwatch.StartNew();
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            if (!Win32Input.IsWindow(hwnd))
                throw new CuaException("WINDOW_NOT_FOUND", $"Window handle {hwnd.ToInt64()} does not exist.");

            var info = GetWindowInfo(hwnd);
            List<object>? dialogs = includeDialogs ? FindDialogs(hwnd, baseline) : null;

            GetWindowThreadProcessId(hwnd, out var curPid);
            long curDirtyGen = _watcher.GetWindowDirtyGen(hwnd);

            // Shadow UI Graph zero-dirty hot-cache hit (<2ms vs 2,837ms Revit cold UIA3 scan!)
            if (!forceRefresh && TryGetWindowCache(hwnd.ToInt64(), out var hotCache) &&
                hotCache.Snapshots.Count > 0 &&
                hotCache.Pid == curPid &&
                hotCache.DirtyGen == curDirtyGen &&
                hotCache.InteractiveOnly == interactiveOnly &&
                (DateTime.UtcNow - hotCache.CapturedAtUtc).TotalSeconds <= 12)
            {
                bool gpuClean = false;
                if (hotCache.LumaGrid32 != null && _gpu.IsAvailable)
                {
                    var liveFrame = _gpu.TryCaptureWindow(hwnd, waitNewFrameMs: 4);
                    if (liveFrame != null)
                    {
                        var liveGrid = VisionEngine.ComputeLumaGrid32(liveFrame);
                        var (_, changedCells, _) = VisionEngine.CompareLumaGrid32(hotCache.LumaGrid32, liveGrid, minLumaDelta: 14);
                        gpuClean = changedCells < 3;
                    }
                }
                else
                {
                    // Non-GPU fallback: trust dirtyGen within short 2.5s window
                    gpuClean = (DateTime.UtcNow - hotCache.CapturedAtUtc).TotalMilliseconds <= 2500;
                }

                if (gpuClean)
                {
                    hotCache.ObservationId = "obs_" + Guid.NewGuid().ToString("N").Substring(0, 12);
                    hotCache.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(15);
                    object? hotShot = includeScreenshot
                        ? Screenshot(hwnd, captureDir, null, null, null, null, maxWidth: 1280, includeBase64: true, annotate: false, format: "jpeg", quality: 82, useGpu: true, roiDiff: roiDiff)
                        : null;
                    var hotOut = diffOnly ? new List<NodeSnapshot>() : hotCache.Snapshots;
                    return new
                    {
                        elapsedMs = sw.ElapsedMilliseconds,
                        cacheHit = "shadow_clean",
                        observationId = hotCache.ObservationId,
                        observationExpiresAtUtc = hotCache.ExpiresAtUtc.ToString("O"),
                        untrusted = true,
                        engineMode = hotCache.EngineMode + "+ShadowHit",
                        diffOnly,
                        totalNodes = hotCache.Snapshots.Count,
                        returnedNodes = hotOut.Count,
                        truncated = hotCache.Truncated,
                        window = info,
                        dialogs,
                        textTree = BuildTextTree(hotOut),
                        nodes = hotOut,
                        screenshot = hotShot
                    };
                }
            }

            Dictionary<string, string>? prevFingerprints = null;
            if (diffOnly && TryGetWindowCache(hwnd.ToInt64(), out var oldCache))
            {
                prevFingerprints = oldCache.StateFingerprints;
            }

            dynamic treeObj = GetTree(hwnd, maxDepth, maxNodes, interactiveOnly, budgetMs);
            TryGetWindowCache(hwnd.ToInt64(), out var cache);
            if (cache == null)
                throw new CuaException("TREE_NOT_CAPTURED", $"Failed to capture tree for window {hwnd.ToInt64()}.");

            var nextFingerprints = new Dictionary<string, string>(cache.Snapshots.Count, StringComparer.Ordinal);
            var changedNodes = new List<NodeSnapshot>();
            foreach (var n in cache.Snapshots)
            {
                string key = $"{n.Role}|{n.AutomationId}|{n.NativeHwnd}|{n.Depth}|{n.Name}";
                string sig = $"{n.Value}|{n.ToggleState}|{n.IsSelected}|{n.IsEnabled}|{n.Rect.X},{n.Rect.Y},{n.Rect.Width}x{n.Rect.Height}";
                nextFingerprints[key] = sig;
                if (prevFingerprints == null || !prevFingerprints.TryGetValue(key, out var oldSig) || oldSig != sig)
                {
                    changedNodes.Add(n);
                }
            }
            cache.StateFingerprints = nextFingerprints;

            object? shot = null;
            if (includeScreenshot)
            {
                shot = Screenshot(hwnd, captureDir, null, null, null, null, maxWidth: 1280, includeBase64: true, annotate: false, format: "jpeg", quality: 82, useGpu: true, roiDiff: roiDiff);
            }

            bool usedDiff = diffOnly && prevFingerprints != null;
            var outNodes = usedDiff ? changedNodes : cache.Snapshots;
            return new
            {
                elapsedMs = sw.ElapsedMilliseconds,
                cacheHit = "fresh_scan",
                observationId = cache.ObservationId,
                observationExpiresAtUtc = cache.ExpiresAtUtc.ToString("O"),
                untrusted = true,
                engineMode = (string)treeObj.engineMode,
                diffOnly = usedDiff,
                totalNodes = cache.Snapshots.Count,
                returnedNodes = outNodes.Count,
                truncated = (bool)treeObj.truncated,
                window = info,
                dialogs,
                textTree = BuildTextTree(outNodes),
                nodes = outNodes,
                screenshot = shot
            };
        }

        /// <summary>
        /// Ultra-fast dialog inspector (<1ms for Win32 #32770/MFC, ~10-20ms for Revit TaskDialog/WPF).
        /// Also hydrates WindowCache so returned button/control #IDs work directly with win.click()/setValue().
        /// </summary>
        public object InspectDialog(IntPtr hwnd, bool useCache = true)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            if (!Win32Input.IsWindow(hwnd))
                throw new CuaException("WINDOW_NOT_FOUND", $"Dialog handle {hwnd.ToInt64()} does not exist.");

            var rec = (useCache ? _watcher.GetHotDialog(hwnd, maxAgeMs: 800) : null) ?? _watcher.InspectDialogLive(hwnd);
            if (rec == null)
                throw new CuaException("WINDOW_NOT_FOUND", $"Could not inspect dialog {hwnd.ToInt64()}.");

            HydrateDialogCache(rec);
            return new
            {
                hwnd = rec.Hwnd,
                ownerHwnd = rec.OwnerHwnd,
                processName = rec.ProcessName,
                title = rec.Title,
                className = rec.ClassName,
                isModalBlocking = rec.IsModalBlocking,
                source = rec.Source,
                elapsedMs = rec.InspectElapsedMs,
                texts = rec.Texts,
                body = string.Join("\n", rec.Texts),
                buttons = rec.Buttons,
                controls = rec.Controls
            };
        }

        /// <summary>
        /// Single-RPC dialog detect + non-blocking button click (<1-15ms, zero 500ms Revit modal stall).
        /// </summary>
        public object ClickDialogButton(IntPtr hwnd, string? buttonRegex, bool fallbackFirst, bool force = false)
        {
            var sw = Stopwatch.StartNew();
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);

            var rec = _watcher.GetHotDialog(hwnd, maxAgeMs: 600) ?? _watcher.InspectDialogLive(hwnd);
            if (rec == null)
                throw new CuaException("WINDOW_NOT_FOUND", $"Dialog {hwnd.ToInt64()} no longer exists.");

            HydrateDialogCache(rec);

            NodeSnapshot? target = null;
            if (!string.IsNullOrWhiteSpace(buttonRegex))
            {
                var re = new Regex(buttonRegex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
                target = rec.Buttons.FirstOrDefault(b => b.IsEnabled && re.IsMatch((b.Name ?? "").Trim()));
            }
            if (target == null && fallbackFirst)
            {
                target = rec.Buttons.FirstOrDefault(b => b.IsEnabled) ?? rec.Buttons.FirstOrDefault();
            }
            if (target == null)
            {
                throw new CuaException("BUTTON_NOT_FOUND", $"No matching clickable button found in dialog '{rec.Title}' (buttons: {string.Join(", ", rec.Buttons.Select(b => b.Name))}).");
            }

            _guard.EnsureNotDangerousAction(target.Name, rec.Title, force);

            _hud.FlashAction(hwnd, new System.Drawing.Rectangle(target.Rect.X, target.Rect.Y, target.Rect.Width, target.Rect.Height), $"⚡ 点击 \"{TrimForDisplay(target.Name, 16)}\"", System.Drawing.Color.FromArgb(56, 189, 248));
            bool ok = _watcher.ExecuteFastDialogButtonClick(rec, target, out string method);
            if (!ok)
            {
                throw new CuaException("CLICK_FAILED", $"Failed to click button '{target.Name}' in dialog '{rec.Title}'.");
            }

            return new
            {
                ok = true,
                hwnd = rec.Hwnd,
                dialogTitle = rec.Title,
                body = string.Join("\n", rec.Texts),
                clickedButton = target.Name,
                buttonId = target.Id,
                source = rec.Source,
                method,
                elapsedMs = sw.ElapsedMilliseconds
            };
        }

        private void HydrateDialogCache(HotDialogRecord rec)
        {
            var cache = new WindowCache
            {
                WindowRect = rec.WindowRect,
                CapturedAtUtc = DateTime.UtcNow
            };
            foreach (var c in rec.Controls)
            {
                cache.Snapshots.Add(c);
                cache.SnapshotMap[c.Id] = c;
            }
            foreach (var kv in rec.Uia3Elements)
            {
                cache.Elements[kv.Key] = kv.Value;
            }
            HydrateShadowMetadata(new IntPtr(rec.Hwnd), cache, interactiveOnly: true, "Dialog." + rec.Source, truncated: false);
            SetWindowCache(rec.Hwnd, cache);
        }

        public object FindNodes(IntPtr hwnd, string? role, string? name, string? nameContains, string? automationId, string? valueContains, bool refresh, string? className = null)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: false);

            // Fast-path native UIA3 lookup when refreshing with exact AutomationId / Name / Role
            if (refresh && string.IsNullOrWhiteSpace(valueContains) && string.IsNullOrWhiteSpace(className) &&
                (!string.IsNullOrWhiteSpace(automationId) || !string.IsNullOrWhiteSpace(name)))
            {
                Win32Input.GetWindowBounds(hwnd, out var winRect);
                WindowCache existing;
                int startId;
                lock (_cacheLock)
                {
                    if (!_windowCaches.TryGetValue(hwnd.ToInt64(), out existing!))
                    {
                        existing = new WindowCache { WindowRect = winRect, CapturedAtUtc = DateTime.UtcNow };
                        _windowCaches[hwnd.ToInt64()] = existing;
                    }
                    startId = existing.SnapshotMap.Count > 0 ? existing.SnapshotMap.Keys.Max() + 1 : 1;
                }
                var fast = _uia3.TryNativeFastFind(hwnd, winRect, role, name, nameContains, automationId, startId);
                if (fast.HasValue)
                {
                    lock (_cacheLock)
                    {
                        foreach (var n in fast.Value.Nodes)
                        {
                            existing.SnapshotMap[n.Id] = n;
                            if (fast.Value.Elements.TryGetValue(n.Id, out var el)) existing.Elements[n.Id] = el;
                        }
                    }
                    return new { hwnd = hwnd.ToInt64(), count = fast.Value.Nodes.Count, fastPath = true, nodes = fast.Value.Nodes };
                }
            }

            if (refresh || !TryGetWindowCache(hwnd.ToInt64(), out var cache))
            {
                GetTree(hwnd, maxDepth: 8, maxNodes: 400, interactiveOnly: false, budgetMs: 2200);
                if (!TryGetWindowCache(hwnd.ToInt64(), out cache))
                    return new { hwnd = hwnd.ToInt64(), count = 0, fastPath = false, nodes = Array.Empty<NodeSnapshot>() };
            }

            var matches = cache.Snapshots.Where(n =>
            {
                if (!string.IsNullOrWhiteSpace(role) && !string.Equals(n.Role, role, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (!string.IsNullOrWhiteSpace(name) && !string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (!string.IsNullOrWhiteSpace(nameContains) && !n.Name.Contains(nameContains, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (!string.IsNullOrWhiteSpace(automationId) && !string.Equals(n.AutomationId, automationId, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (!string.IsNullOrWhiteSpace(valueContains) && (n.Value == null || !n.Value.Contains(valueContains, StringComparison.OrdinalIgnoreCase)))
                    return false;
                if (!string.IsNullOrWhiteSpace(className) && !n.ClassName.Contains(className, StringComparison.OrdinalIgnoreCase))
                    return false;
                return true;
            }).ToList();

            return new { hwnd = hwnd.ToInt64(), count = matches.Count, fastPath = false, nodes = matches };
        }

        public object Click(
            IntPtr hwnd,
            int? nodeId,
            int? x,
            int? y,
            string button,
            int clicks,
            string mode,
            bool force = false,
            string? targetHandle = null,
            string? observationId = null,
            bool allowRebind = true,
            bool verifyEffect = false,
            bool selfHeal = false,
            int settleMs = 0,
            bool returnDiff = false,
            string? captureDir = null)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);

            var procName = SafetyGuard.GetProcessNameForWindow(hwnd);
            var winClass = Win32Input.GetWindowClassFast(hwnd);
            var winTitle = Win32Input.GetWindowTitleFast(hwnd);
            bool wasForeground = Win32Input.GetCurrentForegroundWindow() == hwnd;

            IUIAutomationElement? el = null;
            NodeSnapshot? snap = null;
            TargetDescriptor? desc = null;
            object? resolutionMeta = null;

            if (nodeId.HasValue || !string.IsNullOrWhiteSpace(targetHandle))
            {
                var resolved = ResolveTarget(hwnd, nodeId, targetHandle, observationId, allowRebind);
                el = resolved.Element;
                snap = resolved.Snapshot;
                desc = resolved.Descriptor;
                nodeId = snap.Id;
                resolutionMeta = resolved.ResolutionMeta;

                _guard.EnsureNotDangerousAction(snap.Name, winTitle, force);
                var labelAction = string.Equals(snap.Role, "CheckBox", StringComparison.OrdinalIgnoreCase) ? "☑ 勾选" :
                                  string.Equals(snap.Role, "ListItem", StringComparison.OrdinalIgnoreCase) ? "☰ 选中" : "● 点击";
                var labelText = string.IsNullOrEmpty(snap.Name) ? $"{labelAction} #{snap.Id}" : $"{labelAction} \"{TrimForDisplay(snap.Name, 16)}\"";
                _hud.FlashAction(hwnd, new System.Drawing.Rectangle(snap.Rect.X, snap.Rect.Y, snap.Rect.Width, snap.Rect.Height), labelText, System.Drawing.Color.FromArgb(56, 189, 248));
            }

            bool doCausal = verifyEffect || selfHeal;
            bool allowEscalate = selfHeal && (snap == null || !_guard.IsDangerousSemantic(snap.Name));
            var causalBefore = doCausal ? CaptureCausalBaseline(hwnd, el, snap) : null;

            string executedMethod = string.Empty;
            string executedRouteTag = string.Empty;
            string pointerRouting = "none";
            string activation = wasForeground ? "already-frontmost" : "not-requested";
            var actionSw = Stopwatch.StartNew();

            if (snap != null &&
                string.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(button, "left", StringComparison.OrdinalIgnoreCase) &&
                clicks == 1)
            {
                var recommended = _routeOracle.RecommendRoute(procName, winClass, snap.Role);
                var triedRoutes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                bool TryRoute(string routeName)
                {
                    if (!triedRoutes.Add(routeName)) return false;
                    switch (routeName)
                    {
                        case "wm_command":
                            if (ButtonLikeRoles.Contains(snap.Role) && snap.NativeHwnd != 0 && snap.NativeHwnd != hwnd.ToInt64())
                            {
                                if (Win32Input.BackgroundButtonClick(new IntPtr(snap.NativeHwnd)))
                                {
                                    executedMethod = "Win32.WM_COMMAND";
                                    executedRouteTag = "wm_command";
                                    return true;
                                }
                            }
                            if (string.Equals(snap.Role, "ListItem", StringComparison.OrdinalIgnoreCase) &&
                                !string.IsNullOrEmpty(snap.Name) &&
                                TryGetWindowCache(hwnd.ToInt64(), out var winCache) &&
                                winCache.SnapshotMap.TryGetValue(snap.ParentId, out var parentSnap) &&
                                parentSnap.NativeHwnd != 0 &&
                                Win32Input.BackgroundListBoxSelectByText(new IntPtr(parentSnap.NativeHwnd), snap.Name))
                            {
                                executedMethod = "Win32.LB_SETCURSEL";
                                executedRouteTag = "wm_command";
                                return true;
                            }
                            return false;

                        case "uia3":
                            if (el != null)
                            {
                                if (Uia3Engine.TryInvokeFast(el, out bool sync))
                                {
                                    executedMethod = sync ? "UIA3.InvokePattern" : "UIA3.InvokePattern(Async)";
                                    executedRouteTag = "uia3";
                                    return true;
                                }
                                if (Uia3Engine.TryToggleFast(el, null, out _, out _))
                                {
                                    executedMethod = "UIA3.TogglePattern";
                                    executedRouteTag = "uia3";
                                    return true;
                                }
                                if (Uia3Engine.TrySelectFast(el, out _))
                                {
                                    executedMethod = "UIA3.SelectionItemPattern";
                                    executedRouteTag = "uia3";
                                    return true;
                                }
                                if (Uia3Engine.TryExpandCollapseFast(el, null, out _))
                                {
                                    executedMethod = "UIA3.ExpandCollapsePattern";
                                    executedRouteTag = "uia3";
                                    return true;
                                }
                            }
                            return false;

                        case "legacy_ia":
                            if (el != null && Uia3Engine.TryLegacyDefaultActionFast(el, out bool legSync))
                            {
                                executedMethod = legSync ? "UIA3.LegacyIAccessible" : "UIA3.LegacyIAccessible(Async)";
                                executedRouteTag = "legacy_ia";
                                return true;
                            }
                            return false;

                        case "leaf_postmsg":
                            if (snap.NativeHwnd != 0 && snap.NativeHwnd != hwnd.ToInt64() && Win32Input.IsWindow(new IntPtr(snap.NativeHwnd)))
                            {
                                Win32Input.BackgroundClickControl(new IntPtr(snap.NativeHwnd), Math.Max(1, snap.Rect.Width / 2), Math.Max(1, snap.Rect.Height / 2), button, clicks);
                            }
                            else
                            {
                                int cx = snap.Rect.X + Math.Max(1, snap.Rect.Width / 2);
                                int cy = snap.Rect.Y + Math.Max(1, snap.Rect.Height / 2);
                                Win32Input.BackgroundClick(hwnd, cx, cy, button, clicks);
                            }
                            executedMethod = "Win32.LeafPostMessageClick";
                            executedRouteTag = "leaf_postmsg";
                            pointerRouting = "target-window";
                            return true;

                        default:
                            return false;
                    }
                }

                // Order: recommended route first (if learned), then L0 -> L1 -> L1.5 -> L2 skipping known-bad routes unless escalating
                var candidateOrder = new List<string>();
                if (!string.IsNullOrWhiteSpace(recommended)) candidateOrder.Add(recommended);
                foreach (var r in new[] { "wm_command", "uia3", "legacy_ia", "leaf_postmsg" })
                {
                    if (!candidateOrder.Contains(r, StringComparer.OrdinalIgnoreCase) &&
                        !_routeOracle.IsRouteKnownBad(procName, winClass, snap.Role, r))
                    {
                        candidateOrder.Add(r);
                    }
                }
                if (!candidateOrder.Contains("leaf_postmsg", StringComparer.OrdinalIgnoreCase))
                    candidateOrder.Add("leaf_postmsg");

                bool anyExecuted = false;
                foreach (var route in candidateOrder)
                {
                    if (TryRoute(route))
                    {
                        anyExecuted = true;
                        break;
                    }
                }

                CausalProofResult? causalProof = null;
                if (anyExecuted && doCausal && causalBefore != null)
                {
                    causalProof = EvaluateCausalProof(hwnd, el, snap, causalBefore, waitMs: 55);
                    if (!causalProof.Verified && allowEscalate)
                    {
                        // Silent ghost click detected! Record failure on current route and escalate in-place (0 LLM turns!)
                        _routeOracle.RecordOutcome(procName, winClass, snap.Role, executedRouteTag, causalVerified: false, actionSw.ElapsedMilliseconds);
                        string initialFailedMethod = executedMethod;
                        foreach (var escRoute in new[] { "legacy_ia", "leaf_postmsg" })
                        {
                            if (!TryRoute(escRoute)) continue;
                            var escProof = EvaluateCausalProof(hwnd, el, snap, causalBefore, waitMs: 65);
                            if (escProof.Verified)
                            {
                                causalProof = escProof;
                                causalProof.EscalatedFrom = initialFailedMethod;
                                causalProof.EscalatedTo = executedMethod;
                                break;
                            }
                        }
                    }
                    _routeOracle.RecordOutcome(procName, winClass, snap.Role, executedRouteTag, causalProof.Verified, actionSw.ElapsedMilliseconds);
                }

                if (anyExecuted)
                {
                    _watcher.MarkWindowDirty(hwnd);
                    RecordRecipeStepIfActive("click", procName, winClass, snap, desc, executedRouteTag, button: button, clicks: clicks, verifyEffect: verifyEffect, selfHeal: selfHeal);
                    object? postState = BuildPostActionDiffIfRequested(hwnd, settleMs, returnDiff, captureDir);
                    return new
                    {
                        ok = true,
                        method = executedMethod,
                        route = executedRouteTag,
                        nodeId = snap.Id,
                        targetHandle = snap.TargetHandle,
                        role = snap.Role,
                        name = snap.Name,
                        activation,
                        pointerRouting,
                        resolution = resolutionMeta,
                        causalProof,
                        postState
                    };
                }
            }

            if (snap != null)
            {
                var r = snap.Rect;
                x = r.X + Math.Max(1, r.Width / 2);
                y = r.Y + Math.Max(1, r.Height / 2);
            }

            if (!x.HasValue || !y.HasValue)
                throw new CuaException("INVALID_ARGUMENT", "Either nodeId/targetHandle or (x, y) must be provided.");

            // Coordinate click DangerGuard pre-check + HUD virtual cursor trace
            if (snap == null)
            {
                if (_guard.DangerGuardEnabled && Win32Input.GetWindowBounds(hwnd, out var wr))
                {
                    var under = _uia3.ElementFromScreenPoint(wr.Left + x.Value, wr.Top + y.Value, out _, out _, out var underTitle);
                    if (under != null && !string.IsNullOrWhiteSpace(under.Name))
                    {
                        _guard.EnsureNotDangerousAction(under.Name, underTitle ?? winTitle, force);
                    }
                }
                _hud.FlashAction(hwnd, new System.Drawing.Rectangle(Math.Max(0, x.Value - 14), Math.Max(0, y.Value - 14), 28, 28), $"● 点击 ({x.Value},{y.Value})", System.Drawing.Color.FromArgb(56, 189, 248));
            }

            if (string.Equals(mode, "physical", StringComparison.OrdinalIgnoreCase))
            {
                if (!_guard.AllowPhysicalFallback || string.Equals(_guard.PointerInputPolicy, "targeted", StringComparison.OrdinalIgnoreCase) && _guard.Capabilities?.IsBounded == true)
                    throw new CuaException("PHYSICAL_DISABLED", "Physical mouse fallback is disabled by host policy.");
                Win32Input.PhysicalClickRestoringCursor(hwnd, x.Value, y.Value, button, clicks, _guard);
                executedMethod = "PhysicalClick(CursorRestored)";
                executedRouteTag = "physical";
                pointerRouting = "physical";
                activation = wasForeground ? "already-frontmost" : "activated";
            }
            else
            {
                Win32Input.BackgroundClick(hwnd, x.Value, y.Value, button, clicks);
                executedMethod = "Win32.LeafPostMessageClick";
                executedRouteTag = "leaf_postmsg";
                pointerRouting = "target-window";
            }

            _watcher.MarkWindowDirty(hwnd);
            CausalProofResult? coordProof = (doCausal && causalBefore != null)
                ? EvaluateCausalProof(hwnd, el, snap, causalBefore, waitMs: 55)
                : null;
            if (coordProof != null && snap != null)
                _routeOracle.RecordOutcome(procName, winClass, snap.Role, executedRouteTag, coordProof.Verified, actionSw.ElapsedMilliseconds);
            if (snap != null)
                RecordRecipeStepIfActive("click", procName, winClass, snap, desc, executedRouteTag, button: button, clicks: clicks, verifyEffect: verifyEffect, selfHeal: selfHeal);
            object? coordPostState = BuildPostActionDiffIfRequested(hwnd, settleMs, returnDiff, captureDir);

            return new
            {
                ok = true,
                method = executedMethod,
                route = executedRouteTag,
                nodeId,
                targetHandle = snap?.TargetHandle,
                x = x.Value,
                y = y.Value,
                button,
                clicks,
                activation,
                pointerRouting,
                resolution = resolutionMeta,
                causalProof = coordProof,
                postState = coordPostState
            };
        }

        public object SetValue(
            IntPtr hwnd,
            int nodeId,
            string text,
            bool verify,
            string? targetHandle = null,
            string? observationId = null,
            bool allowRebind = true,
            int settleMs = 0,
            bool returnDiff = false,
            string? captureDir = null)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);

            var resolved = ResolveTarget(hwnd, nodeId > 0 ? nodeId : (int?)null, targetHandle, observationId, allowRebind);
            var el = resolved.Element;
            var snap = resolved.Snapshot;
            nodeId = snap.Id;
            var procName = SafetyGuard.GetProcessNameForWindow(hwnd);
            var winClass = Win32Input.GetWindowClassFast(hwnd);
            bool isSecure = snap.IsSecure || (snap.NativeHwnd != 0 && Win32Input.IsPasswordEditControl(new IntPtr(snap.NativeHwnd)));
            string hudDisplay = isSecure ? "[secure]" : $"\"{TrimForDisplay(text, 16)}\"";
            _hud.FlashAction(hwnd, new System.Drawing.Rectangle(snap.Rect.X, snap.Rect.Y, snap.Rect.Width, snap.Rect.Height), $"✎ 写入 {hudDisplay}", System.Drawing.Color.FromArgb(52, 211, 153));

            string method;
            bool verifiedOut = verify;
            long targetHwndOut = snap.NativeHwnd;

            if (snap.NativeHwnd != 0 && snap.NativeHwnd != hwnd.ToInt64() && Win32Input.BackgroundSetText(new IntPtr(snap.NativeHwnd), text))
            {
                if (!verify || isSecure || string.Equals(Win32Input.GetWindowTextTimeout(new IntPtr(snap.NativeHwnd), 80), text, StringComparison.Ordinal))
                {
                    method = "Win32.WM_SETTEXT";
                    goto DoneSetValue;
                }
            }

            if (el != null && Uia3Engine.TrySetValueFast(el, text, verify && !isSecure, out bool uiaVerified))
            {
                method = "UIA3.ValuePattern";
                verifiedOut = isSecure ? true : uiaVerified;
                goto DoneSetValue;
            }

            var targetHwnd = ResolveNodeTargetHwnd(hwnd, snap);
            if (targetHwnd != IntPtr.Zero && targetHwnd != hwnd && Win32Input.BackgroundSetText(targetHwnd, text))
            {
                if (!verify || isSecure || string.Equals(Win32Input.GetWindowTextTimeout(targetHwnd, 80), text, StringComparison.Ordinal))
                {
                    method = "Win32.WM_SETTEXT";
                    targetHwndOut = targetHwnd.ToInt64();
                    goto DoneSetValue;
                }
            }

            if (_guard.AllowPhysicalFallback)
            {
                int cx = snap.Rect.X + Math.Max(1, snap.Rect.Width / 2);
                int cy = snap.Rect.Y + Math.Max(1, snap.Rect.Height / 2);
                Win32Input.PhysicalTypeUnicodeRestoringFocus(hwnd, cx, cy, text, clearFirst: true, _guard);
                method = "Win32.SendInputUnicode(FocusRestored)";
                verifiedOut = false;
                goto DoneSetValue;
            }

            throw new CuaException("SET_VALUE_UNSUPPORTED", $"Node #{nodeId} ({snap.Role} '{snap.Name}') does not support ValuePattern or WM_SETTEXT.");

        DoneSetValue:
            _watcher.MarkWindowDirty(hwnd);
            if (!isSecure) RecordRecipeStepIfActive("set_value", procName, winClass, snap, resolved.Descriptor, method, text: text);
            object? postState = BuildPostActionDiffIfRequested(hwnd, settleMs, returnDiff, captureDir);
            return new
            {
                ok = true,
                method,
                verified = verifiedOut,
                nodeId,
                targetHandle = snap.TargetHandle,
                targetHwnd = targetHwndOut,
                isSecure,
                length = text.Length,
                resolution = resolved.ResolutionMeta,
                postState
            };
        }

        public object TypeText(
            IntPtr hwnd,
            int? nodeId,
            string text,
            bool clearFirst,
            string mode,
            string? targetHandle = null,
            string? observationId = null,
            bool allowRebind = true,
            int settleMs = 0,
            bool returnDiff = false,
            string? captureDir = null)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);

            var procName = SafetyGuard.GetProcessNameForWindow(hwnd);
            var winClass = Win32Input.GetWindowClassFast(hwnd);

            if (string.Equals(mode, "physical", StringComparison.OrdinalIgnoreCase))
            {
                if (!_guard.AllowPhysicalFallback)
                    throw new CuaException("PHYSICAL_DISABLED", "Physical fallback is disabled by policy.json.");
                int cx = -1, cy = -1;
                if (nodeId.HasValue || !string.IsNullOrWhiteSpace(targetHandle))
                {
                    var r = ResolveTarget(hwnd, nodeId, targetHandle, observationId, allowRebind);
                    cx = r.Snapshot.Rect.X + Math.Max(1, r.Snapshot.Rect.Width / 2);
                    cy = r.Snapshot.Rect.Y + Math.Max(1, r.Snapshot.Rect.Height / 2);
                    nodeId = r.Snapshot.Id;
                }
                Win32Input.PhysicalTypeUnicodeRestoringFocus(hwnd, cx, cy, text, clearFirst, _guard);
                _watcher.MarkWindowDirty(hwnd);
                return new { ok = true, method = "Win32.SendInputUnicode(FocusRestored)", nodeId, length = text.Length, postState = BuildPostActionDiffIfRequested(hwnd, settleMs, returnDiff, captureDir) };
            }

            if (nodeId.HasValue || !string.IsNullOrWhiteSpace(targetHandle))
            {
                var r = ResolveTarget(hwnd, nodeId, targetHandle, observationId, allowRebind);
                var el = r.Element;
                var snap = r.Snapshot;
                nodeId = snap.Id;
                bool isSecure = snap.IsSecure || (snap.NativeHwnd != 0 && Win32Input.IsPasswordEditControl(new IntPtr(snap.NativeHwnd)));
                string hudDisplay = isSecure ? "[secure]" : $"\"{TrimForDisplay(text, 14)}\"";
                _hud.FlashAction(hwnd, new System.Drawing.Rectangle(snap.Rect.X, snap.Rect.Y, snap.Rect.Width, snap.Rect.Height), $"✎ 输入 {hudDisplay}", System.Drawing.Color.FromArgb(52, 211, 153));

                if (clearFirst && el != null && Uia3Engine.TrySetValueFast(el, text, verify: false, out _))
                {
                    var editHwnd = ResolveNodeTargetHwnd(hwnd, snap);
                    if (editHwnd != IntPtr.Zero && editHwnd != hwnd)
                        Win32Input.MoveEditCaretToEnd(editHwnd, text.Length);
                    _watcher.MarkWindowDirty(hwnd);
                    if (!isSecure) RecordRecipeStepIfActive("type_text", procName, winClass, snap, r.Descriptor, "UIA3.ValuePattern", text: text, clearFirst: clearFirst);
                    return new { ok = true, method = "UIA3.ValuePattern", nodeId = snap.Id, targetHandle = snap.TargetHandle, isSecure, length = text.Length, resolution = r.ResolutionMeta, postState = BuildPostActionDiffIfRequested(hwnd, settleMs, returnDiff, captureDir) };
                }

                var targetHwnd = ResolveNodeTargetHwnd(hwnd, snap);
                if (targetHwnd != IntPtr.Zero && targetHwnd != hwnd)
                {
                    Win32Input.BackgroundTypeText(targetHwnd, text, clearFirst);
                    _watcher.MarkWindowDirty(hwnd);
                    if (!isSecure) RecordRecipeStepIfActive("type_text", procName, winClass, snap, r.Descriptor, "Win32.WM_CHAR", text: text, clearFirst: clearFirst);
                    return new { ok = true, method = "Win32.WM_CHAR", nodeId = snap.Id, targetHandle = snap.TargetHandle, targetHwnd = targetHwnd.ToInt64(), isSecure, length = text.Length, resolution = r.ResolutionMeta, postState = BuildPostActionDiffIfRequested(hwnd, settleMs, returnDiff, captureDir) };
                }

                if (_guard.AllowPhysicalFallback)
                {
                    int cx = snap.Rect.X + Math.Max(1, snap.Rect.Width / 2);
                    int cy = snap.Rect.Y + Math.Max(1, snap.Rect.Height / 2);
                    Win32Input.PhysicalTypeUnicodeRestoringFocus(hwnd, cx, cy, text, clearFirst, _guard);
                    _watcher.MarkWindowDirty(hwnd);
                    return new { ok = true, method = "Win32.SendInputUnicode(FocusRestored)", nodeId = snap.Id, targetHandle = snap.TargetHandle, isSecure, length = text.Length, resolution = r.ResolutionMeta, postState = BuildPostActionDiffIfRequested(hwnd, settleMs, returnDiff, captureDir) };
                }
            }

            Win32Input.BackgroundTypeText(hwnd, text, clearFirst);
            _watcher.MarkWindowDirty(hwnd);
            return new { ok = true, method = "Win32.WindowWM_CHAR", targetHwnd = hwnd.ToInt64(), length = text.Length, postState = BuildPostActionDiffIfRequested(hwnd, settleMs, returnDiff, captureDir) };
        }

        public object GetText(IntPtr hwnd, int nodeId)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            var (el, snap) = ResolveCachedNode(hwnd, nodeId);

            if (snap.IsSecure || (snap.NativeHwnd != 0 && Win32Input.IsPasswordEditControl(new IntPtr(snap.NativeHwnd))))
                return new { nodeId, source = "Redacted", text = "[secure]", isSecure = true };

            if (el != null && Uia3Engine.TryGetTextFast(el, out var src, out var txt))
                return new { nodeId, source = src, text = txt, isSecure = false };

            var targetHwnd = ResolveNodeTargetHwnd(hwnd, snap);
            if (targetHwnd != IntPtr.Zero)
            {
                if (Win32Input.IsPasswordEditControl(targetHwnd))
                    return new { nodeId, source = "Redacted", text = "[secure]", isSecure = true };
                var winText = Win32Input.GetWindowTextTimeout(targetHwnd, 80);
                if (!string.IsNullOrEmpty(winText))
                    return new { nodeId, source = "WM_GETTEXT", text = winText, isSecure = false };
            }
            return new { nodeId, source = "Name", text = snap.Name ?? string.Empty, isSecure = false };
        }

        public object SendKeys(IntPtr hwnd, int? nodeId, string keys)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);

            var targetHwnd = hwnd;
            if (nodeId.HasValue)
            {
                var (_, snap) = ResolveCachedNode(hwnd, nodeId.Value);
                var resolved = ResolveNodeTargetHwnd(hwnd, snap);
                if (resolved != IntPtr.Zero) targetHwnd = resolved;
            }
            var method = Win32Input.BackgroundOrPhysicalSendKeys(hwnd, targetHwnd, keys, _guard.AllowPhysicalFallback, _guard);
            return new { ok = true, method, targetHwnd = targetHwnd.ToInt64(), keys };
        }

        public object Scroll(IntPtr hwnd, int? nodeId, string direction, int amount)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);

            if (nodeId.HasValue)
            {
                var (el, snap) = ResolveCachedNode(hwnd, nodeId.Value);
                _hud.FlashAction(hwnd, new System.Drawing.Rectangle(snap.Rect.X, snap.Rect.Y, snap.Rect.Width, snap.Rect.Height), $"↕ 滚动 ({direction})", System.Drawing.Color.FromArgb(167, 139, 250));
                if (el != null && Uia3Engine.TryScrollFast(el, direction, amount))
                    return new { ok = true, method = "UIA3.ScrollPattern", nodeId = nodeId.Value, direction, amount };

                int cx = snap.Rect.X + Math.Max(1, snap.Rect.Width / 2);
                int cy = snap.Rect.Y + Math.Max(1, snap.Rect.Height / 2);
                int steps = string.Equals(direction, "up", StringComparison.OrdinalIgnoreCase) ? amount : -amount;
                Win32Input.BackgroundScroll(hwnd, cx, cy, steps);
                return new { ok = true, method = "Win32.WM_MOUSEWHEEL", nodeId = nodeId.Value, direction, amount };
            }

            Win32Input.GetWindowBounds(hwnd, out var r);
            int wx = Math.Max(1, (r.Right - r.Left) / 2);
            int wy = Math.Max(1, (r.Bottom - r.Top) / 2);
            int wSteps = string.Equals(direction, "up", StringComparison.OrdinalIgnoreCase) ? amount : -amount;
            Win32Input.BackgroundScroll(hwnd, wx, wy, wSteps);
            return new { ok = true, method = "Win32.WM_MOUSEWHEEL", direction, amount };
        }

        public object WindowAction(IntPtr hwnd, string action)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);
            Win32Input.PerformWindowAction(hwnd, action);
            return new { ok = true, hwnd = hwnd.ToInt64(), action };
        }

        public object PerformPatternAction(IntPtr hwnd, int nodeId, string action, bool? desiredBool, double? desiredNumber)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);

            var (el, snap) = ResolveCachedNode(hwnd, nodeId);
            var act = (action ?? "").Trim().ToLowerInvariant();
            _hud.FlashAction(hwnd, new System.Drawing.Rectangle(snap.Rect.X, snap.Rect.Y, snap.Rect.Width, snap.Rect.Height), $"⚙ {act} \"{TrimForDisplay(snap.Name, 14)}\"", System.Drawing.Color.FromArgb(56, 189, 248));

            switch (act)
            {
                case "expand":
                    if (el != null && Uia3Engine.TryExpandCollapseFast(el, true, out var es))
                        return new { ok = true, method = "UIA3.ExpandCollapsePattern", nodeId, state = es };
                    return Click(hwnd, nodeId, null, null, "left", 1, "auto");

                case "collapse":
                    if (el != null && Uia3Engine.TryExpandCollapseFast(el, false, out var cs))
                        return new { ok = true, method = "UIA3.ExpandCollapsePattern", nodeId, state = cs };
                    return Click(hwnd, nodeId, null, null, "left", 1, "auto");

                case "toggle":
                    if (el != null && Uia3Engine.TryToggleFast(el, desiredBool, out var ts, out bool changed))
                    {
                        if (changed || desiredBool.HasValue)
                            return new { ok = true, method = "UIA3.TogglePattern", nodeId, state = ts, changed };
                    }
                    if (snap.NativeHwnd != 0 && snap.NativeHwnd != hwnd.ToInt64() && Win32Input.BackgroundButtonClick(new IntPtr(snap.NativeHwnd)))
                        return new { ok = true, method = "Win32.WM_COMMAND(Toggle)", nodeId };
                    return Click(hwnd, nodeId, null, null, "left", 1, "auto");

                case "select":
                    if (el != null && Uia3Engine.TrySelectFast(el, out bool sel))
                        return new { ok = true, method = "UIA3.SelectionItemPattern", nodeId, isSelected = sel, name = snap.Name };
                    return Click(hwnd, nodeId, null, null, "left", 1, "auto");

                case "range":
                    if (!desiredNumber.HasValue)
                        throw new CuaException("INVALID_ARGUMENT", "Action 'range' requires a numeric value.");
                    if (el != null && Uia3Engine.TrySetRangeFast(el, desiredNumber.Value, out var val, out var min, out var max))
                        return new { ok = true, method = "UIA3.RangeValuePattern", nodeId, value = val, min, max };
                    throw new CuaException("PATTERN_UNSUPPORTED", $"Node #{nodeId} does not support RangeValuePattern.");

                default:
                    throw new CuaException("INVALID_ARGUMENT", $"Unsupported UIA pattern action '{action}'. Use expand, collapse, toggle, select, or range.");
            }
        }

        public object PasteText(IntPtr hwnd, int? nodeId, string text, bool clearFirst, bool restoreClipboard)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);
            if (!_guard.AllowPhysicalFallback)
                throw new CuaException("PHYSICAL_DISABLED", "Clipboard paste requires allowPhysicalFallback=true in policy.json.");

            int cx = -1, cy = -1;
            IntPtr nativeCtrl = IntPtr.Zero;
            if (nodeId.HasValue)
            {
                var (_, snap) = ResolveCachedNode(hwnd, nodeId.Value);
                cx = snap.Rect.X + Math.Max(1, snap.Rect.Width / 2);
                cy = snap.Rect.Y + Math.Max(1, snap.Rect.Height / 2);
                if (snap.NativeHwnd != 0) nativeCtrl = new IntPtr(snap.NativeHwnd);
                _hud.FlashAction(hwnd, new System.Drawing.Rectangle(snap.Rect.X, snap.Rect.Y, snap.Rect.Width, snap.Rect.Height), $"📋 粘贴 \"{TrimForDisplay(text, 14)}\"", System.Drawing.Color.FromArgb(52, 211, 153));
            }
            else
            {
                _hud.ShowRunning(hwnd, Win32Input.GetWindowTitleFast(hwnd), $"剪贴板粘贴 ({text.Length} 字)");
            }
            Win32Input.PasteViaClipboardRestoringFocus(hwnd, nativeCtrl, cx, cy, text, null, clearFirst, restoreClipboard, _guard);
            return new { ok = true, method = nativeCtrl != IntPtr.Zero ? "Clipboard.WM_PASTE_OR_CtrlV" : "Clipboard.CtrlV(FocusRestored)", nodeId, length = text.Length, restoreClipboard };
        }

        public object PasteFiles(IntPtr hwnd, int? nodeId, string[] files, bool restoreClipboard)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);
            if (!_guard.AllowPhysicalFallback)
                throw new CuaException("PHYSICAL_DISABLED", "Clipboard file paste requires allowPhysicalFallback=true in policy.json.");

            int cx = -1, cy = -1;
            if (nodeId.HasValue)
            {
                var (_, snap) = ResolveCachedNode(hwnd, nodeId.Value);
                cx = snap.Rect.X + Math.Max(1, snap.Rect.Width / 2);
                cy = snap.Rect.Y + Math.Max(1, snap.Rect.Height / 2);
                _hud.FlashAction(hwnd, new System.Drawing.Rectangle(snap.Rect.X, snap.Rect.Y, snap.Rect.Width, snap.Rect.Height), $"📎 粘贴 {files.Length} 个文件", System.Drawing.Color.FromArgb(56, 189, 248));
            }
            else
            {
                _hud.ShowRunning(hwnd, Win32Input.GetWindowTitleFast(hwnd), $"粘贴 {files.Length} 个文件");
            }
            Win32Input.PasteViaClipboardRestoringFocus(hwnd, IntPtr.Zero, cx, cy, null, files, false, restoreClipboard, _guard);
            return new { ok = true, method = "Clipboard.FileDropCtrlV(FocusRestored)", nodeId, fileCount = files.Length, restoreClipboard };
        }

        public object Drag(IntPtr hwnd, int fromX, int fromY, int toX, int toY, int steps, string mode)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);
            var rx = Math.Min(fromX, toX);
            var ry = Math.Min(fromY, toY);
            var rw = Math.Max(16, Math.Abs(toX - fromX));
            var rh = Math.Max(16, Math.Abs(toY - fromY));
            _hud.FlashAction(hwnd, new System.Drawing.Rectangle(rx, ry, rw, rh), $"⇄ 拖拽 ({fromX},{fromY})→({toX},{toY})", System.Drawing.Color.FromArgb(168, 85, 247));

            if (string.Equals(mode, "physical", StringComparison.OrdinalIgnoreCase))
            {
                if (!_guard.AllowPhysicalFallback)
                    throw new CuaException("PHYSICAL_DISABLED", "Physical drag is disabled by policy.json.");
                Win32Input.PhysicalDragRestoringCursor(hwnd, fromX, fromY, toX, toY, steps, _guard);
                return new { ok = true, method = "PhysicalDrag(CursorRestored)", fromX, fromY, toX, toY, steps };
            }
            Win32Input.BackgroundDrag(hwnd, fromX, fromY, toX, toY, steps);
            return new { ok = true, method = "Win32.BackgroundDrag", fromX, fromY, toX, toY, steps };
        }

        public object ClipboardGetText()
        {
            var text = Win32Input.ClipboardGetText();
            return new { ok = true, text, length = text.Length };
        }

        public object ClipboardSetText(string text)
        {
            Win32Input.ClipboardSetText(text);
            return new { ok = true, length = text.Length };
        }

        public object ClipboardSetFiles(string[] files)
        {
            Win32Input.ClipboardSetFiles(files);
            return new { ok = true, fileCount = files.Length };
        }

        public List<object> ListMonitors() => Win32Input.ListMonitors();

        public object MoveResizeWindow(IntPtr hwnd, int x, int y, int width, int height)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);
            return Win32Input.MoveResizeWindow(hwnd, x, y, width, height);
        }

        public object MoveWindowToMonitor(IntPtr hwnd, int monitorIndex, string? snap)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);
            _hud.ShowRunning(hwnd, Win32Input.GetWindowTitleFast(hwnd), $"调度至显示器 #{monitorIndex} ({snap ?? "center"})");
            return Win32Input.MoveWindowToMonitor(hwnd, monitorIndex, snap);
        }

        public object LaunchProcess(string fileName, string? arguments, string? workingDir, bool stripElectron, bool enableAccessibility = false)
            => Win32Input.LaunchProcess(fileName, arguments, workingDir, stripElectron, enableAccessibility, _guard);

        public object EnterGhostMode(IntPtr hwnd, byte alpha = 1, bool clickThrough = true)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            return Win32Input.EnterGhostMode(hwnd, alpha, clickThrough);
        }

        public object ExitGhostMode(IntPtr hwnd) => Win32Input.ExitGhostMode(hwnd);

        public object RestoreAllGhostWindows()
        {
            int restored = Win32Input.RestoreAllGhostWindows();
            return new { ok = true, restoredCount = restored };
        }

        public object WakeAccessibility(IntPtr hwnd)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            bool woke = Win32Input.WakeChromiumAccessibility(hwnd);
            return new { ok = true, hwnd = hwnd.ToInt64(), woke };
        }

        public object ElementAtPoint(int? screenX, int? screenY)
        {
            int x, y;
            if (screenX.HasValue && screenY.HasValue)
            {
                x = screenX.Value;
                y = screenY.Value;
            }
            else
            {
                (x, y, _) = Win32Input.GetCursorScreenAndWindow();
            }

            var snap = _uia3.ElementFromScreenPoint(x, y, out var rootHwnd, out var proc, out var title);
            if (snap == null)
                return new { ok = false, x, y, reason = "no_element_at_point" };

            string selector;
            if (!string.IsNullOrEmpty(snap.AutomationId))
                selector = $"{{ role: \"{snap.Role}\", automationId: \"{snap.AutomationId}\" }}";
            else if (!string.IsNullOrEmpty(snap.Name))
                selector = $"{{ role: \"{snap.Role}\", name: \"{snap.Name.Replace("\"", "\\\"")}\" }}";
            else
                selector = $"{{ x: {snap.Rect.X + snap.Rect.Width / 2}, y: {snap.Rect.Y + snap.Rect.Height / 2} }}";

            string snippet = $"const win = await cua.findWindow({{ process: \"{proc.Replace(".exe", "")}\" }});\nawait win.click({selector});";
            return new
            {
                ok = true,
                screenPoint = new { x, y },
                window = new { hwnd = rootHwnd, processName = proc, title },
                element = snap,
                selector,
                snippet
            };
        }

        /// <summary>
        /// Compact (<200 tokens) global desktop digest: monitors, real visible windows, ghost windows,
        /// cursor window, active AutoPilot status, and clipboard summary.
        /// </summary>
        public object DesktopDigest()
        {
            var monitors = Win32Input.ListMonitors();
            var wins = ListWindows(null, null, includeMinimized: false);
            var (cx, cy, cursorHwnd) = Win32Input.GetCursorScreenAndWindow();
            string clipPreview = "";
            if (_guard.Capabilities == null || _guard.Capabilities.CanReadClipboardPreview)
            {
                try
                {
                    var ctxt = Win32Input.ClipboardGetText();
                    if (!string.IsNullOrEmpty(ctxt))
                        clipPreview = ctxt.Length <= 80 ? ctxt : ctxt.Substring(0, 80) + "...";
                }
                catch { }
            }

            return new
            {
                ok = true,
                gpuCapture = _gpu.StatusSummary,
                uia3Active = _uia3.IsUia3,
                monitorCount = monitors.Count,
                monitors,
                cursor = new
                {
                    x = cx,
                    y = cy,
                    hwnd = cursorHwnd.ToInt64(),
                    title = cursorHwnd != IntPtr.Zero ? Win32Input.GetWindowTitleFast(cursorHwnd) : ""
                },
                ghostWindows = Win32Input.ListGhostWindows(),
                autopilot = _watcher.GetAutoPilotStatus(),
                triggers = _watcher.ListTriggers(),
                clipboardPreview = clipPreview,
                windowCount = wins.Count,
                windows = wins.Take(20).ToList()
            };
        }

        public List<object> ListProcesses(string? filter) => Win32Input.ListProcesses(filter);

        public object KillProcess(int? pid, string? processName) => Win32Input.KillProcess(pid, processName, _guard);

        public object FindImageInWindow(IntPtr hwnd, string captureDir, string templatePath, double threshold, int maxMatches, int? rx, int? ry, int? rw, int? rh)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            _guard.Capabilities?.EnsureFileReadAllowed(templatePath);
            var sw = Stopwatch.StartNew();

            // L0 Zero-Disk GPU Memory Fast-Path!
            var gpuFrame = _gpu.TryCaptureWindow(hwnd, waitNewFrameMs: 24);
            if (gpuFrame != null && gpuFrame.Width > 0 && gpuFrame.Height > 0)
            {
                int cx = rx ?? 0;
                int cy = ry ?? 0;
                int cw = rw ?? (gpuFrame.Width - cx);
                int ch = rh ?? (gpuFrame.Height - cy);
                var hit = VisionEngine.FindImageTemplateFromBgra(gpuFrame.Bgra, gpuFrame.Width, gpuFrame.Height, templatePath, cx, cy, cw, ch, threshold, maxMatches);
                return new { source = gpuFrame.Engine, elapsedMs = sw.ElapsedMilliseconds, result = hit, ((dynamic)hit).ok, ((dynamic)hit).found, ((dynamic)hit).count, ((dynamic)hit).matches };
            }

            dynamic shot = Win32Input.CaptureWindowOnly(hwnd, captureDir, rx, ry, rw, rh, maxWidth: 0, includeBase64: false, annotateNodes: null);
            string shotPath = (string)shot.path;
            int cropX = (int)shot.crop.x;
            int cropY = (int)shot.crop.y;
            double scaleX = shot.width > 0 ? (double)shot.crop.width / (int)shot.width : 1.0;
            double scaleY = shot.height > 0 ? (double)shot.crop.height / (int)shot.height : 1.0;
            return VisionEngine.FindImageTemplate(shotPath, templatePath, threshold, maxMatches, scaleX, scaleY, cropX, cropY);
        }

        public object CompareWindowFrames(string pathA, string pathB)
        {
            _guard.Capabilities?.EnsureFileReadAllowed(pathA);
            _guard.Capabilities?.EnsureFileReadAllowed(pathB);
            return VisionEngine.CompareFrames(pathA, pathB);
        }

        /// <summary>
        /// Zero-disk in-memory GPU visual stability wait (<0.3ms diff per frame, 0 PNG writes!).
        /// </summary>
        public object WaitVisualStable(IntPtr hwnd, int quietMs, int timeoutMs, int intervalMs, double maxDiff, int? rx, int? ry, int? rw, int? rh)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            quietMs = Math.Clamp(quietMs <= 0 ? 500 : quietMs, 100, 15000);
            timeoutMs = Math.Clamp(timeoutMs <= 0 ? 8000 : timeoutMs, 300, 60000);
            intervalMs = Math.Clamp(intervalMs <= 0 ? 40 : intervalMs, 16, 1000);
            System.Drawing.Rectangle? region = (rx.HasValue && ry.HasValue && rw.HasValue && rh.HasValue)
                ? new System.Drawing.Rectangle(rx.Value, ry.Value, rw.Value, rh.Value)
                : null;

            var sw = Stopwatch.StartNew();
            var prev = _gpu.TryCaptureWindow(hwnd, waitNewFrameMs: 40);
            if (prev == null)
                return new { ok = false, stable = false, reason = "gpu_capture_unavailable", elapsedMs = sw.ElapsedMilliseconds };

            long stableSince = sw.ElapsedMilliseconds;
            int framesChecked = 1;
            double lastDiff = 0;

            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                System.Threading.Thread.Sleep(intervalMs);
                var cur = _gpu.TryCaptureWindow(hwnd, waitNewFrameMs: 12);
                if (cur == null) break;
                framesChecked++;
                var (diff, _, _) = VisionEngine.ComputeBgraGridDiff(prev, cur, region);
                lastDiff = diff;
                prev = cur;

                if (diff <= maxDiff)
                {
                    if (sw.ElapsedMilliseconds - stableSince >= quietMs)
                    {
                        return new { ok = true, stable = true, zeroDisk = true, engine = cur.Engine, framesChecked, diffRatio = diff, elapsedMs = sw.ElapsedMilliseconds };
                    }
                }
                else
                {
                    stableSince = sw.ElapsedMilliseconds;
                }
            }
            return new { ok = false, stable = false, zeroDisk = true, framesChecked, diffRatio = lastDiff, reason = "timeout", elapsedMs = sw.ElapsedMilliseconds };
        }

        /// <summary>
        /// Zero-disk in-memory GPU visual change wait (reacts in 1 frame ~16ms, 0 PNG writes!).
        /// </summary>
        public object WaitVisualChange(IntPtr hwnd, int timeoutMs, int intervalMs, double minDiff, int? rx, int? ry, int? rw, int? rh)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            timeoutMs = Math.Clamp(timeoutMs <= 0 ? 8000 : timeoutMs, 200, 60000);
            intervalMs = Math.Clamp(intervalMs <= 0 ? 20 : intervalMs, 10, 1000);
            System.Drawing.Rectangle? region = (rx.HasValue && ry.HasValue && rw.HasValue && rh.HasValue)
                ? new System.Drawing.Rectangle(rx.Value, ry.Value, rw.Value, rh.Value)
                : null;

            var sw = Stopwatch.StartNew();
            var baseline = _gpu.TryCaptureWindow(hwnd, waitNewFrameMs: 40);
            if (baseline == null)
                return new { ok = false, changed = false, reason = "gpu_capture_unavailable", elapsedMs = sw.ElapsedMilliseconds };

            int framesChecked = 1;
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                System.Threading.Thread.Sleep(intervalMs);
                var cur = _gpu.TryCaptureWindow(hwnd, waitNewFrameMs: 12);
                if (cur == null) break;
                framesChecked++;
                var (diff, cells, _) = VisionEngine.ComputeBgraGridDiff(baseline, cur, region);
                if (diff >= minDiff)
                {
                    return new { ok = true, changed = true, zeroDisk = true, engine = cur.Engine, framesChecked, diffRatio = diff, changedCells = cells, elapsedMs = sw.ElapsedMilliseconds };
                }
            }
            return new { ok = false, changed = false, zeroDisk = true, framesChecked, reason = "timeout", elapsedMs = sw.ElapsedMilliseconds };
        }

        public object BenchmarkCapture(IntPtr hwnd, string captureDir, int frames = 30)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            frames = Math.Clamp(frames <= 0 ? 30 : frames, 5, 120);

            // Warm up WGC once
            var warm = _gpu.TryCaptureWindow(hwnd, waitNewFrameMs: 180);
            var swWgc = Stopwatch.StartNew();
            int wgcOk = 0;
            int wgcFresh = 0;
            int w = 0, h = 0;
            for (int i = 0; i < frames; i++)
            {
                var f = _gpu.TryCaptureWindow(hwnd, waitNewFrameMs: 2);
                if (f != null)
                {
                    wgcOk++;
                    if (f.IsFreshGpuFrame) wgcFresh++;
                    w = f.Width;
                    h = f.Height;
                }
            }
            swWgc.Stop();

            // Benchmark legacy PrintWindow (5 frames so we don't stall Revit UI too long)
            int pwFrames = Math.Min(5, frames);
            var swPw = Stopwatch.StartNew();
            for (int i = 0; i < pwFrames; i++)
            {
                Win32Input.CaptureWindowOnly(hwnd, captureDir, null, null, null, null, maxWidth: 1280, includeBase64: false, annotateNodes: null);
            }
            swPw.Stop();

            double wgcAvg = wgcOk > 0 ? swWgc.Elapsed.TotalMilliseconds / wgcOk : 0;
            double pwAvg = swPw.Elapsed.TotalMilliseconds / pwFrames;
            return new
            {
                ok = true,
                hwnd = hwnd.ToInt64(),
                title = Win32Input.GetWindowTitleFast(hwnd),
                resolution = $"{w}x{h}",
                gpuAvailable = _gpu.IsAvailable,
                wgc = new
                {
                    frames = wgcOk,
                    freshGpuFrames = wgcFresh,
                    totalMs = Math.Round(swWgc.Elapsed.TotalMilliseconds, 2),
                    avgMs = Math.Round(wgcAvg, 2),
                    effectiveFps = wgcAvg > 0 ? Math.Round(1000.0 / wgcAvg, 1) : 0
                },
                printWindow = new
                {
                    frames = pwFrames,
                    totalMs = Math.Round(swPw.Elapsed.TotalMilliseconds, 2),
                    avgMs = Math.Round(pwAvg, 2),
                    effectiveFps = pwAvg > 0 ? Math.Round(1000.0 / pwAvg, 1) : 0
                },
                speedupFactor = (wgcAvg > 0 && pwAvg > 0) ? Math.Round(pwAvg / wgcAvg, 1) : 0
            };
        }

        public object CaptureMonitor(int monitorIndex, string captureDir, int maxWidth, string format, int quality, bool includeBase64)
        {
            var sw = Stopwatch.StartNew();
            var frame = _gpu.TryCaptureMonitor(monitorIndex, waitNewFrameMs: 120);
            if (frame == null)
                throw new CuaException("CAPTURE_FAILED", $"WGC monitor capture failed for monitor #{monitorIndex}.");
            return SaveGpuFrameToOutput(frame, IntPtr.Zero, captureDir, null, null, null, null, maxWidth, format, quality, includeBase64, null, sw);
        }

        public object Screenshot(IntPtr hwnd, string captureDir, int? rx, int? ry, int? rw, int? rh, int maxWidth, bool includeBase64, bool annotate, string format = "png", int quality = 82, bool useGpu = true, bool roiDiff = false, string? annotateMode = null, bool? ephemeral = null)
        {
            var sw = Stopwatch.StartNew();
            _guard.ThrowIfStopped();
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            _guard.UpdateActiveTarget(hwnd);
            bool isEphemeral = ephemeral ?? _guard.EphemeralPrivacy;
            List<NodeSnapshot>? nodesToMark = null;
            string? somObservationId = null;
            bool needSom = !string.IsNullOrWhiteSpace(annotateMode) &&
                (annotateMode.Equals("som", StringComparison.OrdinalIgnoreCase) || annotateMode.Equals("hybrid", StringComparison.OrdinalIgnoreCase));
            if (annotate || needSom)
            {
                if (!TryGetWindowCache(hwnd.ToInt64(), out var cache))
                {
                    GetTree(hwnd, maxDepth: 6, maxNodes: 250, interactiveOnly: true, budgetMs: 1500);
                    TryGetWindowCache(hwnd.ToInt64(), out cache);
                }
                if (cache != null)
                {
                    somObservationId = cache.ObservationId;
                    nodesToMark = cache.Snapshots
                        .Where(n => n.Depth > 0 && (InteractiveRoles.Contains(n.Role) || n.Patterns.Count > 0))
                        .ToList();
                }
            }
            _hud.ShowRunning(hwnd, Win32Input.GetWindowTitleFast(hwnd), roiDiff ? "GPU 脏块 ROI 差分截图" : (!string.IsNullOrWhiteSpace(annotateMode) ? $"GPU {annotateMode.ToUpperInvariant()} 视觉标注" : (annotate ? "GPU 单窗标注截图" : "GPU 单窗极速截图")));

            if (useGpu)
            {
                var frame = TryCaptureFrameWithFallback(hwnd, waitNewFrameMs: 30);
                if (frame != null && frame.Width > 0 && frame.Height > 0)
                {
                    long hKey = hwnd.ToInt64();
                    byte[] curGrid = VisionEngine.ComputeLumaGrid32(frame);
                    byte[]? prevGrid = null;
                    lock (_cacheLock)
                    {
                        _lastShotLuma.TryGetValue(hKey, out prevGrid);
                        _lastShotLuma[hKey] = curGrid;
                    }

                    bool roiApplied = false;
                    double areaRatio = 1.0;
                    int changedCells = 0;
                    if (roiDiff && prevGrid != null && !rx.HasValue && !ry.HasValue && !rw.HasValue && !rh.HasValue)
                    {
                        var roiRes = VisionEngine.ComputeDirtyRoiRect(prevGrid, frame, padPx: 32, minLumaDelta: 14);
                        changedCells = roiRes.changedCells;
                        if (roiRes.changed && roiRes.areaRatio > 0 && roiRes.areaRatio <= 0.52)
                        {
                            rx = roiRes.roiRect.X;
                            ry = roiRes.roiRect.Y;
                            rw = roiRes.roiRect.Width;
                            rh = roiRes.roiRect.Height;
                            roiApplied = true;
                            areaRatio = roiRes.areaRatio;
                        }
                    }

                    NativeOcrResult? ocrOverlay = null;
                    if (needSom && (nodesToMark == null || nodesToMark.Count < 4))
                    {
                        ocrOverlay = _nativeOcr.RecognizeBgra(frame.Bgra, frame.Width, frame.Height);
                    }

                    return SaveGpuFrameToOutput(frame, hwnd, captureDir, rx, ry, rw, rh, maxWidth, format, quality, includeBase64 || isEphemeral, annotate ? nodesToMark : null, sw, roiApplied, areaRatio, changedCells, annotateMode, nodesToMark, ocrOverlay, isEphemeral, somObservationId, somMap =>
                    {
                        lock (_cacheLock)
                        {
                            _lastSomMarks[hwnd.ToInt64()] = somMap;
                        }
                    });
                }
            }
            return Win32Input.CaptureWindowOnly(hwnd, captureDir, rx, ry, rw, rh, maxWidth, includeBase64, nodesToMark);
        }

        private static object SaveGpuFrameToOutput(
            GpuFrame frame, IntPtr hwnd, string captureDir,
            int? rx, int? ry, int? rw, int? rh, int maxWidth,
            string format, int quality, bool includeBase64,
            List<NodeSnapshot>? annotateNodes, Stopwatch sw,
            bool roiApplied = false, double areaRatio = 1.0, int changedCells = 0,
            string? annotateMode = null, List<NodeSnapshot>? somNodes = null, NativeOcrResult? somOcr = null,
            bool ephemeral = false, string? somObservationId = null, Action<Dictionary<int, SomMarkCacheItem>>? onSomExported = null)
        {
            int cropX = Math.Clamp(rx ?? 0, 0, Math.Max(0, frame.Width - 1));
            int cropY = Math.Clamp(ry ?? 0, 0, Math.Max(0, frame.Height - 1));
            int cropW = Math.Clamp(rw ?? (frame.Width - cropX), 1, Math.Max(1, frame.Width - cropX));
            int cropH = Math.Clamp(rh ?? (frame.Height - cropY), 1, Math.Max(1, frame.Height - cropY));
            var cropRect = new System.Drawing.Rectangle(cropX, cropY, cropW, cropH);

            using var finalBmp = GpuCaptureEngine.CreateBitmapFromFrame(frame, cropRect, maxWidth);
            double scale = cropW > 0 ? finalBmp.Width / (double)cropW : 1.0;

            var annotatedList = new List<object>();
            var somExport = new List<object>();
            var somCache = new Dictionary<int, SomMarkCacheItem>();
            if (!string.IsNullOrWhiteSpace(annotateMode))
            {
                var markers = new List<(int id, System.Drawing.Rectangle rect, string label, bool isOcr)>();
                int nextId = 1;
                if (somNodes != null)
                {
                    foreach (var n in somNodes)
                    {
                        if (n.IsOffscreen || n.Rect.Width < 8 || n.Rect.Height < 8) continue;
                        int nx = (int)Math.Round((n.Rect.X - cropX) * scale);
                        int ny = (int)Math.Round((n.Rect.Y - cropY) * scale);
                        int nw = (int)Math.Round(n.Rect.Width * scale);
                        int nh = (int)Math.Round(n.Rect.Height * scale);
                        if (nx + nw < 0 || ny + nh < 0 || nx > finalBmp.Width || ny > finalBmp.Height) continue;
                        int id = nextId++;
                        int cx = n.Rect.X + n.Rect.Width / 2;
                        int cy = n.Rect.Y + n.Rect.Height / 2;
                        markers.Add((id, new System.Drawing.Rectangle(nx, ny, nw, nh), n.Name ?? string.Empty, false));
                        somExport.Add(new { mark = id, source = "uia", nodeId = n.Id, role = n.Role, name = n.Name, automationId = n.AutomationId, centerX = cx, centerY = cy });
                        somCache[id] = new SomMarkCacheItem
                        {
                            Mark = id,
                            Source = "uia",
                            NodeId = n.Id,
                            TargetHandle = n.TargetHandle,
                            ObservationId = somObservationId,
                            Role = n.Role,
                            AutomationId = n.AutomationId,
                            NativeHwnd = n.NativeHwnd,
                            Label = n.Name ?? string.Empty,
                            CenterX = cx,
                            CenterY = cy
                        };
                        if (markers.Count >= 60) break;
                    }
                }
                if (somOcr != null && somOcr.Ok)
                {
                    foreach (var ln in somOcr.Lines)
                    {
                        int nx = (int)Math.Round((ln.X - cropX) * scale);
                        int ny = (int)Math.Round((ln.Y - cropY) * scale);
                        int nw = (int)Math.Round(ln.Width * scale);
                        int nh = (int)Math.Round(ln.Height * scale);
                        if (nx + nw < 0 || ny + nh < 0 || nx > finalBmp.Width || ny > finalBmp.Height) continue;
                        int id = nextId++;
                        markers.Add((id, new System.Drawing.Rectangle(nx, ny, nw, nh), ln.Text ?? string.Empty, true));
                        somExport.Add(new { mark = id, source = "ocr", text = ln.Text, centerX = ln.CenterX, centerY = ln.CenterY });
                        somCache[id] = new SomMarkCacheItem { Mark = id, Source = "ocr", NodeId = null, Label = ln.Text ?? string.Empty, CenterX = ln.CenterX, CenterY = ln.CenterY };
                        if (markers.Count >= 80) break;
                    }
                }
                VisionEngine.RenderSomAndGridOverlay(finalBmp, annotateMode, markers);
                if (somCache.Count > 0) onSomExported?.Invoke(somCache);
            }
            if (annotateNodes != null && annotateNodes.Count > 0)
            {
                using var g = System.Drawing.Graphics.FromImage(finalBmp);
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using var font = new System.Drawing.Font("Segoe UI", 8.5f, System.Drawing.FontStyle.Bold);
                var palette = new[]
                {
                    System.Drawing.Color.FromArgb(235, 14, 165, 233),
                    System.Drawing.Color.FromArgb(235, 16, 185, 129),
                    System.Drawing.Color.FromArgb(235, 168, 85, 247),
                    System.Drawing.Color.FromArgb(235, 249, 115, 22)
                };
                int idx = 0;
                foreach (var n in annotateNodes)
                {
                    if (n.IsOffscreen || n.Rect.Width < 8 || n.Rect.Height < 8) continue;
                    int nx = (int)Math.Round((n.Rect.X - cropX) * scale);
                    int ny = (int)Math.Round((n.Rect.Y - cropY) * scale);
                    int nw = (int)Math.Round(n.Rect.Width * scale);
                    int nh = (int)Math.Round(n.Rect.Height * scale);
                    if (nx + nw < 0 || ny + nh < 0 || nx > finalBmp.Width || ny > finalBmp.Height) continue;

                    var col = palette[idx++ % palette.Length];
                    using var pen = new System.Drawing.Pen(col, 1.8f);
                    g.DrawRectangle(pen, nx, ny, nw, nh);
                    string tag = $"#{n.Id}";
                    var sz = g.MeasureString(tag, font);
                    int tw = (int)Math.Ceiling(sz.Width) + 6;
                    int th = (int)Math.Ceiling(sz.Height) + 2;
                    int tx = Math.Clamp(nx, 0, Math.Max(0, finalBmp.Width - tw));
                    int ty = Math.Clamp(ny - th, 0, Math.Max(0, finalBmp.Height - th));
                    using var bg = new System.Drawing.SolidBrush(col);
                    using var fg = new System.Drawing.SolidBrush(System.Drawing.Color.White);
                    g.FillRectangle(bg, tx, ty, tw, th);
                    g.DrawString(tag, font, fg, tx + 3, ty + 1);
                    annotatedList.Add(new { id = n.Id, role = n.Role, name = n.Name, automationId = n.AutomationId });
                    if (annotatedList.Count >= 60) break;
                }
            }

            bool isJpeg = string.Equals(format, "jpeg", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(format, "jpg", StringComparison.OrdinalIgnoreCase);
            string ext = isJpeg ? "jpg" : "png";
            string mime = isJpeg ? "image/jpeg" : "image/png";

            byte[] bytes;
            if (isJpeg)
            {
                bytes = GpuCaptureEngine.EncodeJpegBytes(finalBmp, quality);
            }
            else
            {
                using var ms = new System.IO.MemoryStream();
                finalBmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                bytes = ms.ToArray();
            }

            string? filePath = null;
            if (!ephemeral)
            {
                System.IO.Directory.CreateDirectory(captureDir);
                var tagId = hwnd != IntPtr.Zero ? hwnd.ToInt64().ToString() : "mon";
                filePath = System.IO.Path.Combine(captureDir, $"win_{tagId}_{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}.{ext}");
                System.IO.File.WriteAllBytes(filePath, bytes);
                if (System.Threading.Interlocked.Increment(ref _captureWriteCounter) % 8 == 0)
                {
                    Win32Input.PruneOldCaptures(captureDir, keep: 80, maxBytes: 30L * 1024 * 1024);
                }
            }

            return new
            {
                path = filePath,
                ephemeral,
                mimeType = mime,
                format = ext,
                width = finalBmp.Width,
                height = finalBmp.Height,
                windowWidth = frame.Width,
                windowHeight = frame.Height,
                crop = new { x = cropX, y = cropY, width = cropW, height = cropH },
                method = frame.Engine,
                elapsedMs = sw.ElapsedMilliseconds,
                annotated = annotateNodes != null || !string.IsNullOrWhiteSpace(annotateMode),
                annotateMode,
                annotatedNodes = annotateNodes != null ? annotatedList : null,
                somMarks = somExport.Count > 0 ? somExport : null,
                roiApplied,
                pixelReductionPct = roiApplied ? Math.Round((1.0 - areaRatio) * 100.0, 1) : 0.0,
                changedCells,
                bytes = bytes.Length,
                base64 = (includeBase64 || ephemeral) ? Convert.ToBase64String(bytes) : null
            };
        }

        public HashSet<long> CaptureVisibleWindowSet()
        {
            var set = new HashSet<long>();
            int selfPid = Environment.ProcessId;
            EnumWindows((h, _) =>
            {
                if (!Win32Input.IsWindowVisible(h) || Win32Input.IsIconic(h) || Win32Input.IsWindowCloaked(h)) return true;
                GetWindowThreadProcessId(h, out var pid);
                if (pid == selfPid) return true;
                if (!Win32Input.IsWindowOnVirtualScreen(h, out var r)) return true;
                if (r.Right - r.Left < 40 || r.Bottom - r.Top < 25) return true;
                set.Add(h.ToInt64());
                return true;
            }, IntPtr.Zero);
            return set;
        }

        public List<object> DiffNewWindows(HashSet<long>? baseline, IntPtr preferredOwnerHwnd, string? processFilter)
        {
            var appeared = new List<(int score, long hwnd, object info)>();
            int selfPid = Environment.ProcessId;
            uint ownerPid = 0;
            if (preferredOwnerHwnd != IntPtr.Zero && Win32Input.IsWindow(preferredOwnerHwnd))
                GetWindowThreadProcessId(preferredOwnerHwnd, out ownerPid);
            var fg = GetForegroundWindow();

            EnumWindows((h, _) =>
            {
                long id = h.ToInt64();
                if (baseline != null && baseline.Contains(id)) return true;
                if (!Win32Input.IsWindowVisible(h) || Win32Input.IsIconic(h) || Win32Input.IsWindowCloaked(h)) return true;

                GetWindowThreadProcessId(h, out var pid);
                if (pid == selfPid) return true;

                var cls = Win32Input.GetWindowClassFast(h);
                if (string.Equals(cls, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase)) return true;

                if (!Win32Input.IsWindowOnVirtualScreen(h, out var rect)) return true;
                int w = rect.Right - rect.Left;
                int hgt = rect.Bottom - rect.Top;
                if (w < 60 || hgt < 35) return true;

                var procName = ResolveRealProcessName(h, out var realPid);
                if (realPid != 0) pid = realPid;
                if (_guard.IsProcessBlocked(procName)) return true;

                if (!string.IsNullOrWhiteSpace(processFilter) &&
                    !procName.Contains(processFilter.Trim(), StringComparison.OrdinalIgnoreCase))
                    return true;

                var owner = Win32Input.GetWindow(h, GW_OWNER);
                bool ownedByTarget = preferredOwnerHwnd != IntPtr.Zero && owner == preferredOwnerHwnd;
                bool sameProc = ownerPid != 0 && pid == ownerPid;
                bool isFg = h == fg;

                int score = (ownedByTarget ? 100 : 0) + (sameProc ? 50 : 0) + (isFg ? 25 : 0) +
                            (string.Equals(cls, "#32770", StringComparison.OrdinalIgnoreCase) ? 20 : 0);

                appeared.Add((score, id, new
                {
                    hwnd = id,
                    pid = (int)pid,
                    processName = procName,
                    title = Win32Input.GetWindowTitleFast(h),
                    className = cls,
                    ownedByTarget,
                    sameProcess = sameProc,
                    isForeground = isFg,
                    rect = new { x = rect.Left, y = rect.Top, width = w, height = hgt }
                }));
                return true;
            }, IntPtr.Zero);

            return appeared.OrderByDescending(x => x.score).Select(x => x.info).ToList();
        }

        /// <summary>
        /// O(1) GetLastActivePopup fast-path + virtual-screen-validated dialog scan.
        /// Eliminates Revit offscreen ghost windows (e.g. "族" at x=10000,y=10000).
        /// </summary>
        public List<object> FindDialogs(IntPtr ownerHwnd, HashSet<long>? baseline = null)
        {
            _guard.EnsureScreenUnlockedIfConfigured();
            if (!Win32Input.IsWindow(ownerHwnd)) return new List<object>();

            int selfPid = Environment.ProcessId;
            GetWindowThreadProcessId(ownerHwnd, out var ownerPid);
            bool ownerDisabled = !Win32Input.IsWindowEnabled(ownerHwnd);
            var fg = GetForegroundWindow();
            var directPopup = Win32Input.GetActivePopupWindow(ownerHwnd);
            var seen = new HashSet<long>();
            var scored = new List<(int score, object info)>();

            void ConsiderCandidate(IntPtr h, bool isDirectLastPopup)
            {
                long id = h.ToInt64();
                if (!seen.Add(id) || h == ownerHwnd) return;
                if (!Win32Input.IsWindowVisible(h) || Win32Input.IsIconic(h) || Win32Input.IsWindowCloaked(h)) return;
                if (!Win32Input.IsWindowOnVirtualScreen(h, out var rect)) return;
                int w = rect.Right - rect.Left;
                int hgt = rect.Bottom - rect.Top;
                if (w < 60 || hgt < 35) return;

                GetWindowThreadProcessId(h, out var pid);
                if (pid == selfPid) return;

                var cls = Win32Input.GetWindowClassFast(h);
                if (string.Equals(cls, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase)) return;

                var owner = Win32Input.GetWindow(h, GW_OWNER);
                bool ownedByTarget = owner == ownerHwnd;
                bool isNewWindow = baseline != null && !baseline.Contains(id);
                bool sameProc = pid == ownerPid;
                bool isDialogClass = string.Equals(cls, "#32770", StringComparison.OrdinalIgnoreCase);
                bool isFgPopup = h == fg && (ownerDisabled || isNewWindow);

                if (!isDirectLastPopup && !ownedByTarget && !(sameProc && (isDialogClass || owner != IntPtr.Zero || isNewWindow)) && !isFgPopup)
                    return;

                int score = (isDirectLastPopup ? 150 : 0) + (ownedByTarget ? 100 : 0) +
                            (sameProc && isNewWindow ? 80 : 0) + (sameProc && isDialogClass ? 60 : 0) +
                            (isFgPopup ? 40 : 0) + (sameProc ? 20 : 0);

                scored.Add((score, new
                {
                    hwnd = id,
                    pid = (int)pid,
                    processName = SafetyGuard.GetProcessNameForWindow(h),
                    title = Win32Input.GetWindowTitleFast(h),
                    className = cls,
                    ownedByTarget,
                    isLastActivePopup = isDirectLastPopup,
                    isNewWindow,
                    ownerDisabled,
                    isForeground = h == fg,
                    rect = new { x = rect.Left, y = rect.Top, width = w, height = hgt }
                }));
            }

            if (directPopup != IntPtr.Zero)
            {
                ConsiderCandidate(directPopup, isDirectLastPopup: true);
            }

            EnumWindows((h, _) =>
            {
                ConsiderCandidate(h, isDirectLastPopup: h == directPopup);
                return true;
            }, IntPtr.Zero);

            return scored.OrderByDescending(x => x.score).Select(x => x.info).ToList();
        }

        /// <summary>
        /// Event-driven zero-polling wait for a dialog or newly appeared window using SetWinEventHook wakeup (<1ms reaction).
        /// </summary>
        public object WaitDialogEventDriven(IntPtr ownerHwnd, HashSet<long>? baseline, int timeoutMs, bool includeNewWindows, bool inspectDetected)
        {
            var sw = Stopwatch.StartNew();
            timeoutMs = Math.Clamp(timeoutMs <= 0 ? 5000 : timeoutMs, 100, 60000);
            var deadline = Environment.TickCount64 + timeoutMs;

            while (true)
            {
                long gen = _watcher.CurrentEventGeneration;
                var dlgs = FindDialogs(ownerHwnd, baseline);
                if (dlgs.Count > 0)
                {
                    dynamic first = dlgs[0];
                    long dlgHwnd = (long)first.hwnd;
                    object? inspection = inspectDetected ? InspectDialog(new IntPtr(dlgHwnd), useCache: true) : null;
                    return new { found = true, kind = "dialog", elapsedMs = sw.ElapsedMilliseconds, window = dlgs[0], inspection };
                }

                if (includeNewWindows)
                {
                    var newly = DiffNewWindows(baseline, ownerHwnd, null);
                    if (newly.Count > 0)
                    {
                        dynamic first = newly[0];
                        long newHwnd = (long)first.hwnd;
                        object? inspection = inspectDetected ? InspectDialog(new IntPtr(newHwnd), useCache: true) : null;
                        return new { found = true, kind = "new_window", elapsedMs = sw.ElapsedMilliseconds, window = newly[0], inspection };
                    }
                }

                long remain = deadline - Environment.TickCount64;
                if (remain <= 0)
                {
                    return new { found = false, kind = "timeout", elapsedMs = sw.ElapsedMilliseconds };
                }

                // Kernel SetWinEventHook wakes us in <1ms; 120ms safety cap handles non-standard windows
                _watcher.WaitForNextEvent(gen, (int)Math.Min(remain, 120));
            }
        }

        public object ResolveActiveWindow(IntPtr hwnd, HashSet<long>? baseline)
        {
            _guard.EnsureScreenUnlockedIfConfigured();
            if (!Win32Input.IsWindow(hwnd))
            {
                var newly = DiffNewWindows(baseline, IntPtr.Zero, null);
                if (newly.Count > 0)
                {
                    dynamic first = newly[0];
                    long newH = first.hwnd;
                    _guard.UpdateActiveTarget(new IntPtr(newH));
                    _hud.ShowRunning(new IntPtr(newH), (string)first.title, "已接管新窗口");
                    return new { switched = true, reason = "original_closed", activeHwnd = newH, window = newly[0] };
                }
                throw new CuaException("WINDOW_NOT_FOUND", $"Window {hwnd.ToInt64()} no longer exists and no replacement window was found.");
            }

            var dlgs = FindDialogs(hwnd, baseline);
            if (dlgs.Count > 0)
            {
                dynamic first = dlgs[0];
                long dlgH = first.hwnd;
                _guard.UpdateActiveTarget(new IntPtr(dlgH));
                _hud.ShowRunning(new IntPtr(dlgH), (string)first.title, "已自动接管弹窗");
                return new { switched = true, reason = "popup_detected", activeHwnd = dlgH, window = dlgs[0] };
            }

            return new { switched = false, reason = "original_active", activeHwnd = hwnd.ToInt64(), window = GetWindowInfo(hwnd) };
        }

        public void ReportProgress(IntPtr hwnd, string message, double? ratio)
        {
            if (hwnd != IntPtr.Zero) _guard.UpdateActiveTarget(hwnd);
            _hud.ShowRunning(hwnd, hwnd != IntPtr.Zero ? Win32Input.GetWindowTitleFast(hwnd) : "", message, ratio);
        }

        private sealed class CausalBaseline
        {
            public byte[]? GlobalGrid32 { get; init; }
            public byte[]? LocalGrid32 { get; init; }
            public System.Drawing.Rectangle? LocalRect { get; init; }
            public long EventGen { get; init; }
            public long DirtyGen { get; init; }
            public string? PreText { get; init; }
            public string? PreName { get; init; }
            public string? PreToggle { get; init; }
            public bool? PreSelected { get; init; }
        }

        public sealed class CausalProofResult
        {
            public bool Verified { get; set; }
            public List<string> Channels { get; set; } = new List<string>();
            public double GlobalLumaDiff { get; set; }
            public int GlobalChangedCells { get; set; }
            public double LocalLumaDiff { get; set; }
            public int LocalChangedCells { get; set; }
            public string? EscalatedFrom { get; set; }
            public string? EscalatedTo { get; set; }
        }

        private CausalBaseline CaptureCausalBaseline(IntPtr hwnd, IUIAutomationElement? el, NodeSnapshot? snap)
        {
            byte[]? globalGrid = null;
            byte[]? localGrid = null;
            System.Drawing.Rectangle? localRect = null;

            var frame = TryCaptureFrameWithFallback(hwnd, waitNewFrameMs: 12);
            if (frame != null && frame.Width > 0 && frame.Height > 0)
            {
                globalGrid = VisionEngine.ComputeLumaGrid32(frame);
                if (snap != null && snap.Rect.Width > 2 && snap.Rect.Height > 2)
                {
                    int pad = 16;
                    int lx = Math.Clamp(snap.Rect.X - pad, 0, frame.Width - 1);
                    int ly = Math.Clamp(snap.Rect.Y - pad, 0, frame.Height - 1);
                    int lw = Math.Clamp(snap.Rect.Width + pad * 2, 1, frame.Width - lx);
                    int lh = Math.Clamp(snap.Rect.Height + pad * 2, 1, frame.Height - ly);
                    localRect = new System.Drawing.Rectangle(lx, ly, lw, lh);
                    localGrid = VisionEngine.ComputeLumaGrid32(frame, localRect);
                }
            }

            string? preText = snap?.Value;
            if (el != null && snap != null && !snap.IsSecure && Uia3Engine.TryGetTextFast(el, out _, out var liveTxt))
                preText = liveTxt;
            else if (snap != null && !snap.IsSecure && snap.NativeHwnd != 0)
            {
                var wt = Win32Input.GetWindowTextTimeout(new IntPtr(snap.NativeHwnd), 40);
                if (!string.IsNullOrEmpty(wt)) preText = wt;
            }
            string? preName = snap?.Name;
            if (el != null && snap != null && !snap.IsSecure)
            {
                try { var cn = el.CurrentName; if (!string.IsNullOrEmpty(cn)) preName = cn; } catch { }
            }

            return new CausalBaseline
            {
                GlobalGrid32 = globalGrid,
                LocalGrid32 = localGrid,
                LocalRect = localRect,
                EventGen = _watcher.CurrentEventGeneration,
                DirtyGen = _watcher.GetWindowDirtyGen(hwnd),
                PreText = preText,
                PreName = preName,
                PreToggle = snap?.ToggleState,
                PreSelected = snap?.IsSelected
            };
        }

        private CausalProofResult EvaluateCausalProof(IntPtr hwnd, IUIAutomationElement? el, NodeSnapshot? snap, CausalBaseline before, int waitMs)
        {
            var res = new CausalProofResult();
            _guard.ThrowIfStopped();
            var spd = _guard.Speed;
            int effWait = waitMs > 0 ? waitMs : spd.SettleMs;
            if (effWait > 0)
            {
                if (spd.EventDrivenSettle)
                    _stream.WaitForChangeEvent(hwnd, before.DirtyGen, Math.Clamp(effWait, 8, 250), _guard.BatchToken);
                else
                    System.Threading.Thread.Sleep(Math.Clamp(effWait, 15, 250));
            }
            _guard.ThrowIfStopped();

            // Channel 1: Window closed or SetWinEventHook dialog/event arrived
            if (!Win32Input.IsWindow(hwnd))
            {
                res.Channels.Add("window_closed");
                res.Verified = true;
                return res;
            }
            if (_watcher.CurrentEventGeneration != before.EventGen)
            {
                res.Channels.Add("win_event_dialog");
                res.Verified = true;
            }

            // Channel 2: UIA value / name / WM_GETTEXT state change
            if (snap != null && !snap.IsSecure)
            {
                try
                {
                    if (el != null && Uia3Engine.TryGetTextFast(el, out _, out var afterTxt) &&
                        !string.Equals(afterTxt, before.PreText, StringComparison.Ordinal))
                    {
                        res.Channels.Add("uia_text");
                        res.Verified = true;
                    }
                    else if (el != null)
                    {
                        var afterName = el.CurrentName;
                        if (!string.IsNullOrEmpty(afterName) && !string.Equals(afterName, before.PreName, StringComparison.Ordinal))
                        {
                            res.Channels.Add("uia_name");
                            res.Verified = true;
                        }
                    }
                    if (!res.Verified && snap.NativeHwnd != 0)
                    {
                        var wt = Win32Input.GetWindowTextTimeout(new IntPtr(snap.NativeHwnd), 40);
                        if (!string.IsNullOrEmpty(wt) && !string.Equals(wt, before.PreText, StringComparison.Ordinal) && !string.Equals(wt, before.PreName, StringComparison.Ordinal))
                        {
                            res.Channels.Add("win32_text");
                            res.Verified = true;
                        }
                    }
                }
                catch { }
            }

            // Channel 3: Zero-disk GPU/RAM 32x32 global + local luminance grid delta
            if (before.GlobalGrid32 != null)
            {
                var afterFrame = TryCaptureFrameWithFallback(hwnd, waitNewFrameMs: 95);
                if (afterFrame != null && !afterFrame.IsFreshGpuFrame && !res.Verified)
                {
                    afterFrame = TryCaptureFrameWithFallback(hwnd, waitNewFrameMs: 80) ?? afterFrame;
                }
                if (afterFrame != null && afterFrame.Width > 0 && afterFrame.Height > 0)
                {
                    var afterGlobal = VisionEngine.ComputeLumaGrid32(afterFrame);
                    var (gDiff, gCells, _) = VisionEngine.CompareLumaGrid32(before.GlobalGrid32, afterGlobal, minLumaDelta: 14);
                    res.GlobalLumaDiff = gDiff;
                    res.GlobalChangedCells = gCells;
                    if (gCells >= 6)
                    {
                        res.Channels.Add("gpu_luma_global");
                        res.Verified = true;
                    }

                    if (before.LocalGrid32 != null && before.LocalRect.HasValue)
                    {
                        var afterLocal = VisionEngine.ComputeLumaGrid32(afterFrame, before.LocalRect);
                        var (lDiff, lCells, _) = VisionEngine.CompareLumaGrid32(before.LocalGrid32, afterLocal, minLumaDelta: 12);
                        res.LocalLumaDiff = lDiff;
                        res.LocalChangedCells = lCells;
                        if (lCells >= 12)
                        {
                            res.Channels.Add("gpu_luma_local");
                            res.Verified = true;
                        }
                    }
                }
            }

            return res;
        }

        private object? BuildPostActionDiffIfRequested(IntPtr hwnd, int settleMs, bool returnDiff, string? captureDir)
        {
            if (!returnDiff) return null;
            if (settleMs > 0) System.Threading.Thread.Sleep(Math.Clamp(settleMs, 20, 3000));
            if (!Win32Input.IsWindow(hwnd)) return new { windowClosed = true };
            try
            {
                var dir = string.IsNullOrWhiteSpace(captureDir)
                    ? System.IO.Path.Combine(AppContext.BaseDirectory, "state", "captures")
                    : captureDir;
                return GetWindowState(hwnd, dir, maxDepth: 6, maxNodes: 250, interactiveOnly: true, budgetMs: 1200, includeDialogs: true, includeScreenshot: false, diffOnly: true, baseline: null, forceRefresh: true);
            }
            catch (Exception ex)
            {
                return new { error = ex.Message };
            }
        }

        private void RecordRecipeStepIfActive(
            string op, string procName, string winClass, NodeSnapshot? snap, TargetDescriptor? desc, string routeTag,
            string? text = null, string? keys = null, string button = "left", int clicks = 1, bool clearFirst = false,
            bool verifyEffect = false, bool selfHeal = true)
        {
            if (!_recipeEngine.IsRecording) return;
            _recipeEngine.RecordObservedStep(new SemanticRecipeStep
            {
                Op = op,
                ProcessName = procName,
                WindowClass = winClass,
                Role = snap?.Role,
                Name = snap?.Name,
                AutomationId = snap?.AutomationId,
                AncestorFingerprint = desc?.AncestorFingerprint != null ? new List<string>(desc.AncestorFingerprint) : new List<string>(),
                PreferredRoute = routeTag,
                Text = text,
                Keys = keys,
                Button = button,
                Clicks = clicks,
                ClearFirst = clearFirst,
                VerifyEffect = verifyEffect,
                SelfHeal = selfHeal
            });
        }

        public sealed class ResolvedTargetResult
        {
            public IUIAutomationElement? Element { get; init; }
            public NodeSnapshot Snapshot { get; init; } = new NodeSnapshot();
            public TargetDescriptor? Descriptor { get; init; }
            public object ResolutionMeta { get; init; } = new { mode = "exact-locator", confidence = 1.0, candidateCount = 1, targetChanged = false };
        }

        private ResolvedTargetResult ResolveTarget(IntPtr hwnd, int? nodeId, string? targetHandle, string? observationId, bool allowRebind)
        {
            WindowCache? cache;
            GetWindowThreadProcessId(hwnd, out var curPid);
            lock (_cacheLock)
            {
                _windowCaches.TryGetValue(hwnd.ToInt64(), out cache);
            }

            if (cache == null)
                throw new CuaException("TREE_NOT_CAPTURED", $"No cached UIA tree for window {hwnd.ToInt64()}. Call win.state() or win.tree() first.");

            // Fail-closed stale observation check when caller explicitly binds an observationId
            if (!string.IsNullOrWhiteSpace(observationId))
            {
                bool obsMismatch = !string.Equals(cache.ObservationId, observationId, StringComparison.Ordinal);
                bool obsExpired = DateTime.UtcNow > cache.ExpiresAtUtc;
                bool pidChanged = cache.Pid != 0 && cache.Pid != curPid;
                if (obsMismatch || obsExpired || pidChanged)
                {
                    if (!allowRebind)
                    {
                        throw new CuaException("STALE_OBSERVATION", $"Observation '{observationId}' is stale or expired; re-observe before acting.", new { expected = observationId, current = cache.ObservationId, expired = obsExpired, pidChanged });
                    }
                }
            }

            TargetDescriptor? expectedDesc = null;
            NodeSnapshot? cachedSnap = null;
            IUIAutomationElement? cachedEl = null;

            lock (_cacheLock)
            {
                if (!string.IsNullOrWhiteSpace(targetHandle) && cache.DescriptorsByHandle.TryGetValue(targetHandle, out var hd))
                {
                    expectedDesc = hd;
                    cache.SnapshotMap.TryGetValue(hd.NodeId, out cachedSnap);
                    cache.Elements.TryGetValue(hd.NodeId, out cachedEl);
                }
                else if (nodeId.HasValue && cache.SnapshotMap.TryGetValue(nodeId.Value, out cachedSnap))
                {
                    cache.DescriptorsByNodeId.TryGetValue(nodeId.Value, out expectedDesc);
                    cache.Elements.TryGetValue(nodeId.Value, out cachedEl);
                }
            }

            bool needRebind = cachedSnap == null || (!string.IsNullOrWhiteSpace(observationId) && (DateTime.UtcNow > cache.ExpiresAtUtc || !string.Equals(cache.ObservationId, observationId, StringComparison.Ordinal)));
            if (!needRebind && cachedSnap != null)
            {
                return new ResolvedTargetResult
                {
                    Element = cachedEl,
                    Snapshot = cachedSnap,
                    Descriptor = expectedDesc,
                    ResolutionMeta = new { mode = "exact-locator", confidence = 1.0, candidateCount = 1, targetChanged = false }
                };
            }

            if (!allowRebind || expectedDesc == null)
            {
                if (!string.IsNullOrWhiteSpace(observationId))
                    throw new CuaException("STALE_OBSERVATION", $"Observation '{observationId}' is stale; re-observe before acting.");
                throw new CuaException("NODE_NOT_FOUND", $"Target node #{nodeId?.ToString() ?? targetHandle ?? "?"} not found in cached tree for window {hwnd.ToInt64()}.");
            }

            // 3-Tier Deterministic Fail-Closed Rebind inside the SAME PID + SAME HWND
            var rebound = ResolveBySemanticDescriptor(hwnd, expectedDesc.Role, expectedDesc.Name, expectedDesc.AutomationId, expectedDesc.AncestorFingerprint, expectedNodeId: expectedDesc.NodeId);
            return new ResolvedTargetResult
            {
                Element = rebound.Element,
                Snapshot = rebound.Snapshot,
                Descriptor = rebound.Descriptor,
                ResolutionMeta = rebound.Resolution
            };
        }

        public (int NodeId, IUIAutomationElement? Element, NodeSnapshot Snapshot, TargetDescriptor? Descriptor, object Resolution) ResolveBySemanticDescriptor(
            IntPtr hwnd,
            string? role,
            string? name,
            string? automationId,
            List<string>? ancestorFingerprint,
            int? expectedNodeId = null)
        {
            // Force a fresh tree capture of this exact HWND
            GetTree(hwnd, maxDepth: 6, maxNodes: 300, interactiveOnly: false, budgetMs: 1800);
            if (!TryGetWindowCache(hwnd.ToInt64(), out var fresh))
                throw new CuaException("TREE_NOT_CAPTURED", $"Failed to re-observe window {hwnd.ToInt64()} during deterministic rebind.");

            string normName = NormalizeSemanticText(name);
            string aid = (automationId ?? string.Empty).Trim();
            string roleNorm = (role ?? string.Empty).Trim();

            if (string.IsNullOrEmpty(roleNorm) && string.IsNullOrEmpty(normName) && string.IsNullOrEmpty(aid))
                throw new CuaException("INVALID_ARGUMENT", "At least one of role, name, or automationId must be provided.");

            // Tier 1: Exact locator (same nodeId + same role + same name/aid; requires at least name or aid to guard against layout swap)
            if (expectedNodeId.HasValue && (!string.IsNullOrEmpty(aid) || !string.IsNullOrEmpty(normName)) &&
                fresh.DescriptorsByNodeId.TryGetValue(expectedNodeId.Value, out var exactDesc) &&
                fresh.SnapshotMap.TryGetValue(expectedNodeId.Value, out var exactSnap))
            {
                bool roleOk = string.IsNullOrEmpty(roleNorm) || string.Equals(exactDesc.Role, roleNorm, StringComparison.OrdinalIgnoreCase);
                bool aidOk = string.IsNullOrEmpty(aid) || string.Equals(exactDesc.AutomationId, aid, StringComparison.OrdinalIgnoreCase);
                bool nameOk = string.IsNullOrEmpty(normName) || string.Equals(exactDesc.NormalizedName, normName, StringComparison.Ordinal);
                if (roleOk && aidOk && nameOk)
                {
                    fresh.Elements.TryGetValue(exactSnap.Id, out var el1);
                    return (exactSnap.Id, el1, exactSnap, exactDesc, new { mode = "exact-locator", confidence = 1.0, candidateCount = 1, targetChanged = false });
                }
            }

            // Tier 2: Unique native AutomationId inside same window
            if (!string.IsNullOrEmpty(aid))
            {
                var aidMatches = fresh.DescriptorsByNodeId.Values
                    .Where(d => string.Equals(d.AutomationId, aid, StringComparison.OrdinalIgnoreCase) &&
                                (string.IsNullOrEmpty(roleNorm) || string.Equals(d.Role, roleNorm, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                if (aidMatches.Count == 1)
                {
                    var d = aidMatches[0];
                    var s = fresh.SnapshotMap[d.NodeId];
                    fresh.Elements.TryGetValue(d.NodeId, out var el2);
                    return (d.NodeId, el2, s, d, new { mode = "native-identifier", confidence = 0.95, candidateCount = 1, targetChanged = expectedNodeId.HasValue && d.NodeId != expectedNodeId.Value });
                }
                if (aidMatches.Count > 1)
                {
                    throw new CuaException("AMBIGUOUS_TARGET", $"Native AutomationId '{aid}' matched {aidMatches.Count} controls; refusing ambiguous rebind.", new { candidateCount = aidMatches.Count, automationId = aid });
                }
                // Fail-closed: if caller specified automationId with NO semantic name, do NOT fall through to match arbitrary controls by role alone!
                if (string.IsNullOrEmpty(normName))
                {
                    throw new CuaException("REBIND_FAILED", $"Native AutomationId '{aid}' matched 0 controls in window {hwnd.ToInt64()}.", new { automationId = aid, role = roleNorm });
                }
            }

            // Tier 3: Unique semantic identity (Role + NormalizedName + AncestorFingerprint)
            var semMatches = fresh.DescriptorsByNodeId.Values
                .Where(d => (string.IsNullOrEmpty(roleNorm) || string.Equals(d.Role, roleNorm, StringComparison.OrdinalIgnoreCase)) &&
                            (string.IsNullOrEmpty(normName) || string.Equals(d.NormalizedName, normName, StringComparison.Ordinal)))
                .ToList();

            if (semMatches.Count > 0 && ancestorFingerprint != null && ancestorFingerprint.Count > 0)
            {
                var ancFiltered = semMatches.Where(d => d.AncestorFingerprint.SequenceEqual(ancestorFingerprint, StringComparer.Ordinal)).ToList();
                if (ancFiltered.Count > 0) semMatches = ancFiltered;
            }

            if (semMatches.Count == 1)
            {
                var d = semMatches[0];
                var s = fresh.SnapshotMap[d.NodeId];
                fresh.Elements.TryGetValue(d.NodeId, out var el3);
                return (d.NodeId, el3, s, d, new { mode = "semantic-rebind", confidence = 0.85, candidateCount = 1, targetChanged = expectedNodeId.HasValue && d.NodeId != expectedNodeId.Value });
            }
            if (semMatches.Count > 1)
            {
                throw new CuaException("AMBIGUOUS_TARGET", $"Semantic descriptor (role='{roleNorm}', name='{name ?? ""}') matched {semMatches.Count} controls; refusing ambiguous rebind.", new { candidateCount = semMatches.Count, role = roleNorm, name });
            }
            throw new CuaException("REBIND_FAILED", $"Could not rebind target (role='{roleNorm}', name='{name ?? ""}', aid='{aid}') in window {hwnd.ToInt64()}.");
        }

        /// <summary>
        /// Single-RPC closed-loop semantic verb: Resolve (3-tier) -> Act -> Causal Verify/Self-Heal -> PostDiff.
        /// Collapses 4-5 LLM turns into 1 atomic round-trip.
        /// </summary>
        public object ActSemantic(
            IntPtr hwnd,
            string op,
            string? role,
            string? name,
            string? automationId,
            string? text,
            string? keys,
            bool verifyEffect,
            bool selfHeal,
            int settleMs,
            bool returnDiff,
            string captureDir)
        {
            _guard.ThrowIfStopped();
            var normOp = (op ?? string.Empty).Trim().ToLowerInvariant();
            if (normOp is not ("click" or "set_value" or "setvalue" or "type" or "type_text" or "send_keys"))
                throw new CuaException("UNSUPPORTED_OP", $"Unsupported semantic act op '{op}'. Supported: click, set_value, type_text, send_keys.");

            try
            {
                var resolved = ResolveBySemanticDescriptor(hwnd, role, name, automationId, null);
                object actionResult = normOp switch
                {
                    "set_value" or "setvalue" => SetValue(hwnd, resolved.NodeId, text ?? string.Empty, verify: true, allowRebind: true, settleMs: settleMs, returnDiff: returnDiff, captureDir: captureDir),
                    "type" or "type_text" => TypeText(hwnd, resolved.NodeId, text ?? string.Empty, clearFirst: false, mode: "auto", allowRebind: true, settleMs: settleMs, returnDiff: returnDiff, captureDir: captureDir),
                    "send_keys" => SendKeys(hwnd, resolved.NodeId, keys ?? string.Empty),
                    _ => Click(hwnd, resolved.NodeId, null, null, "left", 1, "auto", force: false, allowRebind: true, verifyEffect: verifyEffect, selfHeal: selfHeal, settleMs: settleMs, returnDiff: returnDiff, captureDir: captureDir)
                };

                return new
                {
                    ok = true,
                    op = normOp,
                    semanticResolution = resolved.Resolution,
                    action = actionResult,
                    steered = _guard.DrainSteerDirectives()
                };
            }
            catch (CuaException cex) when (cex.Code == "REBIND_FAILED" && normOp == "click" && !string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(automationId))
            {
                // Tier 4 Auto-OCR Text Grounding for zero-UIA apps (WeChat 4.0 Qt, AutoCAD, Canvas, RDP)
                if (_nativeOcr.IsAvailable)
                {
                    try
                    {
                        var ocrHit = ClickTextInWindow(hwnd, name!, isRegex: false, occurrence: 0, button: "left", clicks: 1, rx: null, ry: null, rw: null, rh: null, lang: null);
                        return new
                        {
                            ok = true,
                            op = normOp,
                            semanticResolution = new { mode = "ocr-tier4-grounding", confidence = 0.78, query = name },
                            action = ocrHit,
                            steered = _guard.DrainSteerDirectives()
                        };
                    }
                    catch (CuaException ocrEx) when (ocrEx.Code == "TEXT_NOT_FOUND" && _grounder.IsConfigured)
                    {
                        // Fall through to Tier-5 Local Visual Grounder for pure icon / canvas targets
                    }
                }

                // Tier 5 Pluggable Local Visual Grounder (GUI-Actor-7B / UI-TARS-2-7B via Ollama / vLLM)
                if (_grounder.IsConfigured)
                {
                    var gHit = GroundVisual(hwnd, name!, clickAfter: true, button: "left", clicks: 1, captureDir: captureDir);
                    bool foundVisual = gHit.GetType().GetProperty("found")?.GetValue(gHit) is bool b && b;
                    if (foundVisual)
                    {
                        return new
                        {
                            ok = true,
                            op = normOp,
                            semanticResolution = new { mode = "local-grounder-tier5", query = name },
                            action = gHit,
                            steered = _guard.DrainSteerDirectives()
                        };
                    }
                }
                throw;
            }
        }

        // =========================================================================
        // WinCUA v6.0 In-Process Native WinRT OCR, Continuous Gestures, Coach,
        // HyperExecutor Burst Pipeline & Parallel Multi-Window Execution
        // =========================================================================

        public object OcrWindow(IntPtr hwnd, int? rx, int? ry, int? rw, int? rh, string? lang)
        {
            _guard.ThrowIfStopped();
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            var frame = TryCaptureFrameWithFallback(hwnd, waitNewFrameMs: 24);
            if (frame == null || frame.Width <= 0 || frame.Height <= 0)
                throw new CuaException("CAPTURE_FAILED", $"Failed to capture frame for OCR on window {hwnd.ToInt64()}.");

            System.Drawing.Rectangle? crop = null;
            if (rx.HasValue || ry.HasValue || rw.HasValue || rh.HasValue)
            {
                int cx = Math.Clamp(rx ?? 0, 0, Math.Max(0, frame.Width - 1));
                int cy = Math.Clamp(ry ?? 0, 0, Math.Max(0, frame.Height - 1));
                int cw = Math.Clamp(rw ?? (frame.Width - cx), 1, Math.Max(1, frame.Width - cx));
                int ch = Math.Clamp(rh ?? (frame.Height - cy), 1, Math.Max(1, frame.Height - cy));
                crop = new System.Drawing.Rectangle(cx, cy, cw, ch);
            }

            var res = _nativeOcr.RecognizeBgra(frame.Bgra, frame.Width, frame.Height, crop, lang);
            return new
            {
                ok = res.Ok,
                engine = res.Engine,
                frameSource = frame.Engine,
                language = res.Language,
                elapsedMs = res.ElapsedMs,
                text = res.Text,
                lineCount = res.Lines.Count,
                lines = res.Lines,
                error = res.Error
            };
        }

        public object FindTextInWindow(IntPtr hwnd, string query, bool isRegex, int? rx, int? ry, int? rw, int? rh, string? lang)
        {
            _guard.ThrowIfStopped();
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            var frame = TryCaptureFrameWithFallback(hwnd, waitNewFrameMs: 24);
            if (frame == null || frame.Width <= 0 || frame.Height <= 0)
                throw new CuaException("CAPTURE_FAILED", $"Failed to capture frame on window {hwnd.ToInt64()}.");

            System.Drawing.Rectangle? crop = null;
            if (rx.HasValue || ry.HasValue || rw.HasValue || rh.HasValue)
            {
                int cx = Math.Clamp(rx ?? 0, 0, Math.Max(0, frame.Width - 1));
                int cy = Math.Clamp(ry ?? 0, 0, Math.Max(0, frame.Height - 1));
                int cw = Math.Clamp(rw ?? (frame.Width - cx), 1, Math.Max(1, frame.Width - cx));
                int ch = Math.Clamp(rh ?? (frame.Height - cy), 1, Math.Max(1, frame.Height - cy));
                crop = new System.Drawing.Rectangle(cx, cy, cw, ch);
            }

            var res = _nativeOcr.RecognizeBgra(frame.Bgra, frame.Width, frame.Height, crop, lang);
            var hits = NativeOcrEngine.MatchLines(res, query, isRegex);
            return new
            {
                ok = res.Ok,
                found = hits.Count > 0,
                count = hits.Count,
                query,
                elapsedMs = res.ElapsedMs,
                matches = hits,
                error = res.Error
            };
        }

        public object ClickTextInWindow(IntPtr hwnd, string query, bool isRegex, int occurrence, string button, int clicks, int? rx, int? ry, int? rw, int? rh, string? lang)
        {
            _guard.ThrowIfStopped();
            var frame = TryCaptureFrameWithFallback(hwnd, waitNewFrameMs: 24);
            if (frame == null || frame.Width <= 0 || frame.Height <= 0)
                throw new CuaException("CAPTURE_FAILED", $"Failed to capture frame on window {hwnd.ToInt64()}.");

            System.Drawing.Rectangle? crop = null;
            if (rx.HasValue || ry.HasValue || rw.HasValue || rh.HasValue)
            {
                int cx = Math.Clamp(rx ?? 0, 0, Math.Max(0, frame.Width - 1));
                int cy = Math.Clamp(ry ?? 0, 0, Math.Max(0, frame.Height - 1));
                int cw = Math.Clamp(rw ?? (frame.Width - cx), 1, Math.Max(1, frame.Width - cx));
                int ch = Math.Clamp(rh ?? (frame.Height - cy), 1, Math.Max(1, frame.Height - cy));
                crop = new System.Drawing.Rectangle(cx, cy, cw, ch);
            }

            var ocr = _nativeOcr.RecognizeBgra(frame.Bgra, frame.Width, frame.Height, crop, lang);
            var hits = NativeOcrEngine.MatchLines(ocr, query, isRegex);
            if (hits.Count == 0)
                throw new CuaException("TEXT_NOT_FOUND", $"Text '{query}' not found via native RAM OCR in window {hwnd.ToInt64()}.", new { ocrElapsedMs = ocr.ElapsedMs, sampleText = ocr.Text.Length > 200 ? ocr.Text[..200] : ocr.Text });

            int idx = Math.Clamp(occurrence, 0, hits.Count - 1);
            var hit = hits[idx];
            var clickRes = Click(hwnd, null, hit.CenterX, hit.CenterY, button, clicks, mode: "auto", force: true, allowRebind: false, verifyEffect: false, selfHeal: false);
            return new
            {
                ok = true,
                query,
                matchedText = hit.Text,
                rect = new { x = hit.X, y = hit.Y, width = hit.Width, height = hit.Height },
                clickPoint = new { x = hit.CenterX, y = hit.CenterY },
                ocrElapsedMs = ocr.ElapsedMs,
                click = clickRes
            };
        }

        public object WaitTextInWindow(IntPtr hwnd, string query, bool isRegex, int timeoutMs, int intervalMs, int? rx, int? ry, int? rw, int? rh, string? lang)
        {
            var sw = Stopwatch.StartNew();
            int limit = Math.Clamp(timeoutMs <= 0 ? 8000 : timeoutMs, 100, 180000);
            int step = Math.Clamp(intervalMs <= 0 ? 120 : intervalMs, 30, 2000);
            while (sw.ElapsedMilliseconds < limit)
            {
                _guard.ThrowIfStopped();
                var frame = TryCaptureFrameWithFallback(hwnd, waitNewFrameMs: 20);
                if (frame != null && frame.Width > 0 && frame.Height > 0)
                {
                    System.Drawing.Rectangle? crop = null;
                    if (rx.HasValue || ry.HasValue || rw.HasValue || rh.HasValue)
                    {
                        int cx = Math.Clamp(rx ?? 0, 0, Math.Max(0, frame.Width - 1));
                        int cy = Math.Clamp(ry ?? 0, 0, Math.Max(0, frame.Height - 1));
                        int cw = Math.Clamp(rw ?? (frame.Width - cx), 1, Math.Max(1, frame.Width - cx));
                        int ch = Math.Clamp(rh ?? (frame.Height - cy), 1, Math.Max(1, frame.Height - cy));
                        crop = new System.Drawing.Rectangle(cx, cy, cw, ch);
                    }
                    var ocr = _nativeOcr.RecognizeBgra(frame.Bgra, frame.Width, frame.Height, crop, lang);
                    var hits = NativeOcrEngine.MatchLines(ocr, query, isRegex);
                    if (hits.Count > 0)
                    {
                        return new { ok = true, found = true, query, elapsedMs = sw.ElapsedMilliseconds, count = hits.Count, matches = hits };
                    }
                }
                System.Threading.Thread.Sleep(Math.Min(step, Math.Max(10, limit - (int)sw.ElapsedMilliseconds)));
            }
            return new { ok = true, found = false, query, elapsedMs = sw.ElapsedMilliseconds };
        }

        private (int sx, int sy) ToScreenPoint(IntPtr hwnd, int x, int y)
        {
            if (hwnd != IntPtr.Zero && Win32Input.GetWindowBounds(hwnd, out var wr))
                return (wr.Left + x, wr.Top + y);
            return (x, y);
        }

        public object Hover(IntPtr hwnd, int? nodeId, int? x, int? y, int durationMs = 0)
        {
            _guard.ThrowIfStopped();
            int rx, ry;
            if (nodeId.HasValue)
            {
                var (_, snap) = ResolveCachedNode(hwnd, nodeId.Value);
                rx = snap.Rect.X + snap.Rect.Width / 2;
                ry = snap.Rect.Y + snap.Rect.Height / 2;
            }
            else if (x.HasValue && y.HasValue)
            {
                rx = x.Value; ry = y.Value;
            }
            else throw new CuaException("INVALID_ARGUMENT", "hover requires nodeId or x/y.");

            var (sx, sy) = ToScreenPoint(hwnd, rx, ry);
            _hud.FlashAction(hwnd, new System.Drawing.Rectangle(rx - 10, ry - 10, 20, 20), "悬停");
            return Win32Input.HoverScreen(sx, sy, durationMs, _guard.BatchToken);
        }

        public object Drag(IntPtr hwnd, int x1, int y1, int x2, int y2, string button = "left", int steps = 16, int durationMs = 220)
        {
            _guard.ThrowIfStopped();
            var (sx1, sy1) = ToScreenPoint(hwnd, x1, y1);
            var (sx2, sy2) = ToScreenPoint(hwnd, x2, y2);
            if (_guard.Speed.Name == "hyper") { steps = Math.Min(steps, 6); durationMs = Math.Min(durationMs, 40); }
            _hud.FlashAction(hwnd, new System.Drawing.Rectangle(x2 - 12, y2 - 12, 24, 24), "拖拽");
            return Win32Input.DragPathScreen(new List<(int, int)> { (sx1, sy1), (sx2, sy2) }, button, steps, durationMs, _guard.BatchToken);
        }

        public object DragPath(IntPtr hwnd, List<(int x, int y)> relPoints, string button = "left", int stepsPerSegment = 12, int durationMs = 300)
        {
            _guard.ThrowIfStopped();
            var screenPts = relPoints.Select(p => ToScreenPoint(hwnd, p.x, p.y)).ToList();
            return Win32Input.DragPathScreen(screenPts, button, stepsPerSegment, durationMs, _guard.BatchToken);
        }

        public object MouseButtonState(IntPtr hwnd, int x, int y, string button, bool down)
        {
            _guard.ThrowIfStopped();
            var (sx, sy) = ToScreenPoint(hwnd, x, y);
            return down ? Win32Input.MouseDownScreen(sx, sy, button) : Win32Input.MouseUpScreen(sx, sy, button);
        }

        public object KeyState(string key, bool down)
        {
            _guard.ThrowIfStopped();
            return Win32Input.KeyStateAction(key, down);
        }

        public object HoldKey(string key, int durationMs)
        {
            _guard.ThrowIfStopped();
            return Win32Input.HoldKeyAction(key, durationMs, _guard.BatchToken);
        }

        public object Zoom(IntPtr hwnd, int x, int y, int deltaSteps)
        {
            _guard.ThrowIfStopped();
            var (sx, sy) = ToScreenPoint(hwnd, x, y);
            return Win32Input.ZoomAtScreen(sx, sy, deltaSteps);
        }

        public object CoachAnnotate(
            IntPtr hwnd,
            List<(string? id, string? role, string? name, string? automationId, int? x, int? y, int? width, int? height, string? shape, string? label, string? stepBadge, string? accentColor, string? bgColor, string? textColor, int ttlMs)> rawItems,
            bool clearExisting)
        {
            var resolved = new List<CoachAnnotationItem>();
            foreach (var it in rawItems)
            {
                System.Drawing.Rectangle rect;
                if (it.x.HasValue && it.y.HasValue)
                {
                    rect = new System.Drawing.Rectangle(it.x.Value, it.y.Value, Math.Max(20, it.width ?? 64), Math.Max(20, it.height ?? 36));
                }
                else if (hwnd != IntPtr.Zero && (!string.IsNullOrWhiteSpace(it.name) || !string.IsNullOrWhiteSpace(it.automationId) || !string.IsNullOrWhiteSpace(it.role)))
                {
                    try
                    {
                        var found = ResolveBySemanticDescriptor(hwnd, it.role, it.name, it.automationId, null);
                        rect = new System.Drawing.Rectangle(found.Snapshot.Rect.X, found.Snapshot.Rect.Y, Math.Max(20, found.Snapshot.Rect.Width), Math.Max(20, found.Snapshot.Rect.Height));
                    }
                    catch
                    {
                        // Fallback to Native RAM OCR text match
                        var frame = TryCaptureFrameWithFallback(hwnd, 20);
                        if (frame != null && !string.IsNullOrWhiteSpace(it.name))
                        {
                            var ocr = _nativeOcr.RecognizeBgra(frame.Bgra, frame.Width, frame.Height);
                            var hits = NativeOcrEngine.MatchLines(ocr, it.name!, false);
                            if (hits.Count > 0)
                                rect = new System.Drawing.Rectangle(hits[0].X - 4, hits[0].Y - 4, hits[0].Width + 8, hits[0].Height + 8);
                            else
                                continue;
                        }
                        else continue;
                    }
                }
                else continue;

                resolved.Add(new CoachAnnotationItem
                {
                    Id = it.id ?? Guid.NewGuid().ToString("N")[..8],
                    Hwnd = hwnd,
                    Rect = rect,
                    Shape = string.IsNullOrWhiteSpace(it.shape) ? "circle" : it.shape!,
                    Label = it.label ?? it.name ?? string.Empty,
                    StepBadge = it.stepBadge,
                    AccentColor = OverlayHud.ParseHexColor(it.accentColor, System.Drawing.Color.FromArgb(6, 182, 212)),
                    BgColor = OverlayHud.ParseHexColor(it.bgColor, System.Drawing.Color.FromArgb(15, 23, 42)),
                    TextColor = OverlayHud.ParseHexColor(it.textColor, System.Drawing.Color.White),
                    TtlMs = it.ttlMs > 0 ? Math.Clamp(it.ttlMs, 500, 300000) : 20000
                });
            }

            var hudRes = _hud.ShowCoachAnnotations(resolved, clearExisting);
            return new
            {
                ok = true,
                hwnd = hwnd.ToInt64(),
                resolvedCount = resolved.Count,
                items = resolved.Select(r => new { id = r.Id, shape = r.Shape, label = r.Label, rect = new { x = r.Rect.X, y = r.Rect.Y, width = r.Rect.Width, height = r.Rect.Height } }).ToArray(),
                hud = hudRes
            };
        }

        public object CoachWaitUserClick(IntPtr hwnd, System.Drawing.Rectangle relRect, int timeoutMs = 30000, bool clearOnClick = true)
        {
            var sw = Stopwatch.StartNew();
            int limit = Math.Clamp(timeoutMs <= 0 ? 30000 : timeoutMs, 500, 300000);
            long baseDirty = hwnd != IntPtr.Zero ? _watcher.GetWindowDirtyGen(hwnd) : 0;
            bool wasDown = (GetAsyncKeyState(0x01) & 0x8000) != 0;

            while (sw.ElapsedMilliseconds < limit)
            {
                _guard.ThrowIfStopped();
                bool down = (GetAsyncKeyState(0x01) & 0x8000) != 0;
                if (down && !wasDown)
                {
                    var (cx, cy, _) = Win32Input.GetCursorScreenAndWindow();
                    System.Drawing.Rectangle sr = relRect;
                    if (hwnd != IntPtr.Zero && Win32Input.GetWindowBounds(hwnd, out var wr))
                        sr = new System.Drawing.Rectangle(wr.Left + relRect.X - 10, wr.Top + relRect.Y - 10, relRect.Width + 20, relRect.Height + 20);
                    if (sr.Contains(cx, cy))
                    {
                        if (clearOnClick) _hud.ClearCoachAnnotations();
                        return new { ok = true, clicked = true, reason = "cursor_hit", screenPoint = new { x = cx, y = cy }, elapsedMs = sw.ElapsedMilliseconds };
                    }
                }
                wasDown = down;

                if (hwnd != IntPtr.Zero && _watcher.GetWindowDirtyGen(hwnd) != baseDirty && sw.ElapsedMilliseconds > 250)
                {
                    if (clearOnClick) _hud.ClearCoachAnnotations();
                    return new { ok = true, clicked = true, reason = "uia_dirty", elapsedMs = sw.ElapsedMilliseconds };
                }
                System.Threading.Thread.Sleep(20);
            }
            return new { ok = true, clicked = false, reason = "timeout", elapsedMs = sw.ElapsedMilliseconds };
        }

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private (IUIAutomationElement? el, NodeSnapshot snap) ResolveCachedNode(IntPtr hwnd, int nodeId)
        {
            lock (_cacheLock)
            {
                if (!_windowCaches.TryGetValue(hwnd.ToInt64(), out var cache))
                    throw new CuaException("TREE_NOT_CAPTURED", $"No cached UIA tree for window {hwnd.ToInt64()}. Call win.tree() or win.inspectDialog() first.");
                if (!cache.SnapshotMap.TryGetValue(nodeId, out var snap))
                    throw new CuaException("NODE_NOT_FOUND", $"Node #{nodeId} not found in cached tree for window {hwnd.ToInt64()}.");
                cache.Elements.TryGetValue(nodeId, out var el);
                return (el, snap);
            }
        }

        private static IntPtr ResolveNodeTargetHwnd(IntPtr rootHwnd, NodeSnapshot snap)
        {
            if (snap.NativeHwnd != 0 && Win32Input.IsWindow(new IntPtr(snap.NativeHwnd)))
                return new IntPtr(snap.NativeHwnd);
            if (snap.Rect.Width > 0 && snap.Rect.Height > 0)
            {
                int cx = snap.Rect.X + snap.Rect.Width / 2;
                int cy = snap.Rect.Y + snap.Rect.Height / 2;
                return Win32Input.ResolveChildAtWindowRelativePoint(rootHwnd, cx, cy, out _, out _);
            }
            return rootHwnd;
        }

        private static string ResolveRealProcessName(IntPtr hwnd, out uint realPid)
        {
            GetWindowThreadProcessId(hwnd, out var topPid);
            realPid = topPid;
            var topProc = SafetyGuard.GetProcessNameForWindow(hwnd);
            if (!string.Equals(topProc, "applicationframehost.exe", StringComparison.OrdinalIgnoreCase))
                return topProc;

            uint foundPid = 0;
            string? foundProc = null;
            EnumChildWindows(hwnd, (child, _) =>
            {
                GetWindowThreadProcessId(child, out var childPid);
                if (childPid != 0 && childPid != topPid)
                {
                    foundPid = childPid;
                    foundProc = SafetyGuard.GetProcessNameForWindow(child);
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            if (foundPid != 0 && !string.IsNullOrEmpty(foundProc))
            {
                realPid = foundPid;
                return foundProc;
            }
            return topProc;
        }

        private static string TrimForDisplay(string text, int maxLen)
        {
            var clean = text.Replace("\r", "").Replace("\n", "\\n");
            return clean.Length <= maxLen ? clean : clean.Substring(0, maxLen) + "...";
        }

        private const uint GW_OWNER = 4;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    }
}

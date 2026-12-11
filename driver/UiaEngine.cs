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

    public sealed class WindowCache
    {
        public Dictionary<int, IUIAutomationElement> Elements { get; } = new Dictionary<int, IUIAutomationElement>();
        public Dictionary<int, NodeSnapshot> SnapshotMap { get; } = new Dictionary<int, NodeSnapshot>();
        public List<NodeSnapshot> Snapshots { get; } = new List<NodeSnapshot>();
        public Dictionary<string, string> StateFingerprints { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public Win32Input.RECT WindowRect { get; set; }
        public DateTime CapturedAtUtc { get; set; }
    }

    public sealed class UiaEngine : IDisposable
    {
        private readonly SafetyGuard _guard;
        private readonly OverlayHud _hud;
        private readonly Uia3Engine _uia3;
        private readonly GpuCaptureEngine _gpu;
        private readonly DialogWatcher _watcher;
        private readonly Dictionary<long, WindowCache> _windowCaches = new Dictionary<long, WindowCache>();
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

        public UiaEngine(SafetyGuard guard, OverlayHud hud)
        {
            _guard = guard;
            _hud = hud;
            _uia3 = new Uia3Engine();
            _gpu = new GpuCaptureEngine();
            _watcher = new DialogWatcher(guard, hud, _uia3, _gpu);
        }

        public bool IsUia3Active => _uia3.IsUia3;
        public bool IsGpuCaptureActive => _gpu.IsAvailable;
        public string GpuCaptureStatus => _gpu.StatusSummary;
        public GpuCaptureEngine Gpu => _gpu;
        public DialogWatcher Watcher => _watcher;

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
                var s = new NodeSnapshot
                {
                    Id = nextId++,
                    ParentId = 1,
                    Depth = 1,
                    Role = c.Role,
                    Name = c.Name,
                    AutomationId = c.CtrlId > 0 ? c.CtrlId.ToString() : string.Empty,
                    ClassName = c.ClassName,
                    Value = string.Equals(c.Role, "Edit", StringComparison.OrdinalIgnoreCase) ? c.RawText : null,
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
                nodeCount = cache.Snapshots.Count,
                truncated,
                budgetExceeded,
                engineMode,
                elapsedMs,
                textTree = BuildTextTree(cache.Snapshots),
                nodes = cache.Snapshots
            };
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
        /// Single-call aggregated window observation (inspired by & surpassing trycua/cua get_window_state):
        /// returns window meta + O(1)/event-hot dialogs + fast UIA3 interactive tree (with optional incremental diffOnly) + optional screenshot.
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
            HashSet<long>? baseline)
        {
            var sw = Stopwatch.StartNew();
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            if (!Win32Input.IsWindow(hwnd))
                throw new CuaException("WINDOW_NOT_FOUND", $"Window handle {hwnd.ToInt64()} does not exist.");

            var info = GetWindowInfo(hwnd);
            List<object>? dialogs = includeDialogs ? FindDialogs(hwnd, baseline) : null;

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
                shot = Screenshot(hwnd, captureDir, null, null, null, null, maxWidth: 1280, includeBase64: true, annotate: false);
            }

            bool usedDiff = diffOnly && prevFingerprints != null;
            var outNodes = usedDiff ? changedNodes : cache.Snapshots;
            return new
            {
                elapsedMs = sw.ElapsedMilliseconds,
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

        public object Click(IntPtr hwnd, int? nodeId, int? x, int? y, string button, int clicks, string mode, bool force = false)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);

            if (nodeId.HasValue)
            {
                var (el, snap) = ResolveCachedNode(hwnd, nodeId.Value);
                _guard.EnsureNotDangerousAction(snap.Name, Win32Input.GetWindowTitleFast(hwnd), force);
                var labelAction = string.Equals(snap.Role, "CheckBox", StringComparison.OrdinalIgnoreCase) ? "☑ 勾选" :
                                  string.Equals(snap.Role, "ListItem", StringComparison.OrdinalIgnoreCase) ? "☰ 选中" : "● 点击";
                var labelText = string.IsNullOrEmpty(snap.Name) ? $"{labelAction} #{nodeId.Value}" : $"{labelAction} \"{TrimForDisplay(snap.Name, 16)}\"";
                _hud.FlashAction(hwnd, new System.Drawing.Rectangle(snap.Rect.X, snap.Rect.Y, snap.Rect.Width, snap.Rect.Height), labelText, System.Drawing.Color.FromArgb(56, 189, 248));

                if (string.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(button, "left", StringComparison.OrdinalIgnoreCase) &&
                    clicks == 1)
                {
                    // L0 Fast-Path: Native Win32/WinForms Button/CheckBox/RadioButton via non-blocking WM_COMMAND/BM_CLICK (<0.1ms!)
                    if (ButtonLikeRoles.Contains(snap.Role) && snap.NativeHwnd != 0 && snap.NativeHwnd != hwnd.ToInt64())
                    {
                        if (Win32Input.BackgroundButtonClick(new IntPtr(snap.NativeHwnd)))
                        {
                            return new { ok = true, method = "Win32.WM_COMMAND", nodeId = nodeId.Value, role = snap.Role, name = snap.Name };
                        }
                    }

                    // L0 Fast-Path: Native Win32/WinForms ListBox item selection (<1ms)
                    if (string.Equals(snap.Role, "ListItem", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrEmpty(snap.Name) &&
                        TryGetWindowCache(hwnd.ToInt64(), out var winCache) &&
                        winCache.SnapshotMap.TryGetValue(snap.ParentId, out var parentSnap) &&
                        parentSnap.NativeHwnd != 0 &&
                        Win32Input.BackgroundListBoxSelectByText(new IntPtr(parentSnap.NativeHwnd), snap.Name))
                    {
                        return new { ok = true, method = "Win32.LB_SETCURSEL", nodeId = nodeId.Value, name = snap.Name };
                    }

                    // L1: Native UIA 3.0 Patterns (hard TransactionTimeout=800ms + fast async race)
                    if (el != null)
                    {
                        if (Uia3Engine.TryInvokeFast(el, out bool sync))
                            return new { ok = true, method = sync ? "UIA3.InvokePattern" : "UIA3.InvokePattern(Async)", nodeId = nodeId.Value, role = snap.Role, name = snap.Name };
                        if (Uia3Engine.TryToggleFast(el, null, out var togState, out _))
                            return new { ok = true, method = "UIA3.TogglePattern", nodeId = nodeId.Value, state = togState };
                        if (Uia3Engine.TrySelectFast(el, out _))
                            return new { ok = true, method = "UIA3.SelectionItemPattern", nodeId = nodeId.Value, name = snap.Name };
                        if (Uia3Engine.TryExpandCollapseFast(el, null, out var expState))
                            return new { ok = true, method = "UIA3.ExpandCollapsePattern", nodeId = nodeId.Value, state = expState };
                    }
                }

                var r = snap.Rect;
                x = r.X + Math.Max(1, r.Width / 2);
                y = r.Y + Math.Max(1, r.Height / 2);
            }

            if (!x.HasValue || !y.HasValue)
                throw new CuaException("INVALID_ARGUMENT", "Either nodeId or (x, y) must be provided.");

            // Coordinate click DangerGuard pre-check + HUD virtual cursor trace
            if (!nodeId.HasValue)
            {
                if (_guard.DangerGuardEnabled && Win32Input.GetWindowBounds(hwnd, out var wr))
                {
                    var under = _uia3.ElementFromScreenPoint(wr.Left + x.Value, wr.Top + y.Value, out _, out _, out var underTitle);
                    if (under != null && !string.IsNullOrWhiteSpace(under.Name))
                    {
                        _guard.EnsureNotDangerousAction(under.Name, underTitle ?? Win32Input.GetWindowTitleFast(hwnd), force);
                    }
                }
                _hud.FlashAction(hwnd, new System.Drawing.Rectangle(Math.Max(0, x.Value - 14), Math.Max(0, y.Value - 14), 28, 28), $"● 点击 ({x.Value},{y.Value})", System.Drawing.Color.FromArgb(56, 189, 248));
            }

            if (string.Equals(mode, "physical", StringComparison.OrdinalIgnoreCase))
            {
                if (!_guard.AllowPhysicalFallback)
                    throw new CuaException("PHYSICAL_DISABLED", "Physical mouse fallback is disabled by policy.json (allowPhysicalFallback=false).");
                Win32Input.PhysicalClickRestoringCursor(hwnd, x.Value, y.Value, button, clicks, _guard);
                return new { ok = true, method = "PhysicalClick(CursorRestored)", x = x.Value, y = y.Value, button, clicks };
            }

            Win32Input.BackgroundClick(hwnd, x.Value, y.Value, button, clicks);
            return new { ok = true, method = "Win32.PostMessageClick", nodeId, x = x.Value, y = y.Value, button, clicks };
        }

        public object SetValue(IntPtr hwnd, int nodeId, string text, bool verify)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);

            var (el, snap) = ResolveCachedNode(hwnd, nodeId);
            _hud.FlashAction(hwnd, new System.Drawing.Rectangle(snap.Rect.X, snap.Rect.Y, snap.Rect.Width, snap.Rect.Height), $"✎ 写入 \"{TrimForDisplay(text, 16)}\"", System.Drawing.Color.FromArgb(52, 211, 153));

            if (snap.NativeHwnd != 0 && snap.NativeHwnd != hwnd.ToInt64())
            {
                var nativePtr = new IntPtr(snap.NativeHwnd);
                if (Win32Input.BackgroundSetText(nativePtr, text))
                {
                    if (!verify || string.Equals(Win32Input.GetWindowTextTimeout(nativePtr, 80), text, StringComparison.Ordinal))
                        return new { ok = true, method = "Win32.WM_SETTEXT", verified = verify, nodeId, targetHwnd = snap.NativeHwnd, length = text.Length };
                }
            }

            if (el != null && Uia3Engine.TrySetValueFast(el, text, verify, out bool verified))
            {
                return new { ok = true, method = "UIA3.ValuePattern", verified, nodeId, length = text.Length };
            }

            var targetHwnd = ResolveNodeTargetHwnd(hwnd, snap);
            if (targetHwnd != IntPtr.Zero && targetHwnd != hwnd && Win32Input.BackgroundSetText(targetHwnd, text))
            {
                if (!verify || string.Equals(Win32Input.GetWindowTextTimeout(targetHwnd, 80), text, StringComparison.Ordinal))
                    return new { ok = true, method = "Win32.WM_SETTEXT", verified = verify, nodeId, targetHwnd = targetHwnd.ToInt64(), length = text.Length };
            }

            if (_guard.AllowPhysicalFallback)
            {
                int cx = snap.Rect.X + Math.Max(1, snap.Rect.Width / 2);
                int cy = snap.Rect.Y + Math.Max(1, snap.Rect.Height / 2);
                Win32Input.PhysicalTypeUnicodeRestoringFocus(hwnd, cx, cy, text, clearFirst: true, _guard);
                return new { ok = true, method = "Win32.SendInputUnicode(FocusRestored)", verified = false, nodeId, length = text.Length };
            }

            throw new CuaException("SET_VALUE_UNSUPPORTED", $"Node #{nodeId} ({snap.Role} '{snap.Name}') does not support ValuePattern or WM_SETTEXT.");
        }

        public object TypeText(IntPtr hwnd, int? nodeId, string text, bool clearFirst, string mode)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);

            if (string.Equals(mode, "physical", StringComparison.OrdinalIgnoreCase))
            {
                if (!_guard.AllowPhysicalFallback)
                    throw new CuaException("PHYSICAL_DISABLED", "Physical fallback is disabled by policy.json.");
                int cx = -1, cy = -1;
                if (nodeId.HasValue)
                {
                    var (_, snap) = ResolveCachedNode(hwnd, nodeId.Value);
                    cx = snap.Rect.X + Math.Max(1, snap.Rect.Width / 2);
                    cy = snap.Rect.Y + Math.Max(1, snap.Rect.Height / 2);
                }
                Win32Input.PhysicalTypeUnicodeRestoringFocus(hwnd, cx, cy, text, clearFirst, _guard);
                return new { ok = true, method = "Win32.SendInputUnicode(FocusRestored)", nodeId, length = text.Length };
            }

            if (nodeId.HasValue)
            {
                var (el, snap) = ResolveCachedNode(hwnd, nodeId.Value);
                _hud.FlashAction(hwnd, new System.Drawing.Rectangle(snap.Rect.X, snap.Rect.Y, snap.Rect.Width, snap.Rect.Height), $"✎ 输入 \"{TrimForDisplay(text, 14)}\"", System.Drawing.Color.FromArgb(52, 211, 153));

                if (clearFirst && el != null && Uia3Engine.TrySetValueFast(el, text, verify: false, out _))
                    return new { ok = true, method = "UIA3.ValuePattern", nodeId = nodeId.Value, length = text.Length };

                var targetHwnd = ResolveNodeTargetHwnd(hwnd, snap);
                if (targetHwnd != IntPtr.Zero && targetHwnd != hwnd)
                {
                    Win32Input.BackgroundTypeText(targetHwnd, text, clearFirst);
                    return new { ok = true, method = "Win32.WM_CHAR", nodeId = nodeId.Value, targetHwnd = targetHwnd.ToInt64(), length = text.Length };
                }

                if (_guard.AllowPhysicalFallback)
                {
                    int cx = snap.Rect.X + Math.Max(1, snap.Rect.Width / 2);
                    int cy = snap.Rect.Y + Math.Max(1, snap.Rect.Height / 2);
                    Win32Input.PhysicalTypeUnicodeRestoringFocus(hwnd, cx, cy, text, clearFirst, _guard);
                    return new { ok = true, method = "Win32.SendInputUnicode(FocusRestored)", nodeId = nodeId.Value, length = text.Length };
                }
            }

            Win32Input.BackgroundTypeText(hwnd, text, clearFirst);
            return new { ok = true, method = "Win32.WindowWM_CHAR", targetHwnd = hwnd.ToInt64(), length = text.Length };
        }

        public object GetText(IntPtr hwnd, int nodeId)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            var (el, snap) = ResolveCachedNode(hwnd, nodeId);

            if (el != null && Uia3Engine.TryGetTextFast(el, out var src, out var txt))
                return new { nodeId, source = src, text = txt };

            var targetHwnd = ResolveNodeTargetHwnd(hwnd, snap);
            if (targetHwnd != IntPtr.Zero)
            {
                var winText = Win32Input.GetWindowTextTimeout(targetHwnd, 80);
                if (!string.IsNullOrEmpty(winText))
                    return new { nodeId, source = "WM_GETTEXT", text = winText };
            }
            return new { nodeId, source = "Name", text = snap.Name ?? string.Empty };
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

        public object Screenshot(IntPtr hwnd, string captureDir, int? rx, int? ry, int? rw, int? rh, int maxWidth, bool includeBase64, bool annotate, string format = "png", int quality = 82, bool useGpu = true)
        {
            var sw = Stopwatch.StartNew();
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            _guard.UpdateActiveTarget(hwnd);
            List<NodeSnapshot>? nodesToMark = null;
            if (annotate)
            {
                if (!TryGetWindowCache(hwnd.ToInt64(), out var cache))
                {
                    GetTree(hwnd, maxDepth: 6, maxNodes: 250, interactiveOnly: true, budgetMs: 1500);
                    TryGetWindowCache(hwnd.ToInt64(), out cache);
                }
                if (cache != null)
                {
                    nodesToMark = cache.Snapshots
                        .Where(n => n.Depth > 0 && (InteractiveRoles.Contains(n.Role) || n.Patterns.Count > 0))
                        .ToList();
                }
            }
            _hud.ShowRunning(hwnd, Win32Input.GetWindowTitleFast(hwnd), annotate ? "GPU 单窗标注截图" : "GPU 单窗极速截图");

            if (useGpu)
            {
                var frame = _gpu.TryCaptureWindow(hwnd, waitNewFrameMs: 30);
                if (frame != null && frame.Width > 0 && frame.Height > 0)
                {
                    return SaveGpuFrameToOutput(frame, hwnd, captureDir, rx, ry, rw, rh, maxWidth, format, quality, includeBase64, nodesToMark, sw);
                }
            }
            return Win32Input.CaptureWindowOnly(hwnd, captureDir, rx, ry, rw, rh, maxWidth, includeBase64, nodesToMark);
        }

        private static object SaveGpuFrameToOutput(
            GpuFrame frame, IntPtr hwnd, string captureDir,
            int? rx, int? ry, int? rw, int? rh, int maxWidth,
            string format, int quality, bool includeBase64,
            List<NodeSnapshot>? annotateNodes, Stopwatch sw)
        {
            int cropX = Math.Clamp(rx ?? 0, 0, Math.Max(0, frame.Width - 1));
            int cropY = Math.Clamp(ry ?? 0, 0, Math.Max(0, frame.Height - 1));
            int cropW = Math.Clamp(rw ?? (frame.Width - cropX), 1, Math.Max(1, frame.Width - cropX));
            int cropH = Math.Clamp(rh ?? (frame.Height - cropY), 1, Math.Max(1, frame.Height - cropY));
            var cropRect = new System.Drawing.Rectangle(cropX, cropY, cropW, cropH);

            using var finalBmp = GpuCaptureEngine.CreateBitmapFromFrame(frame, cropRect, maxWidth);
            double scale = cropW > 0 ? finalBmp.Width / (double)cropW : 1.0;

            var annotatedList = new List<object>();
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

            System.IO.Directory.CreateDirectory(captureDir);
            var tagId = hwnd != IntPtr.Zero ? hwnd.ToInt64().ToString() : "mon";
            var filePath = System.IO.Path.Combine(captureDir, $"win_{tagId}_{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}.{ext}");
            System.IO.File.WriteAllBytes(filePath, bytes);
            if (System.Threading.Interlocked.Increment(ref _captureWriteCounter) % 8 == 0)
            {
                Win32Input.PruneOldCaptures(captureDir, keep: 80, maxBytes: 30L * 1024 * 1024);
            }

            return new
            {
                path = filePath,
                mimeType = mime,
                format = ext,
                width = finalBmp.Width,
                height = finalBmp.Height,
                windowWidth = frame.Width,
                windowHeight = frame.Height,
                crop = new { x = cropX, y = cropY, width = cropW, height = cropH },
                method = frame.Engine,
                elapsedMs = sw.ElapsedMilliseconds,
                annotated = annotateNodes != null,
                annotatedNodes = annotateNodes != null ? annotatedList : null,
                bytes = bytes.Length,
                base64 = includeBase64 ? Convert.ToBase64String(bytes) : null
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

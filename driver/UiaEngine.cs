using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;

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
        public int NativeHwnd { get; set; }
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
        public Dictionary<int, AutomationElement> Elements { get; } = new Dictionary<int, AutomationElement>();
        public Dictionary<int, NodeSnapshot> SnapshotMap { get; } = new Dictionary<int, NodeSnapshot>();
        public List<NodeSnapshot> Snapshots { get; } = new List<NodeSnapshot>();
        public Win32Input.RECT WindowRect { get; set; }
        public DateTime CapturedAtUtc { get; set; }
    }

    public sealed class UiaEngine
    {
        private readonly SafetyGuard _guard;
        private readonly OverlayHud _hud;
        private readonly Dictionary<long, WindowCache> _windowCaches = new Dictionary<long, WindowCache>();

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

        private static readonly Dictionary<string, ControlType> RoleToControlType = new Dictionary<string, ControlType>(StringComparer.OrdinalIgnoreCase)
        {
            ["Button"] = ControlType.Button,
            ["Edit"] = ControlType.Edit,
            ["Document"] = ControlType.Document,
            ["Text"] = ControlType.Text,
            ["CheckBox"] = ControlType.CheckBox,
            ["RadioButton"] = ControlType.RadioButton,
            ["ComboBox"] = ControlType.ComboBox,
            ["List"] = ControlType.List,
            ["ListItem"] = ControlType.ListItem,
            ["MenuItem"] = ControlType.MenuItem,
            ["TabItem"] = ControlType.TabItem,
            ["TreeItem"] = ControlType.TreeItem,
            ["Hyperlink"] = ControlType.Hyperlink,
            ["Slider"] = ControlType.Slider,
            ["Window"] = ControlType.Window,
            ["Pane"] = ControlType.Pane,
            ["ToolBar"] = ControlType.ToolBar,
            ["MenuBar"] = ControlType.MenuBar,
            ["DataItem"] = ControlType.DataItem
        };

        public UiaEngine(SafetyGuard guard, OverlayHud hud)
        {
            _guard = guard;
            _hud = hud;
        }

        public void ClearCaches()
        {
            _windowCaches.Clear();
        }

        private static CacheRequest BuildTreeCacheRequest(TreeScope scope)
        {
            var cr = new CacheRequest
            {
                TreeScope = scope,
                TreeFilter = Automation.ControlViewCondition,
                AutomationElementMode = AutomationElementMode.Full
            };
            cr.Add(AutomationElement.ControlTypeProperty);
            cr.Add(AutomationElement.NameProperty);
            cr.Add(AutomationElement.AutomationIdProperty);
            cr.Add(AutomationElement.ClassNameProperty);
            cr.Add(AutomationElement.BoundingRectangleProperty);
            cr.Add(AutomationElement.IsEnabledProperty);
            cr.Add(AutomationElement.IsOffscreenProperty);
            cr.Add(AutomationElement.NativeWindowHandleProperty);
            cr.Add(AutomationElement.IsInvokePatternAvailableProperty);
            cr.Add(AutomationElement.IsValuePatternAvailableProperty);
            cr.Add(AutomationElement.IsTogglePatternAvailableProperty);
            cr.Add(AutomationElement.IsSelectionItemPatternAvailableProperty);
            cr.Add(AutomationElement.IsExpandCollapsePatternAvailableProperty);
            cr.Add(AutomationElement.IsScrollPatternAvailableProperty);
            cr.Add(AutomationElement.IsTextPatternAvailableProperty);
            cr.Add(ValuePattern.ValueProperty);
            cr.Add(TogglePattern.ToggleStateProperty);
            cr.Add(SelectionItemPattern.IsSelectedProperty);
            return cr;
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

                var title = GetWindowTitle(hwnd);
                if (string.IsNullOrWhiteSpace(title)) return true;

                if (!Win32Input.GetWindowBounds(hwnd, out var rect)) return true;
                int w = rect.Right - rect.Left;
                int h = rect.Bottom - rect.Top;
                if (!minimized && (w < 30 || h < 20)) return true;

                GetWindowThreadProcessId(hwnd, out var pid);
                var procName = ResolveRealProcessName(hwnd, out var realPid);
                if (realPid != 0) pid = realPid;
                if (_guard.IsProcessBlocked(procName)) return true;

                if (!string.IsNullOrWhiteSpace(processFilter))
                {
                    if (!procName.Contains(processFilter.Trim(), StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                if (!string.IsNullOrWhiteSpace(titleContains))
                {
                    if (!title.Contains(titleContains, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                var className = GetWindowClass(hwnd);
                // Filter out hidden/cloaked UWP CoreWindow ghost shells (real UIA tree lives under ApplicationFrameWindow)
                if (string.Equals(className, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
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
            {
                throw new CuaException("WINDOW_NOT_FOUND", $"Window handle {hwnd.ToInt64()} does not exist.");
            }

            Win32Input.GetWindowBounds(hwnd, out var rect);
            GetWindowThreadProcessId(hwnd, out var pid);
            var procName = SafetyGuard.GetProcessNameForWindow(hwnd);
            return new
            {
                hwnd = hwnd.ToInt64(),
                pid = (int)pid,
                processName = procName,
                title = GetWindowTitle(hwnd),
                className = GetWindowClass(hwnd),
                isVisible = Win32Input.IsWindowVisible(hwnd),
                isMinimized = Win32Input.IsIconic(hwnd),
                isForeground = GetForegroundWindow() == hwnd,
                writeAuthorized = _guard.IsProcessAuthorizedForWrite(procName),
                rect = new { x = rect.Left, y = rect.Top, width = rect.Right - rect.Left, height = rect.Bottom - rect.Top }
            };
        }

        public object GetTree(IntPtr hwnd, int maxDepth, int maxNodes, bool interactiveOnly)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            if (!Win32Input.IsWindow(hwnd))
            {
                throw new CuaException("WINDOW_NOT_FOUND", $"Window handle {hwnd.ToInt64()} does not exist.");
            }
            _guard.UpdateActiveTarget(hwnd);
            _hud.ShowRunning(hwnd, GetWindowTitle(hwnd), "扫描控件树");

            Win32Input.GetWindowBounds(hwnd, out var winRect);
            AutomationElement rawRoot;
            try
            {
                rawRoot = AutomationElement.FromHandle(hwnd);
            }
            catch (Exception ex)
            {
                throw new CuaException("UIA_ERROR", $"Failed to attach UIA to window {hwnd.ToInt64()}: {ex.Message}");
            }

            var cache = new WindowCache
            {
                WindowRect = winRect,
                CapturedAtUtc = DateTime.UtcNow
            };

            int nextId = 1;
            bool truncated = false;

            // Single-IPC subtree prefetch via CacheRequest (10-50x faster than per-property COM round-trips)
            AutomationElement? cachedRoot = null;
            bool subtreeCached = false;
            try
            {
                var cr = BuildTreeCacheRequest(TreeScope.Subtree);
                cachedRoot = rawRoot.GetUpdatedCache(cr);
                subtreeCached = true;
            }
            catch
            {
                // Fallback to per-level children cache if a huge window rejects full Subtree prefetch
                try
                {
                    var cr = BuildTreeCacheRequest(TreeScope.Element | TreeScope.Children);
                    cachedRoot = rawRoot.GetUpdatedCache(cr);
                }
                catch
                {
                    cachedRoot = rawRoot;
                }
            }

            var levelCacheReq = subtreeCached ? null : BuildTreeCacheRequest(TreeScope.Element | TreeScope.Children);

            void WalkCached(AutomationElement el, int parentId, int depth, bool hasCachedChildren)
            {
                if (depth > maxDepth) return;
                if (cache.Snapshots.Count >= maxNodes)
                {
                    truncated = true;
                    return;
                }

                NodeSnapshot? snap = null;
                try
                {
                    snap = ExtractCachedSnapshot(el, winRect, nextId, parentId, depth);
                }
                catch
                {
                    try { snap = ExtractLiveSnapshot(el, winRect, nextId, parentId, depth); }
                    catch { return; }
                }

                int myId = parentId;
                bool keep = !interactiveOnly || depth == 0 || InteractiveRoles.Contains(snap.Role) || snap.Patterns.Count > 0 || !string.IsNullOrEmpty(snap.Value);
                if (keep)
                {
                    myId = nextId++;
                    snap.Id = myId;
                    cache.Elements[myId] = el;
                    cache.SnapshotMap[myId] = snap;
                    cache.Snapshots.Add(snap);
                }

                if (depth >= maxDepth || cache.Snapshots.Count >= maxNodes)
                {
                    if (cache.Snapshots.Count >= maxNodes) truncated = true;
                    return;
                }

                AutomationElementCollection? children = null;
                if (hasCachedChildren)
                {
                    try { children = el.CachedChildren; } catch { }
                }
                else if (levelCacheReq != null)
                {
                    try
                    {
                        var refreshed = el.GetUpdatedCache(levelCacheReq);
                        children = refreshed.CachedChildren;
                    }
                    catch { }
                }

                if (children == null) return;
                int count = children.Count;
                for (int i = 0; i < count; i++)
                {
                    if (cache.Snapshots.Count >= maxNodes)
                    {
                        truncated = true;
                        break;
                    }
                    WalkCached(children[i], myId, depth + 1, subtreeCached);
                }
            }

            WalkCached(cachedRoot, 0, 0, true);
            _windowCaches[hwnd.ToInt64()] = cache;

            var sb = new StringBuilder(cache.Snapshots.Count * 64);
            foreach (var n in cache.Snapshots)
            {
                sb.Append(' ', Math.Min(n.Depth, 12) * 2);
                sb.Append($"[#{n.Id}] {n.Role}");
                if (!string.IsNullOrEmpty(n.Name))
                {
                    sb.Append($" \"{TrimForDisplay(n.Name, 80)}\"");
                }
                if (!string.IsNullOrEmpty(n.AutomationId))
                {
                    sb.Append($" aid={n.AutomationId}");
                }
                if (n.Value != null)
                {
                    sb.Append($" val=\"{TrimForDisplay(n.Value, 60)}\"");
                }
                if (n.ToggleState != null)
                {
                    sb.Append($" toggle={n.ToggleState}");
                }
                if (n.IsSelected == true)
                {
                    sb.Append(" selected");
                }
                if (!n.IsEnabled)
                {
                    sb.Append(" disabled");
                }
                if (n.Patterns.Count > 0)
                {
                    sb.Append($" [{string.Join(",", n.Patterns)}]");
                }
                sb.Append($" ({n.Rect.X},{n.Rect.Y} {n.Rect.Width}x{n.Rect.Height})");
                sb.AppendLine();
            }

            return new
            {
                hwnd = hwnd.ToInt64(),
                title = GetWindowTitle(hwnd),
                processName = SafetyGuard.GetProcessNameForWindow(hwnd),
                nodeCount = cache.Snapshots.Count,
                truncated,
                subtreeCached,
                textTree = sb.ToString(),
                nodes = cache.Snapshots
            };
        }

        public object FindNodes(IntPtr hwnd, string? role, string? name, string? nameContains, string? automationId, string? valueContains, bool refresh, string? className = null)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: false);

            // Fast-path native UIA lookup when refreshing with exact AutomationId / Name / Role (skips full tree rebuild!)
            if (refresh && string.IsNullOrWhiteSpace(valueContains) && string.IsNullOrWhiteSpace(className) &&
                (!string.IsNullOrWhiteSpace(automationId) || !string.IsNullOrWhiteSpace(name)))
            {
                var fastMatch = TryNativeFastFind(hwnd, role, name, nameContains, automationId);
                if (fastMatch != null)
                {
                    return new { hwnd = hwnd.ToInt64(), count = fastMatch.Count, fastPath = true, nodes = fastMatch };
                }
            }

            if (refresh || !_windowCaches.TryGetValue(hwnd.ToInt64(), out var cache))
            {
                GetTree(hwnd, maxDepth: 10, maxNodes: 600, interactiveOnly: false);
                cache = _windowCaches[hwnd.ToInt64()];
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

        private List<NodeSnapshot>? TryNativeFastFind(IntPtr hwnd, string? role, string? name, string? nameContains, string? automationId)
        {
            try
            {
                var root = AutomationElement.FromHandle(hwnd);
                Win32Input.GetWindowBounds(hwnd, out var winRect);
                var conds = new List<System.Windows.Automation.Condition>();
                if (!string.IsNullOrWhiteSpace(automationId))
                    conds.Add(new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));
                if (!string.IsNullOrWhiteSpace(name))
                    conds.Add(new PropertyCondition(AutomationElement.NameProperty, name));
                if (!string.IsNullOrWhiteSpace(role) && RoleToControlType.TryGetValue(role, out var ct))
                    conds.Add(new PropertyCondition(AutomationElement.ControlTypeProperty, ct));
                if (conds.Count == 0) return null;

                System.Windows.Automation.Condition cond = conds.Count == 1 ? conds[0] : new AndCondition(conds.ToArray());
                var cr = BuildTreeCacheRequest(TreeScope.Element);
                using (cr.Activate())
                {
                    var found = root.FindAll(TreeScope.Descendants, cond);
                    if (found == null || found.Count == 0) return new List<NodeSnapshot>();

                    if (!_windowCaches.TryGetValue(hwnd.ToInt64(), out var cache))
                    {
                        cache = new WindowCache { WindowRect = winRect, CapturedAtUtc = DateTime.UtcNow };
                        _windowCaches[hwnd.ToInt64()] = cache;
                    }

                    int nextId = cache.SnapshotMap.Count > 0 ? cache.SnapshotMap.Keys.Max() + 1 : 1;
                    var result = new List<NodeSnapshot>();
                    for (int i = 0; i < found.Count; i++)
                    {
                        var el = found[i];
                        var snap = ExtractCachedSnapshot(el, winRect, nextId, 0, 1);
                        if (!string.IsNullOrWhiteSpace(nameContains) &&
                            !snap.Name.Contains(nameContains, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        snap.Id = nextId++;
                        cache.Elements[snap.Id] = el;
                        cache.SnapshotMap[snap.Id] = snap;
                        result.Add(snap);
                    }
                    return result;
                }
            }
            catch
            {
                return null;
            }
        }

        public object Click(IntPtr hwnd, int? nodeId, int? x, int? y, string button, int clicks, string mode)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);

            if (nodeId.HasValue)
            {
                var (el, snap) = ResolveCachedNode(hwnd, nodeId.Value);
                var labelAction = string.Equals(snap.Role, "CheckBox", StringComparison.OrdinalIgnoreCase) ? "☑ 勾选" :
                                  string.Equals(snap.Role, "ListItem", StringComparison.OrdinalIgnoreCase) ? "☰ 选中" : "● 点击";
                var labelText = string.IsNullOrEmpty(snap.Name) ? $"{labelAction} #{nodeId.Value}" : $"{labelAction} \"{TrimForDisplay(snap.Name, 16)}\"";
                _hud.FlashAction(hwnd, new System.Drawing.Rectangle(snap.Rect.X, snap.Rect.Y, snap.Rect.Width, snap.Rect.Height), labelText, System.Drawing.Color.FromArgb(56, 189, 248));

                if (string.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(button, "left", StringComparison.OrdinalIgnoreCase) &&
                    clicks == 1)
                {
                    // L0 Fast-Path: Native Win32/WinForms Button/CheckBox/RadioButton via BM_CLICK (<1ms, silent background, zero UIA 2s lag)
                    if (ButtonLikeRoles.Contains(snap.Role) && snap.NativeHwnd != 0 && snap.NativeHwnd != hwnd.ToInt64())
                    {
                        if (Win32Input.BackgroundButtonClick(new IntPtr(snap.NativeHwnd)))
                        {
                            return new { ok = true, method = "Win32.BM_CLICK", nodeId = nodeId.Value, role = snap.Role, name = snap.Name };
                        }
                    }

                    // L0 Fast-Path: Native Win32/WinForms ListBox item selection (<1ms, silent background)
                    if (string.Equals(snap.Role, "ListItem", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrEmpty(snap.Name) &&
                        _windowCaches.TryGetValue(hwnd.ToInt64(), out var winCache) &&
                        winCache.SnapshotMap.TryGetValue(snap.ParentId, out var parentSnap) &&
                        parentSnap.NativeHwnd != 0 &&
                        Win32Input.BackgroundListBoxSelectByText(new IntPtr(parentSnap.NativeHwnd), snap.Name))
                    {
                        return new { ok = true, method = "Win32.LB_SETCURSEL", nodeId = nodeId.Value, name = snap.Name };
                    }

                    // L1: Silent UIA Patterns with async race + instant state verification (eliminates UIA 2.0 2000ms post-action hang)
                    if (el.TryGetCurrentPattern(InvokePattern.Pattern, out var invObj) && invObj is InvokePattern invoke)
                    {
                        try
                        {
                            var invTask = Task.Run(() => invoke.Invoke());
                            invTask.Wait(180);
                            return new { ok = true, method = invTask.IsCompleted ? "UIA.InvokePattern" : "UIA.InvokePattern(Async)", nodeId = nodeId.Value, role = snap.Role, name = snap.Name };
                        }
                        catch { }
                    }
                    if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var togObj) && togObj is TogglePattern toggle)
                    {
                        try
                        {
                            var prevState = toggle.Current.ToggleState;
                            var togTask = Task.Run(() => toggle.Toggle());
                            if (togTask.Wait(150) || WaitUntil(() => toggle.Current.ToggleState != prevState, 180))
                            {
                                return new { ok = true, method = "UIA.TogglePattern", nodeId = nodeId.Value, state = toggle.Current.ToggleState.ToString() };
                            }
                        }
                        catch { }
                    }
                    if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selObj) && selObj is SelectionItemPattern sel)
                    {
                        try
                        {
                            var selTask = Task.Run(() => sel.Select());
                            if (selTask.Wait(150) || WaitUntil(() => sel.Current.IsSelected, 180))
                            {
                                return new { ok = true, method = "UIA.SelectionItemPattern", nodeId = nodeId.Value, name = snap.Name };
                            }
                        }
                        catch { }
                    }
                    if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expObj) && expObj is ExpandCollapsePattern exp)
                    {
                        try
                        {
                            var prevExp = exp.Current.ExpandCollapseState;
                            var expTask = Task.Run(() =>
                            {
                                if (prevExp == ExpandCollapseState.Collapsed) exp.Expand();
                                else exp.Collapse();
                            });
                            if (expTask.Wait(150) || WaitUntil(() => exp.Current.ExpandCollapseState != prevExp, 180))
                            {
                                return new { ok = true, method = "UIA.ExpandCollapsePattern", nodeId = nodeId.Value, state = exp.Current.ExpandCollapseState.ToString() };
                            }
                        }
                        catch { }
                    }
                }

                var r = snap.Rect;
                x = r.X + Math.Max(1, r.Width / 2);
                y = r.Y + Math.Max(1, r.Height / 2);
            }

            if (!x.HasValue || !y.HasValue)
            {
                throw new CuaException("INVALID_ARGUMENT", "Either nodeId or (x, y) must be provided.");
            }

            if (string.Equals(mode, "physical", StringComparison.OrdinalIgnoreCase))
            {
                if (!_guard.AllowPhysicalFallback)
                {
                    throw new CuaException("PHYSICAL_DISABLED", "Physical mouse fallback is disabled by policy.json (allowPhysicalFallback=false).");
                }
                Win32Input.PhysicalClickRestoringCursor(hwnd, x.Value, y.Value, button, clicks, _guard);
                return new { ok = true, method = "PhysicalClick(CursorRestored)", x = x.Value, y = y.Value, button, clicks };
            }

            // L2: Background window message click (no cursor movement, no focus hijack)
            Win32Input.BackgroundClick(hwnd, x.Value, y.Value, button, clicks);
            return new { ok = true, method = "Win32.PostMessageClick", nodeId, x = x.Value, y = y.Value, button, clicks };
        }

        public object SetValue(IntPtr hwnd, int nodeId, string text, bool verify)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);

            var (el, snap) = ResolveCachedNode(hwnd, nodeId);
            _hud.FlashAction(
                hwnd,
                new System.Drawing.Rectangle(snap.Rect.X, snap.Rect.Y, snap.Rect.Width, snap.Rect.Height),
                $"✎ 写入 \"{TrimForDisplay(text, 16)}\"",
                System.Drawing.Color.FromArgb(52, 211, 153));

            // L0 Fast-Path: Native Win32/WinForms Edit via WM_SETTEXT (<1ms, silent background, zero UIA 2s lag)
            if (snap.NativeHwnd != 0 && snap.NativeHwnd != hwnd.ToInt64())
            {
                var nativePtr = new IntPtr(snap.NativeHwnd);
                if (Win32Input.BackgroundSetText(nativePtr, text))
                {
                    if (!verify || string.Equals(GetWindowTextDirect(nativePtr), text, StringComparison.Ordinal))
                    {
                        return new { ok = true, method = "Win32.WM_SETTEXT", verified = verify, nodeId, targetHwnd = snap.NativeHwnd, length = text.Length };
                    }
                }
            }

            // L1: UIA ValuePattern with async race + instant read-back verification (eliminates UIA 2.0 2000ms post-write hang)
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var valObj) && valObj is ValuePattern vp && !vp.Current.IsReadOnly)
            {
                try
                {
                    var setTask = Task.Run(() => vp.SetValue(text));
                    if (setTask.Wait(120))
                    {
                        if (!verify || string.Equals(vp.Current.Value, text, StringComparison.Ordinal))
                        {
                            return new { ok = true, method = "UIA.ValuePattern", verified = verify, nodeId, length = text.Length };
                        }
                    }
                    else if (WaitUntil(() => string.Equals(vp.Current.Value, text, StringComparison.Ordinal), 300))
                    {
                        return new { ok = true, method = "UIA.ValuePattern(VerifiedFast)", verified = true, nodeId, length = text.Length };
                    }
                }
                catch { }
            }

            // L2: Resolved child HWND WM_SETTEXT
            var targetHwnd = ResolveNodeTargetHwnd(hwnd, snap);
            if (targetHwnd != IntPtr.Zero && targetHwnd != hwnd && Win32Input.BackgroundSetText(targetHwnd, text))
            {
                if (!verify || string.Equals(GetWindowTextDirect(targetHwnd), text, StringComparison.Ordinal))
                {
                    return new { ok = true, method = "Win32.WM_SETTEXT", verified = verify, nodeId, targetHwnd = targetHwnd.ToInt64(), length = text.Length };
                }
            }

            // L3: Physical Unicode SendInput fallback (for modern WinUI3 / RichEditD2DPT / Electron editors)
            if (_guard.AllowPhysicalFallback)
            {
                int cx = snap.Rect.X + Math.Max(1, snap.Rect.Width / 2);
                int cy = snap.Rect.Y + Math.Max(1, snap.Rect.Height / 2);
                Win32Input.PhysicalTypeUnicodeRestoringFocus(hwnd, cx, cy, text, clearFirst: true, _guard);
                return new { ok = true, method = "Win32.SendInputUnicode(FocusRestored)", verified = false, nodeId, length = text.Length };
            }

            throw new CuaException("SET_VALUE_UNSUPPORTED", $"Node #{nodeId} ({snap.Role} '{snap.Name}') does not support ValuePattern or WM_SETTEXT. Try win.type(#id, text).");
        }

        public object TypeText(IntPtr hwnd, int? nodeId, string text, bool clearFirst, string mode)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);

            if (string.Equals(mode, "physical", StringComparison.OrdinalIgnoreCase))
            {
                if (!_guard.AllowPhysicalFallback)
                {
                    throw new CuaException("PHYSICAL_DISABLED", "Physical fallback is disabled by policy.json.");
                }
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

                if (clearFirst && el.TryGetCurrentPattern(ValuePattern.Pattern, out var valObj) && valObj is ValuePattern vp && !vp.Current.IsReadOnly)
                {
                    try
                    {
                        vp.SetValue(text);
                        return new { ok = true, method = "UIA.ValuePattern", nodeId = nodeId.Value, length = text.Length };
                    }
                    catch { }
                }

                var targetHwnd = ResolveNodeTargetHwnd(hwnd, snap);
                if (targetHwnd != IntPtr.Zero && targetHwnd != hwnd)
                {
                    Win32Input.BackgroundTypeText(targetHwnd, text, clearFirst);
                    return new { ok = true, method = "Win32.WM_CHAR", nodeId = nodeId.Value, targetHwnd = targetHwnd.ToInt64(), length = text.Length };
                }

                if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var valObj2) && valObj2 is ValuePattern vp2 && !vp2.Current.IsReadOnly)
                {
                    try
                    {
                        var merged = clearFirst ? text : (vp2.Current.Value ?? string.Empty) + text;
                        vp2.SetValue(merged);
                        return new { ok = true, method = "UIA.ValuePatternAppend", nodeId = nodeId.Value, length = text.Length };
                    }
                    catch { }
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

            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var valObj) && valObj is ValuePattern vp)
            {
                try { return new { nodeId, source = "ValuePattern", text = vp.Current.Value ?? string.Empty }; } catch { }
            }
            if (el.TryGetCurrentPattern(TextPattern.Pattern, out var txtObj) && txtObj is TextPattern tp)
            {
                try { return new { nodeId, source = "TextPattern", text = tp.DocumentRange.GetText(-1) ?? string.Empty }; } catch { }
            }
            var targetHwnd = ResolveNodeTargetHwnd(hwnd, snap);
            if (targetHwnd != IntPtr.Zero)
            {
                var winText = GetWindowTextDirect(targetHwnd);
                if (!string.IsNullOrEmpty(winText))
                {
                    return new { nodeId, source = "WM_GETTEXT", text = winText };
                }
            }
            return new { nodeId, source = "Name", text = el.Current.Name ?? string.Empty };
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
                if (el.TryGetCurrentPattern(ScrollPattern.Pattern, out var scrObj) && scrObj is ScrollPattern sp)
                {
                    try
                    {
                        var hAmt = ScrollAmount.NoAmount;
                        var vAmt = ScrollAmount.NoAmount;
                        switch (direction.ToLowerInvariant())
                        {
                            case "up": vAmt = ScrollAmount.LargeDecrement; break;
                            case "down": vAmt = ScrollAmount.LargeIncrement; break;
                            case "left": hAmt = ScrollAmount.LargeDecrement; break;
                            case "right": hAmt = ScrollAmount.LargeIncrement; break;
                        }
                        for (int i = 0; i < Math.Max(1, amount); i++)
                        {
                            sp.Scroll(hAmt, vAmt);
                        }
                        return new { ok = true, method = "UIA.ScrollPattern", nodeId = nodeId.Value, direction, amount };
                    }
                    catch { }
                }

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
                {
                    if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var obj) && obj is ExpandCollapsePattern exp)
                    {
                        var cur = exp.Current.ExpandCollapseState;
                        if (cur != ExpandCollapseState.Expanded)
                        {
                            var t = Task.Run(() => exp.Expand());
                            if (!t.Wait(200)) WaitUntil(() => exp.Current.ExpandCollapseState == ExpandCollapseState.Expanded, 250);
                        }
                        return new { ok = true, method = "UIA.ExpandCollapsePattern", nodeId, state = exp.Current.ExpandCollapseState.ToString() };
                    }
                    return Click(hwnd, nodeId, null, null, "left", 1, "auto");
                }
                case "collapse":
                {
                    if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var obj) && obj is ExpandCollapsePattern exp)
                    {
                        var cur = exp.Current.ExpandCollapseState;
                        if (cur != ExpandCollapseState.Collapsed)
                        {
                            var t = Task.Run(() => exp.Collapse());
                            if (!t.Wait(200)) WaitUntil(() => exp.Current.ExpandCollapseState == ExpandCollapseState.Collapsed, 250);
                        }
                        return new { ok = true, method = "UIA.ExpandCollapsePattern", nodeId, state = exp.Current.ExpandCollapseState.ToString() };
                    }
                    return Click(hwnd, nodeId, null, null, "left", 1, "auto");
                }
                case "toggle":
                {
                    if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var obj) && obj is TogglePattern tog)
                    {
                        var cur = tog.Current.ToggleState;
                        bool isOn = cur == ToggleState.On;
                        if (desiredBool.HasValue && isOn == desiredBool.Value)
                        {
                            return new { ok = true, method = "UIA.TogglePattern(AlreadyMatch)", nodeId, state = cur.ToString(), changed = false };
                        }
                        var t = Task.Run(() => tog.Toggle());
                        if (!t.Wait(180)) WaitUntil(() => tog.Current.ToggleState != cur, 180);
                        if (tog.Current.ToggleState != cur)
                        {
                            return new { ok = true, method = "UIA.TogglePattern", nodeId, state = tog.Current.ToggleState.ToString(), changed = true };
                        }
                        // Fallback for Win32/WinForms CheckBoxes where UIA Toggle() is ignored while unfocused
                        if (snap.NativeHwnd != 0 && snap.NativeHwnd != hwnd.ToInt64() && Win32Input.BackgroundButtonClick(new IntPtr(snap.NativeHwnd)))
                        {
                            WaitUntil(() => tog.Current.ToggleState != cur, 250);
                            return new { ok = true, method = "Win32.BM_CLICK(ToggleFallback)", nodeId, state = tog.Current.ToggleState.ToString(), changed = tog.Current.ToggleState != cur };
                        }
                        return new { ok = true, method = "UIA.TogglePattern", nodeId, state = tog.Current.ToggleState.ToString(), changed = false };
                    }
                    return Click(hwnd, nodeId, null, null, "left", 1, "auto");
                }
                case "select":
                {
                    if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var obj) && obj is SelectionItemPattern sel)
                    {
                        if (!sel.Current.IsSelected)
                        {
                            var t = Task.Run(() => sel.Select());
                            if (!t.Wait(180)) WaitUntil(() => sel.Current.IsSelected, 220);
                        }
                        return new { ok = true, method = "UIA.SelectionItemPattern", nodeId, isSelected = sel.Current.IsSelected, name = snap.Name };
                    }
                    return Click(hwnd, nodeId, null, null, "left", 1, "auto");
                }
                case "range":
                {
                    if (!desiredNumber.HasValue)
                        throw new CuaException("INVALID_ARGUMENT", "Action 'range' requires a numeric value.");
                    if (el.TryGetCurrentPattern(RangeValuePattern.Pattern, out var obj) && obj is RangeValuePattern rv)
                    {
                        double clamped = Math.Clamp(desiredNumber.Value, rv.Current.Minimum, rv.Current.Maximum);
                        rv.SetValue(clamped);
                        return new { ok = true, method = "UIA.RangeValuePattern", nodeId, value = rv.Current.Value, min = rv.Current.Minimum, max = rv.Current.Maximum };
                    }
                    throw new CuaException("PATTERN_UNSUPPORTED", $"Node #{nodeId} does not support RangeValuePattern.");
                }
                default:
                    throw new CuaException("INVALID_ARGUMENT", $"Unsupported UIA pattern action '{action}'. Use expand, collapse, toggle, select, or range.");
            }
        }

        public object PasteText(IntPtr hwnd, int? nodeId, string text, bool clearFirst, bool restoreClipboard)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);
            if (!_guard.AllowPhysicalFallback)
            {
                throw new CuaException("PHYSICAL_DISABLED", "Clipboard paste requires allowPhysicalFallback=true in policy.json.");
            }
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
                _hud.ShowRunning(hwnd, GetWindowTitle(hwnd), $"剪贴板粘贴 ({text.Length} 字)");
            }
            Win32Input.PasteViaClipboardRestoringFocus(hwnd, nativeCtrl, cx, cy, text, null, clearFirst, restoreClipboard, _guard);
            return new { ok = true, method = nativeCtrl != IntPtr.Zero ? "Clipboard.WM_PASTE_OR_CtrlV" : "Clipboard.CtrlV(FocusRestored)", nodeId, length = text.Length, restoreClipboard };
        }

        public object PasteFiles(IntPtr hwnd, int? nodeId, string[] files, bool restoreClipboard)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: true);
            _guard.CheckHumanIntervention(hwnd);
            if (!_guard.AllowPhysicalFallback)
            {
                throw new CuaException("PHYSICAL_DISABLED", "Clipboard file paste requires allowPhysicalFallback=true in policy.json.");
            }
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
                _hud.ShowRunning(hwnd, GetWindowTitle(hwnd), $"粘贴 {files.Length} 个文件");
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
            _hud.ShowRunning(hwnd, GetWindowTitle(hwnd), $"调度至显示器 #{monitorIndex} ({snap ?? "center"})");
            return Win32Input.MoveWindowToMonitor(hwnd, monitorIndex, snap);
        }

        public object LaunchProcess(string fileName, string? arguments, string? workingDir, bool stripElectron)
        {
            return Win32Input.LaunchProcess(fileName, arguments, workingDir, stripElectron);
        }

        public List<object> ListProcesses(string? filter) => Win32Input.ListProcesses(filter);

        public object KillProcess(int? pid, string? processName) => Win32Input.KillProcess(pid, processName, _guard);

        public object FindImageInWindow(IntPtr hwnd, string captureDir, string templatePath, double threshold, int maxMatches, int? rx, int? ry, int? rw, int? rh)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            dynamic shot = Win32Input.CaptureWindowOnly(hwnd, captureDir, rx, ry, rw, rh, maxWidth: 0, includeBase64: false, annotateNodes: null);
            string shotPath = (string)shot.path;
            int cropX = (int)shot.crop.x;
            int cropY = (int)shot.crop.y;
            double scaleX = shot.width > 0 ? (double)shot.crop.width / (int)shot.width : 1.0;
            double scaleY = shot.height > 0 ? (double)shot.crop.height / (int)shot.height : 1.0;
            return VisionEngine.FindImageTemplate(shotPath, templatePath, threshold, maxMatches, scaleX, scaleY, cropX, cropY);
        }

        public object CompareWindowFrames(string pathA, string pathB) => VisionEngine.CompareFrames(pathA, pathB);

        public object Screenshot(IntPtr hwnd, string captureDir, int? rx, int? ry, int? rw, int? rh, int maxWidth, bool includeBase64, bool annotate)
        {
            _guard.EnsureAuthorized(hwnd, isWrite: false);
            _guard.UpdateActiveTarget(hwnd);
            List<NodeSnapshot>? nodesToMark = null;
            if (annotate)
            {
                if (!_windowCaches.TryGetValue(hwnd.ToInt64(), out var cache))
                {
                    GetTree(hwnd, maxDepth: 8, maxNodes: 300, interactiveOnly: true);
                    _windowCaches.TryGetValue(hwnd.ToInt64(), out cache);
                }
                if (cache != null)
                {
                    nodesToMark = cache.Snapshots
                        .Where(n => n.Depth > 0 && (InteractiveRoles.Contains(n.Role) || n.Patterns.Count > 0))
                        .ToList();
                }
            }
            _hud.ShowRunning(hwnd, GetWindowTitle(hwnd), annotate ? "单窗编号标注截图" : "单窗裁剪截图");
            return Win32Input.CaptureWindowOnly(hwnd, captureDir, rx, ry, rw, rh, maxWidth, includeBase64, nodesToMark);
        }

        public HashSet<long> CaptureVisibleWindowSet()
        {
            var set = new HashSet<long>();
            int selfPid = Environment.ProcessId;
            EnumWindows((h, _) =>
            {
                if (!Win32Input.IsWindowVisible(h) || Win32Input.IsIconic(h)) return true;
                GetWindowThreadProcessId(h, out var pid);
                if (pid == selfPid) return true;
                if (!Win32Input.GetWindowBounds(h, out var r)) return true;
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
            {
                GetWindowThreadProcessId(preferredOwnerHwnd, out ownerPid);
            }
            var fg = GetForegroundWindow();

            EnumWindows((h, _) =>
            {
                long id = h.ToInt64();
                if (baseline != null && baseline.Contains(id)) return true;
                if (!Win32Input.IsWindowVisible(h) || Win32Input.IsIconic(h)) return true;

                GetWindowThreadProcessId(h, out var pid);
                if (pid == selfPid) return true;

                var cls = GetWindowClass(h);
                if (string.Equals(cls, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase)) return true;

                if (!Win32Input.GetWindowBounds(h, out var rect)) return true;
                int w = rect.Right - rect.Left;
                int hgt = rect.Bottom - rect.Top;
                if (w < 60 || hgt < 35) return true;

                var procName = ResolveRealProcessName(h, out var realPid);
                if (realPid != 0) pid = realPid;
                if (_guard.IsProcessBlocked(procName)) return true;

                if (!string.IsNullOrWhiteSpace(processFilter) &&
                    !procName.Contains(processFilter.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                var owner = GetWindow(h, GW_OWNER);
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
                    title = GetWindowTitle(h),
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

        public List<object> FindDialogs(IntPtr ownerHwnd, HashSet<long>? baseline = null)
        {
            _guard.EnsureScreenUnlockedIfConfigured();
            if (!Win32Input.IsWindow(ownerHwnd))
            {
                return new List<object>();
            }
            int selfPid = Environment.ProcessId;
            GetWindowThreadProcessId(ownerHwnd, out var ownerPid);
            bool ownerDisabled = !IsWindowEnabled(ownerHwnd);
            var fg = GetForegroundWindow();
            var scored = new List<(int score, object info)>();

            EnumWindows((h, _) =>
            {
                if (h == ownerHwnd) return true;
                if (!Win32Input.IsWindowVisible(h) || Win32Input.IsIconic(h)) return true;

                GetWindowThreadProcessId(h, out var pid);
                if (pid == selfPid) return true;

                var cls = GetWindowClass(h);
                if (string.Equals(cls, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase)) return true;

                var owner = GetWindow(h, GW_OWNER);
                bool ownedByTarget = owner == ownerHwnd;
                bool isNewWindow = baseline != null && !baseline.Contains(h.ToInt64());
                bool sameProc = pid == ownerPid;
                bool isDialogClass = string.Equals(cls, "#32770", StringComparison.OrdinalIgnoreCase);
                bool isFgPopup = h == fg && (ownerDisabled || isNewWindow);

                // Match: (1) direct GW_OWNER child, (2) same-process dialog or newly spawned window (e.g. WPF/WinForms standalone popup),
                // or (3) foreground popup when owner window is modal-disabled or newly appeared
                if (!ownedByTarget && !(sameProc && (isDialogClass || owner != IntPtr.Zero || isNewWindow)) && !isFgPopup)
                    return true;

                if (!Win32Input.GetWindowBounds(h, out var rect)) return true;
                int w = rect.Right - rect.Left;
                int hgt = rect.Bottom - rect.Top;
                if (w < 60 || hgt < 35) return true;

                int score = (ownedByTarget ? 100 : 0) + (sameProc && isNewWindow ? 80 : 0) +
                            (sameProc && isDialogClass ? 60 : 0) + (isFgPopup ? 40 : 0) + (sameProc ? 20 : 0);

                scored.Add((score, new
                {
                    hwnd = h.ToInt64(),
                    pid = (int)pid,
                    processName = SafetyGuard.GetProcessNameForWindow(h),
                    title = GetWindowTitle(h),
                    className = cls,
                    ownedByTarget,
                    isNewWindow,
                    ownerDisabled,
                    isForeground = h == fg,
                    rect = new { x = rect.Left, y = rect.Top, width = w, height = hgt }
                }));
                return true;
            }, IntPtr.Zero);

            return scored.OrderByDescending(x => x.score).Select(x => x.info).ToList();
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
            _hud.ShowRunning(hwnd, hwnd != IntPtr.Zero ? GetWindowTitle(hwnd) : "", message, ratio);
        }

        private (AutomationElement el, NodeSnapshot snap) ResolveCachedNode(IntPtr hwnd, int nodeId)
        {
            if (!_windowCaches.TryGetValue(hwnd.ToInt64(), out var cache))
            {
                throw new CuaException("TREE_NOT_CAPTURED", $"No cached UIA tree for window {hwnd.ToInt64()}. Call win.tree() first.");
            }
            if (!cache.Elements.TryGetValue(nodeId, out var el) || !cache.SnapshotMap.TryGetValue(nodeId, out var snap))
            {
                throw new CuaException("NODE_NOT_FOUND", $"Node #{nodeId} not found in cached tree for window {hwnd.ToInt64()}.");
            }
            return (el, snap);
        }

        private static IntPtr ResolveNodeTargetHwnd(IntPtr rootHwnd, NodeSnapshot snap)
        {
            if (snap.NativeHwnd != 0 && Win32Input.IsWindow(new IntPtr(snap.NativeHwnd)))
            {
                return new IntPtr(snap.NativeHwnd);
            }
            if (snap.Rect.Width > 0 && snap.Rect.Height > 0)
            {
                int cx = snap.Rect.X + snap.Rect.Width / 2;
                int cy = snap.Rect.Y + snap.Rect.Height / 2;
                return Win32Input.ResolveChildAtWindowRelativePoint(rootHwnd, cx, cy, out _, out _);
            }
            return rootHwnd;
        }

        private static NodeSnapshot ExtractCachedSnapshot(AutomationElement el, Win32Input.RECT winRect, int id, int parentId, int depth)
        {
            var c = el.Cached;
            var role = c.ControlType.ProgrammaticName;
            if (role.StartsWith("ControlType.", StringComparison.Ordinal))
            {
                role = role.Substring("ControlType.".Length);
            }

            var b = c.BoundingRectangle;
            var rect = new NodeRect();
            if (!b.IsEmpty && !double.IsInfinity(b.X) && !double.IsNaN(b.X))
            {
                rect.X = (int)Math.Round(b.X - winRect.Left);
                rect.Y = (int)Math.Round(b.Y - winRect.Top);
                rect.Width = Math.Max(0, (int)Math.Round(b.Width));
                rect.Height = Math.Max(0, (int)Math.Round(b.Height));
            }

            var patterns = new List<string>(4);
            string? val = null;
            string? toggleState = null;
            bool? isSelected = null;

            if (GetCachedBool(el, AutomationElement.IsInvokePatternAvailableProperty)) patterns.Add("Invoke");
            if (GetCachedBool(el, AutomationElement.IsValuePatternAvailableProperty))
            {
                patterns.Add("Value");
                var vObj = el.GetCachedPropertyValue(ValuePattern.ValueProperty, true);
                if (vObj != AutomationElement.NotSupported && vObj is string s) val = s;
            }
            if (GetCachedBool(el, AutomationElement.IsTogglePatternAvailableProperty))
            {
                patterns.Add("Toggle");
                var tObj = el.GetCachedPropertyValue(TogglePattern.ToggleStateProperty, true);
                if (tObj != AutomationElement.NotSupported && tObj is ToggleState ts) toggleState = ts.ToString();
            }
            if (GetCachedBool(el, AutomationElement.IsSelectionItemPatternAvailableProperty))
            {
                patterns.Add("Select");
                var sObj = el.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty, true);
                if (sObj != AutomationElement.NotSupported && sObj is bool sel) isSelected = sel;
            }
            if (GetCachedBool(el, AutomationElement.IsExpandCollapsePatternAvailableProperty)) patterns.Add("Expand");
            if (GetCachedBool(el, AutomationElement.IsScrollPatternAvailableProperty)) patterns.Add("Scroll");
            if (GetCachedBool(el, AutomationElement.IsTextPatternAvailableProperty)) patterns.Add("Text");

            return new NodeSnapshot
            {
                Id = id,
                ParentId = parentId,
                Depth = depth,
                Role = role,
                Name = c.Name ?? string.Empty,
                AutomationId = c.AutomationId ?? string.Empty,
                ClassName = c.ClassName ?? string.Empty,
                Value = val,
                IsEnabled = c.IsEnabled,
                IsOffscreen = c.IsOffscreen,
                ToggleState = toggleState,
                IsSelected = isSelected,
                NativeHwnd = c.NativeWindowHandle,
                Rect = rect,
                Patterns = patterns
            };
        }

        private static bool GetCachedBool(AutomationElement el, AutomationProperty prop)
        {
            var v = el.GetCachedPropertyValue(prop, true);
            return v is bool b && b;
        }

        private static NodeSnapshot ExtractLiveSnapshot(AutomationElement el, Win32Input.RECT winRect, int id, int parentId, int depth)
        {
            var cur = el.Current;
            var role = cur.ControlType.ProgrammaticName;
            if (role.StartsWith("ControlType.", StringComparison.Ordinal))
            {
                role = role.Substring("ControlType.".Length);
            }

            var b = cur.BoundingRectangle;
            var rect = new NodeRect();
            if (!b.IsEmpty && !double.IsInfinity(b.X) && !double.IsNaN(b.X))
            {
                rect.X = (int)Math.Round(b.X - winRect.Left);
                rect.Y = (int)Math.Round(b.Y - winRect.Top);
                rect.Width = Math.Max(0, (int)Math.Round(b.Width));
                rect.Height = Math.Max(0, (int)Math.Round(b.Height));
            }

            return new NodeSnapshot
            {
                Id = id,
                ParentId = parentId,
                Depth = depth,
                Role = role,
                Name = cur.Name ?? string.Empty,
                AutomationId = cur.AutomationId ?? string.Empty,
                ClassName = cur.ClassName ?? string.Empty,
                IsEnabled = cur.IsEnabled,
                IsOffscreen = cur.IsOffscreen,
                NativeHwnd = cur.NativeWindowHandle,
                Rect = rect,
                Patterns = new List<string>()
            };
        }

        private static bool WaitUntil(Func<bool> predicate, int timeoutMs)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                try
                {
                    if (predicate()) return true;
                }
                catch { }
                Thread.Sleep(8);
            }
            try { return predicate(); } catch { return false; }
        }

        private static string ResolveRealProcessName(IntPtr hwnd, out uint realPid)
        {
            GetWindowThreadProcessId(hwnd, out var topPid);
            realPid = topPid;
            var topProc = SafetyGuard.GetProcessNameForWindow(hwnd);
            if (!string.Equals(topProc, "applicationframehost.exe", StringComparison.OrdinalIgnoreCase))
            {
                return topProc;
            }

            // Unwrap UWP/WinUI ApplicationFrameHost to get the true app process (e.g. calculatorapp.exe)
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

        private static string GetWindowTitle(IntPtr hwnd)
        {
            int len = GetWindowTextLengthW(hwnd);
            if (len <= 0) return string.Empty;
            var sb = new StringBuilder(len + 2);
            GetWindowTextW(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        private static string GetWindowTextDirect(IntPtr hwnd)
        {
            int len = (int)SendMessage(hwnd, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero);
            if (len <= 0 || len > 500000) return string.Empty;
            var sb = new StringBuilder(len + 2);
            SendMessage(hwnd, WM_GETTEXT, (IntPtr)sb.Capacity, sb);
            return sb.ToString();
        }

        private static string GetWindowClass(IntPtr hwnd)
        {
            var sb = new StringBuilder(256);
            GetClassNameW(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        private const uint WM_GETTEXT = 0x000D;
        private const uint WM_GETTEXTLENGTH = 0x000E;
        private const uint GW_OWNER = 4;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLengthW(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, StringBuilder lParam);
    }
}

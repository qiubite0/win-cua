using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using UIAutomationClient;

namespace WinCuaDriver
{
    public sealed class Uia3DialogScan
    {
        public List<string> Texts { get; } = new List<string>();
        public List<NodeSnapshot> Controls { get; } = new List<NodeSnapshot>();
        public Dictionary<int, IUIAutomationElement> Elements { get; } = new Dictionary<int, IUIAutomationElement>();
    }

    public sealed class Uia3TreeResult
    {
        public List<NodeSnapshot> Snapshots { get; } = new List<NodeSnapshot>();
        public Dictionary<int, NodeSnapshot> SnapshotMap { get; } = new Dictionary<int, NodeSnapshot>();
        public Dictionary<int, IUIAutomationElement> Elements { get; } = new Dictionary<int, IUIAutomationElement>();
        public bool Truncated { get; set; }
        public bool BudgetExceeded { get; set; }
        public string EngineMode { get; set; } = "UIA3.BFS";
        public long ElapsedMs { get; set; }
    }

    /// <summary>
    /// Native COM UIA 3.0 engine backed by Windows UIAutomationCore.dll (CUIAutomation8 / IUIAutomation2).
    /// Eliminates legacy WPF UIA 2.0 15-second subtree stalls via hard COM timeouts, depth/budget-bounded BFS,
    /// and single-packet FindAllBuildCache filtering.
    /// </summary>
    public sealed class Uia3Engine
    {
        private readonly IUIAutomation _uia;
        private readonly IUIAutomationCondition _interactiveCondition;
        private readonly IUIAutomationCondition _dialogFastCondition;
        private readonly object _notSupported;

        private static readonly HashSet<string> InteractiveRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Button", "Edit", "Document", "CheckBox", "RadioButton", "ComboBox",
            "ListItem", "MenuItem", "TabItem", "TreeItem", "Hyperlink", "Slider",
            "Spinner", "SplitButton", "DataItem", "MenuBar", "ToolBar"
        };

        private static readonly Dictionary<int, string> ControlTypeNames = new Dictionary<int, string>
        {
            [UIA_ControlTypeIds.UIA_ButtonControlTypeId] = "Button",
            [UIA_ControlTypeIds.UIA_CalendarControlTypeId] = "Calendar",
            [UIA_ControlTypeIds.UIA_CheckBoxControlTypeId] = "CheckBox",
            [UIA_ControlTypeIds.UIA_ComboBoxControlTypeId] = "ComboBox",
            [UIA_ControlTypeIds.UIA_EditControlTypeId] = "Edit",
            [UIA_ControlTypeIds.UIA_HyperlinkControlTypeId] = "Hyperlink",
            [UIA_ControlTypeIds.UIA_ImageControlTypeId] = "Image",
            [UIA_ControlTypeIds.UIA_ListItemControlTypeId] = "ListItem",
            [UIA_ControlTypeIds.UIA_ListControlTypeId] = "List",
            [UIA_ControlTypeIds.UIA_MenuControlTypeId] = "Menu",
            [UIA_ControlTypeIds.UIA_MenuBarControlTypeId] = "MenuBar",
            [UIA_ControlTypeIds.UIA_MenuItemControlTypeId] = "MenuItem",
            [UIA_ControlTypeIds.UIA_ProgressBarControlTypeId] = "ProgressBar",
            [UIA_ControlTypeIds.UIA_RadioButtonControlTypeId] = "RadioButton",
            [UIA_ControlTypeIds.UIA_ScrollBarControlTypeId] = "ScrollBar",
            [UIA_ControlTypeIds.UIA_SliderControlTypeId] = "Slider",
            [UIA_ControlTypeIds.UIA_SpinnerControlTypeId] = "Spinner",
            [UIA_ControlTypeIds.UIA_StatusBarControlTypeId] = "StatusBar",
            [UIA_ControlTypeIds.UIA_TabControlTypeId] = "Tab",
            [UIA_ControlTypeIds.UIA_TabItemControlTypeId] = "TabItem",
            [UIA_ControlTypeIds.UIA_TextControlTypeId] = "Text",
            [UIA_ControlTypeIds.UIA_ToolBarControlTypeId] = "ToolBar",
            [UIA_ControlTypeIds.UIA_ToolTipControlTypeId] = "ToolTip",
            [UIA_ControlTypeIds.UIA_TreeControlTypeId] = "Tree",
            [UIA_ControlTypeIds.UIA_TreeItemControlTypeId] = "TreeItem",
            [UIA_ControlTypeIds.UIA_CustomControlTypeId] = "Custom",
            [UIA_ControlTypeIds.UIA_GroupControlTypeId] = "Group",
            [UIA_ControlTypeIds.UIA_ThumbControlTypeId] = "Thumb",
            [UIA_ControlTypeIds.UIA_DataGridControlTypeId] = "DataGrid",
            [UIA_ControlTypeIds.UIA_DataItemControlTypeId] = "DataItem",
            [UIA_ControlTypeIds.UIA_DocumentControlTypeId] = "Document",
            [UIA_ControlTypeIds.UIA_SplitButtonControlTypeId] = "SplitButton",
            [UIA_ControlTypeIds.UIA_WindowControlTypeId] = "Window",
            [UIA_ControlTypeIds.UIA_PaneControlTypeId] = "Pane",
            [UIA_ControlTypeIds.UIA_HeaderControlTypeId] = "Header",
            [UIA_ControlTypeIds.UIA_HeaderItemControlTypeId] = "HeaderItem",
            [UIA_ControlTypeIds.UIA_TableControlTypeId] = "Table",
            [UIA_ControlTypeIds.UIA_TitleBarControlTypeId] = "TitleBar",
            [UIA_ControlTypeIds.UIA_SeparatorControlTypeId] = "Separator"
        };

        private static readonly Dictionary<string, int> RoleToControlTypeId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["Button"] = UIA_ControlTypeIds.UIA_ButtonControlTypeId,
            ["Edit"] = UIA_ControlTypeIds.UIA_EditControlTypeId,
            ["Document"] = UIA_ControlTypeIds.UIA_DocumentControlTypeId,
            ["Text"] = UIA_ControlTypeIds.UIA_TextControlTypeId,
            ["CheckBox"] = UIA_ControlTypeIds.UIA_CheckBoxControlTypeId,
            ["RadioButton"] = UIA_ControlTypeIds.UIA_RadioButtonControlTypeId,
            ["ComboBox"] = UIA_ControlTypeIds.UIA_ComboBoxControlTypeId,
            ["List"] = UIA_ControlTypeIds.UIA_ListControlTypeId,
            ["ListItem"] = UIA_ControlTypeIds.UIA_ListItemControlTypeId,
            ["MenuItem"] = UIA_ControlTypeIds.UIA_MenuItemControlTypeId,
            ["TabItem"] = UIA_ControlTypeIds.UIA_TabItemControlTypeId,
            ["TreeItem"] = UIA_ControlTypeIds.UIA_TreeItemControlTypeId,
            ["Hyperlink"] = UIA_ControlTypeIds.UIA_HyperlinkControlTypeId,
            ["Slider"] = UIA_ControlTypeIds.UIA_SliderControlTypeId,
            ["Spinner"] = UIA_ControlTypeIds.UIA_SpinnerControlTypeId,
            ["SplitButton"] = UIA_ControlTypeIds.UIA_SplitButtonControlTypeId,
            ["Window"] = UIA_ControlTypeIds.UIA_WindowControlTypeId,
            ["Pane"] = UIA_ControlTypeIds.UIA_PaneControlTypeId,
            ["ToolBar"] = UIA_ControlTypeIds.UIA_ToolBarControlTypeId,
            ["MenuBar"] = UIA_ControlTypeIds.UIA_MenuBarControlTypeId,
            ["DataItem"] = UIA_ControlTypeIds.UIA_DataItemControlTypeId
        };

        public bool IsUia3 => _uia is IUIAutomation2;

        public Uia3Engine()
        {
            IUIAutomation uia;
            try
            {
                uia = new CUIAutomation8();
            }
            catch
            {
                uia = new CUIAutomation();
            }

            if (uia is IUIAutomation2 uia2)
            {
                // Hard kernel-level COM timeouts prevent frozen Revit/MFC UI threads from stalling CUA for 15-30s
                try { uia2.ConnectionTimeout = 250; } catch { }
                try { uia2.TransactionTimeout = 1000; } catch { }
            }

            _uia = uia;
            _notSupported = _uia.ReservedNotSupportedValue;

            _interactiveCondition = BuildControlTypeOrCondition(new[]
            {
                UIA_ControlTypeIds.UIA_ButtonControlTypeId,
                UIA_ControlTypeIds.UIA_EditControlTypeId,
                UIA_ControlTypeIds.UIA_CheckBoxControlTypeId,
                UIA_ControlTypeIds.UIA_RadioButtonControlTypeId,
                UIA_ControlTypeIds.UIA_ComboBoxControlTypeId,
                UIA_ControlTypeIds.UIA_TabItemControlTypeId,
                UIA_ControlTypeIds.UIA_HyperlinkControlTypeId,
                UIA_ControlTypeIds.UIA_MenuItemControlTypeId,
                UIA_ControlTypeIds.UIA_SplitButtonControlTypeId,
                UIA_ControlTypeIds.UIA_SliderControlTypeId,
                UIA_ControlTypeIds.UIA_ListItemControlTypeId,
                UIA_ControlTypeIds.UIA_DocumentControlTypeId
            });

            _dialogFastCondition = BuildControlTypeOrCondition(new[]
            {
                UIA_ControlTypeIds.UIA_ButtonControlTypeId,
                UIA_ControlTypeIds.UIA_CheckBoxControlTypeId,
                UIA_ControlTypeIds.UIA_RadioButtonControlTypeId,
                UIA_ControlTypeIds.UIA_EditControlTypeId,
                UIA_ControlTypeIds.UIA_ComboBoxControlTypeId,
                UIA_ControlTypeIds.UIA_HyperlinkControlTypeId,
                UIA_ControlTypeIds.UIA_TextControlTypeId
            });
        }

        private IUIAutomationCondition BuildControlTypeOrCondition(int[] controlTypeIds)
        {
            var conds = new IUIAutomationCondition[controlTypeIds.Length];
            for (int i = 0; i < controlTypeIds.Length; i++)
            {
                conds[i] = _uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, controlTypeIds[i]);
            }
            return _uia.CreateOrConditionFromArray(conds);
        }

        private IUIAutomationCacheRequest BuildCacheRequest(TreeScope scope, bool includeValueAndPatterns, bool fullMode = true)
        {
            var cr = _uia.CreateCacheRequest();
            cr.TreeScope = scope;
            cr.TreeFilter = _uia.ControlViewCondition;
            cr.AutomationElementMode = fullMode
                ? AutomationElementMode.AutomationElementMode_Full
                : AutomationElementMode.AutomationElementMode_None;

            cr.AddProperty(UIA_PropertyIds.UIA_ControlTypePropertyId);
            cr.AddProperty(UIA_PropertyIds.UIA_NamePropertyId);
            cr.AddProperty(UIA_PropertyIds.UIA_AutomationIdPropertyId);
            cr.AddProperty(UIA_PropertyIds.UIA_ClassNamePropertyId);
            cr.AddProperty(UIA_PropertyIds.UIA_BoundingRectanglePropertyId);
            cr.AddProperty(UIA_PropertyIds.UIA_IsEnabledPropertyId);
            cr.AddProperty(UIA_PropertyIds.UIA_IsOffscreenPropertyId);
            cr.AddProperty(UIA_PropertyIds.UIA_NativeWindowHandlePropertyId);
            cr.AddProperty(UIA_PropertyIds.UIA_IsPasswordPropertyId);

            if (includeValueAndPatterns)
            {
                cr.AddProperty(UIA_PropertyIds.UIA_IsInvokePatternAvailablePropertyId);
                cr.AddProperty(UIA_PropertyIds.UIA_IsValuePatternAvailablePropertyId);
                cr.AddProperty(UIA_PropertyIds.UIA_IsTogglePatternAvailablePropertyId);
                cr.AddProperty(UIA_PropertyIds.UIA_IsSelectionItemPatternAvailablePropertyId);
                cr.AddProperty(UIA_PropertyIds.UIA_IsExpandCollapsePatternAvailablePropertyId);
                cr.AddProperty(UIA_PropertyIds.UIA_IsLegacyIAccessiblePatternAvailablePropertyId);
                cr.AddProperty(UIA_PropertyIds.UIA_ValueValuePropertyId);
                cr.AddProperty(UIA_PropertyIds.UIA_ToggleToggleStatePropertyId);
                cr.AddProperty(UIA_PropertyIds.UIA_SelectionItemIsSelectedPropertyId);
            }
            return cr;
        }

        /// <summary>
        /// Single-packet UIA 3.0 dialog scan for TaskDialog (DirectUIHWND) and WPF dialogs (HwndWrapper).
        /// Skips huge warning TreeViews/DataGrids completely by filtering for buttons/inputs/text in UIAutomationCore.dll.
        /// </summary>
        public Uia3DialogScan InspectDialogFast(IntPtr hwnd, Win32Input.RECT winRect, int maxNodes = 80)
        {
            var scan = new Uia3DialogScan();
            IUIAutomationElement? root;
            try
            {
                root = _uia.ElementFromHandle(hwnd);
            }
            catch
            {
                return scan;
            }
            if (root == null) return scan;

            var cr = BuildCacheRequest(TreeScope.TreeScope_Element, includeValueAndPatterns: true, fullMode: true);
            IUIAutomationElementArray? found;
            try
            {
                found = root.FindAllBuildCache(TreeScope.TreeScope_Descendants, _dialogFastCondition, cr);
            }
            catch
            {
                return scan;
            }

            if (found == null) return scan;
            int len = Math.Min(found.Length, maxNodes);
            var seenText = new HashSet<string>(StringComparer.Ordinal);
            int nextId = 1;

            for (int i = 0; i < len; i++)
            {
                IUIAutomationElement el;
                try { el = found.GetElement(i); } catch { continue; }
                var snap = ExtractCachedSnapshot(el, winRect, nextId, 0, 1, includePatterns: true);
                if (snap == null) continue;

                if (string.Equals(snap.Role, "Text", StringComparison.OrdinalIgnoreCase))
                {
                    var t = snap.Name.Trim();
                    if (!string.IsNullOrEmpty(t) && seenText.Add(t))
                    {
                        scan.Texts.Add(t);
                    }
                    continue;
                }

                if (snap.IsOffscreen && snap.Rect.Width == 0 && snap.Rect.Height == 0) continue;
                snap.Id = nextId++;
                scan.Controls.Add(snap);
                scan.Elements[snap.Id] = el;
            }

            return scan;
        }

        /// <summary>
        /// Depth-bounded, budget-bounded UIA 3.0 tree capture.
        /// - Small interactive windows use single-packet FindAllBuildCache (10-25ms).
        /// - Large windows (e.g. Revit main window) use level-by-level BFS with strict maxDepth/maxNodes/budgetMs (<250ms).
        /// </summary>
        public Uia3TreeResult CaptureTree(IntPtr hwnd, Win32Input.RECT winRect, int maxDepth, int maxNodes, bool interactiveOnly, int budgetMs = 1800)
        {
            var sw = Stopwatch.StartNew();
            var result = new Uia3TreeResult();
            budgetMs = Math.Clamp(budgetMs <= 0 ? 1800 : budgetMs, 200, 12000);
            maxDepth = Math.Clamp(maxDepth <= 0 ? 6 : maxDepth, 1, 16);
            maxNodes = Math.Clamp(maxNodes <= 0 ? 250 : maxNodes, 10, 1500);

            int winW = Math.Max(0, winRect.Right - winRect.Left);
            int winH = Math.Max(0, winRect.Bottom - winRect.Top);
            bool isCompactPopup = winW <= 1050 && winH <= 800;

            var rootCr = BuildCacheRequest(TreeScope.TreeScope_Element | TreeScope.TreeScope_Children, includeValueAndPatterns: true, fullMode: true);
            IUIAutomationElement root;
            try
            {
                root = _uia.ElementFromHandleBuildCache(hwnd, rootCr);
            }
            catch (Exception ex)
            {
                throw new CuaException("UIA_ERROR", $"Failed to attach UIA3 to window {hwnd.ToInt64()}: {ex.Message}");
            }

            // Add root snapshot (#1)
            var rootSnap = ExtractCachedSnapshot(root, winRect, 1, 0, 0, includePatterns: true) ?? new NodeSnapshot
            {
                Id = 1,
                ParentId = 0,
                Depth = 0,
                Role = "Window",
                Name = Win32Input.GetWindowTitleFast(hwnd),
                NativeHwnd = hwnd.ToInt64(),
                IsEnabled = Win32Input.IsWindowEnabled(hwnd),
                Rect = new NodeRect { X = 0, Y = 0, Width = winW, Height = winH }
            };
            result.Snapshots.Add(rootSnap);
            result.SnapshotMap[1] = rootSnap;
            result.Elements[1] = root;
            int nextId = 2;

            // Fast Path A: Compact window/dialog + interactiveOnly -> single-packet UIA3 filtered FindAllBuildCache!
            if (interactiveOnly && isCompactPopup)
            {
                try
                {
                    var itemCr = BuildCacheRequest(TreeScope.TreeScope_Element, includeValueAndPatterns: true, fullMode: true);
                    var found = root.FindAllBuildCache(TreeScope.TreeScope_Descendants, _interactiveCondition, itemCr);
                    if (found != null)
                    {
                        int count = found.Length;
                        for (int i = 0; i < count; i++)
                        {
                            if (result.Snapshots.Count >= maxNodes)
                            {
                                result.Truncated = true;
                                break;
                            }
                            if (sw.ElapsedMilliseconds >= budgetMs)
                            {
                                result.BudgetExceeded = true;
                                result.Truncated = true;
                                break;
                            }
                            IUIAutomationElement el;
                            try { el = found.GetElement(i); } catch { continue; }
                            var snap = ExtractCachedSnapshot(el, winRect, nextId, 1, 1, includePatterns: true);
                            if (snap == null) continue;
                            if (snap.IsOffscreen && snap.Rect.Width == 0 && snap.Rect.Height == 0) continue;
                            snap.Id = nextId++;
                            result.Snapshots.Add(snap);
                            result.SnapshotMap[snap.Id] = snap;
                            result.Elements[snap.Id] = el;
                        }
                        result.EngineMode = "UIA3.FindAllInteractive";
                        result.ElapsedMs = sw.ElapsedMilliseconds;
                        return result;
                    }
                }
                catch { }
            }

            // Fast Path B: Parallel depth-1 pane fan-out!
            // When interactiveOnly=true, run single-packet native UIA3 FindAllBuildCache(InteractiveCondition) per pruned pane in parallel!
            // When interactiveOnly=false, run bounded BFS per pruned pane in parallel.
            var topChildren = new List<IUIAutomationElement>();
            IUIAutomationElementArray? rootChildren = null;
            try { rootChildren = root.GetCachedChildren(); } catch { }
            if (rootChildren != null)
            {
                int rc = Math.Min(rootChildren.Length, 48);
                for (int i = 0; i < rc; i++)
                {
                    try
                    {
                        var ch = rootChildren.GetElement(i);
                        if (ch != null) topChildren.Add(ch);
                    }
                    catch { }
                }
            }

            // Filter top-level children upfront (prunes offscreen ghost sub-windows like Revit "族" at x=10008, <=4px splitters, MDIClient)
            var validTop = new List<(IUIAutomationElement El, NodeSnapshot Snap)>();
            foreach (var ch in topChildren)
            {
                var snap = ExtractCachedSnapshot(ch, winRect, 0, 1, 1, includePatterns: true);
                if (snap == null) continue;
                if (snap.Rect.X > winW + 40 || snap.Rect.Y > winH + 40 || snap.Rect.X + snap.Rect.Width < -40 || snap.Rect.Y + snap.Rect.Height < -40)
                    continue;
                if (snap.Rect.Width <= 4 || snap.Rect.Height <= 4)
                    continue;
                if (snap.ClassName.StartsWith("Afx:Slider:", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (interactiveOnly && (
                    string.Equals(snap.Role, "TitleBar", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(snap.Role, "StatusBar", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(snap.ClassName, "MDIClient", StringComparison.OrdinalIgnoreCase)))
                    continue;
                validTop.Add((ch, snap));
            }

            // Order panes smallest-area / top-chrome first so Ribbons, ToolBars & Options Bars always finish in <150ms before huge Tree/Grid sidebars
            validTop.Sort((a, b) =>
            {
                long areaA = (long)a.Snap.Rect.Width * a.Snap.Rect.Height;
                long areaB = (long)b.Snap.Rect.Width * b.Snap.Rect.Height;
                return areaA.CompareTo(areaB);
            });

            if (interactiveOnly)
            {
                // Sequential single-packet FindAllBuildCache per pruned pane (zero UI-thread lock contention + lean 8-property cache!)
                var leanItemCr = BuildCacheRequest(TreeScope.TreeScope_Element, includeValueAndPatterns: false, fullMode: true);
                foreach (var (topEl, topSnap) in validTop)
                {
                    if (result.Snapshots.Count >= maxNodes)
                    {
                        result.Truncated = true;
                        break;
                    }
                    if (sw.ElapsedMilliseconds >= budgetMs)
                    {
                        result.BudgetExceeded = true;
                        result.Truncated = true;
                        break;
                    }

                    bool topInteractive = InteractiveRoles.Contains(topSnap.Role) || topSnap.Patterns.Count > 0 || !string.IsNullOrEmpty(topSnap.Value);
                    if (topInteractive)
                    {
                        topSnap.Id = nextId++;
                        topSnap.ParentId = 1;
                        result.Snapshots.Add(topSnap);
                        result.SnapshotMap[topSnap.Id] = topSnap;
                        result.Elements[topSnap.Id] = topEl;
                    }

                    if (maxDepth <= 1) continue;
                    try
                    {
                        var found = topEl.FindAllBuildCache(TreeScope.TreeScope_Descendants, _interactiveCondition, leanItemCr);
                        if (found != null)
                        {
                            int cnt = found.Length;
                            for (int i = 0; i < cnt; i++)
                            {
                                if (result.Snapshots.Count >= maxNodes)
                                {
                                    result.Truncated = true;
                                    break;
                                }
                                IUIAutomationElement el;
                                try { el = found.GetElement(i); } catch { continue; }
                                var s = ExtractCachedSnapshot(el, winRect, nextId, 1, 2, includePatterns: false);
                                if (s == null) continue;
                                if (s.IsOffscreen && s.Rect.Width == 0 && s.Rect.Height == 0) continue;
                                if (s.Rect.Width <= 2 || s.Rect.Height <= 2) continue;
                                s.Id = nextId++;
                                result.Snapshots.Add(s);
                                result.SnapshotMap[s.Id] = s;
                                result.Elements[s.Id] = el;
                            }
                        }
                    }
                    catch
                    {
                        result.BudgetExceeded = true;
                    }
                }

                result.EngineMode = "UIA3.ScopedInteractive";
                result.ElapsedMs = sw.ElapsedMilliseconds;
                return result;
            }

            // Non-interactive full structure walk: sequential depth/budget-bounded BFS across pruned panes
            var bfsCr = BuildCacheRequest(TreeScope.TreeScope_Element | TreeScope.TreeScope_Children, includeValueAndPatterns: true, fullMode: true);
            var q = new Queue<(IUIAutomationElement El, int ParentId, int Depth, bool HasCached)>();
            foreach (var (topEl, topSnap) in validTop)
            {
                if (result.Snapshots.Count >= maxNodes) { result.Truncated = true; break; }
                topSnap.Id = nextId++;
                topSnap.ParentId = 1;
                result.Snapshots.Add(topSnap);
                result.SnapshotMap[topSnap.Id] = topSnap;
                result.Elements[topSnap.Id] = topEl;
                if (maxDepth > 1) q.Enqueue((topEl, topSnap.Id, 1, false));
            }

            while (q.Count > 0)
            {
                if (result.Snapshots.Count >= maxNodes) { result.Truncated = true; break; }
                if (sw.ElapsedMilliseconds >= budgetMs) { result.BudgetExceeded = true; result.Truncated = true; break; }

                var (parentEl, parentId, parentDepth, _) = q.Dequeue();
                if (parentDepth >= maxDepth) continue;

                IUIAutomationElementArray? sub = null;
                try { sub = parentEl.BuildUpdatedCache(bfsCr).GetCachedChildren(); } catch { continue; }
                if (sub == null) continue;

                int cnt = Math.Min(sub.Length, 40);
                for (int i = 0; i < cnt; i++)
                {
                    if (result.Snapshots.Count >= maxNodes) { result.Truncated = true; break; }
                    if (sw.ElapsedMilliseconds >= budgetMs) { result.BudgetExceeded = true; result.Truncated = true; break; }
                    IUIAutomationElement c;
                    try { c = sub.GetElement(i); } catch { continue; }
                    var s = ExtractCachedSnapshot(c, winRect, nextId, parentId, parentDepth + 1, includePatterns: true);
                    if (s == null) continue;
                    if (s.IsOffscreen && s.Rect.Width == 0 && s.Rect.Height == 0) continue;
                    if (s.Rect.Width <= 4 || s.Rect.Height <= 4) continue;
                    s.Id = nextId++;
                    result.Snapshots.Add(s);
                    result.SnapshotMap[s.Id] = s;
                    result.Elements[s.Id] = c;

                    bool isGiant = string.Equals(s.Role, "Tree", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(s.Role, "DataGrid", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(s.Role, "Table", StringComparison.OrdinalIgnoreCase);
                    if (!isGiant && parentDepth + 1 < maxDepth)
                    {
                        q.Enqueue((c, s.Id, parentDepth + 1, false));
                    }
                }
            }

            result.EngineMode = "UIA3.ScopedBFS";
            result.ElapsedMs = sw.ElapsedMilliseconds;
            return result;
        }

        public NodeSnapshot? ElementFromScreenPoint(int screenX, int screenY, out long rootHwnd, out string processName, out string windowTitle)
        {
            rootHwnd = 0;
            processName = string.Empty;
            windowTitle = string.Empty;
            try
            {
                var pt = new tagPOINT { x = screenX, y = screenY };
                var cr = BuildCacheRequest(TreeScope.TreeScope_Element, includeValueAndPatterns: true, fullMode: true);
                var el = _uia.ElementFromPointBuildCache(pt, cr);
                if (el == null) return null;

                IntPtr nativeH = el.CachedNativeWindowHandle;
                IntPtr root = nativeH != IntPtr.Zero ? SafetyGuard.GetRootWindow(nativeH) : IntPtr.Zero;
                if (root == IntPtr.Zero)
                {
                    root = Win32Input.GetRootWindowAtPoint(screenX, screenY);
                }
                Win32Input.RECT winRect = default;
                if (root != IntPtr.Zero && Win32Input.IsWindow(root))
                {
                    rootHwnd = root.ToInt64();
                    processName = SafetyGuard.GetProcessNameForWindow(root);
                    windowTitle = Win32Input.GetWindowTitleFast(root);
                    Win32Input.GetWindowBounds(root, out winRect);
                }
                return ExtractCachedSnapshot(el, winRect, 1, 0, 1, includePatterns: true);
            }
            catch
            {
                return null;
            }
        }

        public (List<NodeSnapshot> Nodes, Dictionary<int, IUIAutomationElement> Elements)? TryNativeFastFind(
            IntPtr hwnd,
            Win32Input.RECT winRect,
            string? role,
            string? name,
            string? nameContains,
            string? automationId,
            int startNodeId)
        {
            try
            {
                var root = _uia.ElementFromHandle(hwnd);
                if (root == null) return null;

                var conds = new List<IUIAutomationCondition>(3);
                if (!string.IsNullOrWhiteSpace(automationId))
                    conds.Add(_uia.CreatePropertyCondition(UIA_PropertyIds.UIA_AutomationIdPropertyId, automationId));
                if (!string.IsNullOrWhiteSpace(name))
                    conds.Add(_uia.CreatePropertyCondition(UIA_PropertyIds.UIA_NamePropertyId, name));
                if (!string.IsNullOrWhiteSpace(role) && RoleToControlTypeId.TryGetValue(role, out var ctId))
                    conds.Add(_uia.CreatePropertyCondition(UIA_PropertyIds.UIA_ControlTypePropertyId, ctId));
                if (conds.Count == 0) return null;

                IUIAutomationCondition cond = conds.Count == 1 ? conds[0] : _uia.CreateAndConditionFromArray(conds.ToArray());
                var cr = BuildCacheRequest(TreeScope.TreeScope_Element, includeValueAndPatterns: true, fullMode: true);
                var found = root.FindAllBuildCache(TreeScope.TreeScope_Descendants, cond, cr);

                var nodes = new List<NodeSnapshot>();
                var elements = new Dictionary<int, IUIAutomationElement>();
                if (found == null || found.Length == 0) return (nodes, elements);

                int nextId = startNodeId;
                int len = Math.Min(found.Length, 100);
                for (int i = 0; i < len; i++)
                {
                    IUIAutomationElement el;
                    try { el = found.GetElement(i); } catch { continue; }
                    var snap = ExtractCachedSnapshot(el, winRect, nextId, 0, 1, includePatterns: true);
                    if (snap == null) continue;
                    if (!string.IsNullOrWhiteSpace(nameContains) &&
                        !snap.Name.Contains(nameContains, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    snap.Id = nextId++;
                    nodes.Add(snap);
                    elements[snap.Id] = el;
                }
                return (nodes, elements);
            }
            catch
            {
                return null;
            }
        }

        private NodeSnapshot? ExtractCachedSnapshot(IUIAutomationElement el, Win32Input.RECT winRect, int id, int parentId, int depth, bool includePatterns)
        {
            try
            {
                int ctId = el.CachedControlType;
                string role = ControlTypeNames.TryGetValue(ctId, out var rName) ? rName : $"Control({ctId})";
                string name = el.CachedName ?? string.Empty;
                string aid = el.CachedAutomationId ?? string.Empty;
                string cls = el.CachedClassName ?? string.Empty;
                bool enabled = el.CachedIsEnabled != 0;
                bool offscreen = el.CachedIsOffscreen != 0;
                int nativeHwnd = (int)el.CachedNativeWindowHandle.ToInt64();

                var b = el.CachedBoundingRectangle;
                var rect = new NodeRect();
                int bw = b.right - b.left;
                int bh = b.bottom - b.top;
                if (bw >= 0 && bh >= 0 && bw < 30000 && bh < 30000)
                {
                    rect.X = b.left - winRect.Left;
                    rect.Y = b.top - winRect.Top;
                    rect.Width = bw;
                    rect.Height = bh;
                }

                var patterns = new List<string>(5);
                string? val = null;
                string? toggleState = null;
                bool? isSelected = null;
                bool isSecure = GetCachedBool(el, UIA_PropertyIds.UIA_IsPasswordPropertyId) ||
                                (nativeHwnd != 0 && Win32Input.IsPasswordEditControl(new IntPtr(nativeHwnd)));

                if (includePatterns)
                {
                    if (GetCachedBool(el, UIA_PropertyIds.UIA_IsInvokePatternAvailablePropertyId)) patterns.Add("Invoke");
                    if (GetCachedBool(el, UIA_PropertyIds.UIA_IsValuePatternAvailablePropertyId))
                    {
                        patterns.Add("Value");
                        if (isSecure)
                        {
                            val = "[secure]";
                        }
                        else
                        {
                            var vObj = SafeCachedProp(el, UIA_PropertyIds.UIA_ValueValuePropertyId);
                            if (vObj is string s) val = s;
                        }
                    }
                    if (GetCachedBool(el, UIA_PropertyIds.UIA_IsTogglePatternAvailablePropertyId))
                    {
                        patterns.Add("Toggle");
                        var tObj = SafeCachedProp(el, UIA_PropertyIds.UIA_ToggleToggleStatePropertyId);
                        if (tObj is int ti) toggleState = ti == 1 ? "On" : ti == 2 ? "Indeterminate" : "Off";
                    }
                    if (GetCachedBool(el, UIA_PropertyIds.UIA_IsSelectionItemPatternAvailablePropertyId))
                    {
                        patterns.Add("Select");
                        var sObj = SafeCachedProp(el, UIA_PropertyIds.UIA_SelectionItemIsSelectedPropertyId);
                        if (sObj is bool sb) isSelected = sb;
                        else if (sObj is int si) isSelected = si != 0;
                    }
                    if (GetCachedBool(el, UIA_PropertyIds.UIA_IsExpandCollapsePatternAvailablePropertyId)) patterns.Add("Expand");
                    if (GetCachedBool(el, UIA_PropertyIds.UIA_IsLegacyIAccessiblePatternAvailablePropertyId)) patterns.Add("LegacyIA");
                }
                else if (isSecure)
                {
                    val = "[secure]";
                }

                return new NodeSnapshot
                {
                    Id = id,
                    ParentId = parentId,
                    Depth = depth,
                    Role = role,
                    Name = name,
                    AutomationId = aid,
                    ClassName = cls,
                    Value = val,
                    IsSecure = isSecure,
                    IsEnabled = enabled,
                    IsOffscreen = offscreen,
                    ToggleState = toggleState,
                    IsSelected = isSelected,
                    NativeHwnd = nativeHwnd,
                    Rect = rect,
                    Patterns = patterns
                };
            }
            catch
            {
                return null;
            }
        }

        private object? SafeCachedProp(IUIAutomationElement el, int propId)
        {
            try
            {
                var v = el.GetCachedPropertyValueEx(propId, 1);
                if (v == null || ReferenceEquals(v, _notSupported)) return null;
                return v;
            }
            catch { return null; }
        }

        private bool GetCachedBool(IUIAutomationElement el, int propId)
        {
            var v = SafeCachedProp(el, propId);
            if (v is bool b) return b;
            if (v is int i) return i != 0;
            return false;
        }

        // --- Native UIA 3.0 Pattern Actions (with fast async race to never block on Revit modal regen) ---

        public static bool TryInvokeFast(IUIAutomationElement el, out bool completedSync, int waitMs = 150)
        {
            completedSync = false;
            try
            {
                if (el.GetCurrentPattern(UIA_PatternIds.UIA_InvokePatternId) is IUIAutomationInvokePattern inv)
                {
                    var t = Task.Run(() => { try { inv.Invoke(); } catch { } });
                    completedSync = t.Wait(waitMs);
                    return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// L1.5 Fallback: Native LegacyIAccessiblePattern.DoDefaultAction() for Chromium/Electron/MFC/MSAA surfaces
        /// where UIA InvokePattern is absent or silently ignored.
        /// </summary>
        public static bool TryLegacyDefaultActionFast(IUIAutomationElement el, out bool completedSync, int waitMs = 150)
        {
            completedSync = false;
            try
            {
                if (el.GetCurrentPattern(UIA_PatternIds.UIA_LegacyIAccessiblePatternId) is IUIAutomationLegacyIAccessiblePattern leg)
                {
                    string defAct = string.Empty;
                    try { defAct = leg.CurrentDefaultAction ?? string.Empty; } catch { }
                    if (string.IsNullOrWhiteSpace(defAct)) return false;
                    var t = Task.Run(() => { try { leg.DoDefaultAction(); } catch { } });
                    completedSync = t.Wait(waitMs);
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static bool TryToggleFast(IUIAutomationElement el, bool? desiredBool, out string state, out bool changed)
        {
            state = "Unknown";
            changed = false;
            try
            {
                if (el.GetCurrentPattern(UIA_PatternIds.UIA_TogglePatternId) is IUIAutomationTogglePattern tog)
                {
                    var prev = tog.CurrentToggleState;
                    bool isOn = prev == ToggleState.ToggleState_On;
                    if (desiredBool.HasValue && isOn == desiredBool.Value)
                    {
                        state = FormatToggleState(prev);
                        return true;
                    }
                    var t = Task.Run(() => { try { tog.Toggle(); } catch { } });
                    if (!t.Wait(150)) WaitUntil(() => tog.CurrentToggleState != prev, 180);
                    var cur = tog.CurrentToggleState;
                    state = FormatToggleState(cur);
                    changed = cur != prev;
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static bool TrySelectFast(IUIAutomationElement el, out bool isSelected)
        {
            isSelected = false;
            try
            {
                if (el.GetCurrentPattern(UIA_PatternIds.UIA_SelectionItemPatternId) is IUIAutomationSelectionItemPattern sel)
                {
                    if (sel.CurrentIsSelected == 0)
                    {
                        var t = Task.Run(() => { try { sel.Select(); } catch { } });
                        if (!t.Wait(150)) WaitUntil(() => sel.CurrentIsSelected != 0, 180);
                    }
                    isSelected = sel.CurrentIsSelected != 0;
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static bool TryExpandCollapseFast(IUIAutomationElement el, bool? forceExpand, out string state)
        {
            state = "Unknown";
            try
            {
                if (el.GetCurrentPattern(UIA_PatternIds.UIA_ExpandCollapsePatternId) is IUIAutomationExpandCollapsePattern exp)
                {
                    var prev = exp.CurrentExpandCollapseState;
                    bool doExpand = forceExpand ?? (prev == ExpandCollapseState.ExpandCollapseState_Collapsed);
                    if ((doExpand && prev != ExpandCollapseState.ExpandCollapseState_Expanded) ||
                        (!doExpand && prev != ExpandCollapseState.ExpandCollapseState_Collapsed))
                    {
                        var t = Task.Run(() =>
                        {
                            try { if (doExpand) exp.Expand(); else exp.Collapse(); } catch { }
                        });
                        if (!t.Wait(160)) WaitUntil(() => exp.CurrentExpandCollapseState != prev, 200);
                    }
                    state = exp.CurrentExpandCollapseState.ToString().Replace("ExpandCollapseState_", "");
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static bool TrySetValueFast(IUIAutomationElement el, string text, bool verify, out bool verified)
        {
            verified = false;
            try
            {
                if (el.GetCurrentPattern(UIA_PatternIds.UIA_ValuePatternId) is IUIAutomationValuePattern vp && vp.CurrentIsReadOnly == 0)
                {
                    var t = Task.Run(() => { try { vp.SetValue(text); } catch { } });
                    if (t.Wait(120))
                    {
                        verified = !verify || string.Equals(vp.CurrentValue ?? string.Empty, text, StringComparison.Ordinal);
                        return verified;
                    }
                    if (WaitUntil(() => string.Equals(vp.CurrentValue ?? string.Empty, text, StringComparison.Ordinal), 260))
                    {
                        verified = true;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        public static bool TryGetTextFast(IUIAutomationElement el, out string source, out string text)
        {
            source = "";
            text = "";
            try
            {
                if (el.GetCurrentPattern(UIA_PatternIds.UIA_ValuePatternId) is IUIAutomationValuePattern vp)
                {
                    source = "UIA3.ValuePattern";
                    text = vp.CurrentValue ?? string.Empty;
                    return true;
                }
            }
            catch { }
            try
            {
                if (el.GetCurrentPattern(UIA_PatternIds.UIA_TextPatternId) is IUIAutomationTextPattern tp)
                {
                    source = "UIA3.TextPattern";
                    text = tp.DocumentRange?.GetText(-1) ?? string.Empty;
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static bool TryScrollFast(IUIAutomationElement el, string direction, int amount)
        {
            try
            {
                if (el.GetCurrentPattern(UIA_PatternIds.UIA_ScrollPatternId) is IUIAutomationScrollPattern sp)
                {
                    var hAmt = ScrollAmount.ScrollAmount_NoAmount;
                    var vAmt = ScrollAmount.ScrollAmount_NoAmount;
                    switch (direction.ToLowerInvariant())
                    {
                        case "up": vAmt = ScrollAmount.ScrollAmount_LargeDecrement; break;
                        case "down": vAmt = ScrollAmount.ScrollAmount_LargeIncrement; break;
                        case "left": hAmt = ScrollAmount.ScrollAmount_LargeDecrement; break;
                        case "right": hAmt = ScrollAmount.ScrollAmount_LargeIncrement; break;
                    }
                    for (int i = 0; i < Math.Max(1, amount); i++) sp.Scroll(hAmt, vAmt);
                    return true;
                }
            }
            catch { }
            return false;
        }

        public static bool TrySetRangeFast(IUIAutomationElement el, double desired, out double val, out double min, out double max)
        {
            val = min = max = 0;
            try
            {
                if (el.GetCurrentPattern(UIA_PatternIds.UIA_RangeValuePatternId) is IUIAutomationRangeValuePattern rv)
                {
                    min = rv.CurrentMinimum;
                    max = rv.CurrentMaximum;
                    double clamped = Math.Clamp(desired, min, max);
                    rv.SetValue(clamped);
                    val = rv.CurrentValue;
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static string FormatToggleState(ToggleState ts) => ts switch
        {
            ToggleState.ToggleState_On => "On",
            ToggleState.ToggleState_Indeterminate => "Indeterminate",
            _ => "Off"
        };

        private static bool WaitUntil(Func<bool> predicate, int timeoutMs)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                try { if (predicate()) return true; } catch { }
                Thread.Sleep(6);
            }
            try { return predicate(); } catch { return false; }
        }
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using UIAutomationClient;

namespace WinCuaDriver
{
    public sealed class AutoPilotRule
    {
        public string Id { get; set; } = string.Empty;
        public string? Process { get; set; }
        public string? TitleRegex { get; set; }
        public string? BodyRegex { get; set; }
        public string? ButtonRegex { get; set; }
        public string Action { get; set; } = "clickButton"; // "clickButton" | "close" | "keys"
        public string? Keys { get; set; }
        public int MaxHits { get; set; } = 50;
        public long ExpiresAtTick { get; set; }
        public int Hits;

        internal Regex? CompiledTitle;
        internal Regex? CompiledBody;
        internal Regex? CompiledButton;

        public void Compile()
        {
            const RegexOptions opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;
            CompiledTitle = string.IsNullOrWhiteSpace(TitleRegex) ? null : new Regex(TitleRegex, opts, TimeSpan.FromMilliseconds(80));
            CompiledBody = string.IsNullOrWhiteSpace(BodyRegex) ? null : new Regex(BodyRegex, opts, TimeSpan.FromMilliseconds(80));
            CompiledButton = string.IsNullOrWhiteSpace(ButtonRegex) ? null : new Regex(ButtonRegex, opts, TimeSpan.FromMilliseconds(80));
        }
    }

    public sealed class AutoPilotLogEntry
    {
        public string TimestampUtc { get; set; } = string.Empty;
        public string RuleId { get; set; } = string.Empty;
        public long Hwnd { get; set; }
        public string ProcessName { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string BodyPreview { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
        public string ClickedButton { get; set; } = string.Empty;
        public string Method { get; set; } = string.Empty;
        public long ElapsedMs { get; set; }
    }

    public sealed class DesktopTriggerRule
    {
        public string Id { get; set; } = string.Empty;
        public string Kind { get; set; } = "window"; // "window" | "clipboard" | "visual"
        public string? Process { get; set; }
        public string? Pattern { get; set; } // title/body regex for window, text regex for clipboard
        public long Hwnd { get; set; }       // target hwnd for visual trigger
        public int? RegionX { get; set; }
        public int? RegionY { get; set; }
        public int? RegionW { get; set; }
        public int? RegionH { get; set; }
        public double MinDiff { get; set; } = 0.015;
        public int IntervalMs { get; set; } = 150;
        public int MaxHits { get; set; } = 50;
        public long ExpiresAtTick { get; set; }
        public int Hits;
        internal Regex? CompiledPattern;
        internal GpuFrame? LastVisualFrame;
        internal long LastPollTick;

        public void Compile()
        {
            const RegexOptions opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;
            CompiledPattern = string.IsNullOrWhiteSpace(Pattern) ? null : new Regex(Pattern, opts, TimeSpan.FromMilliseconds(80));
        }
    }

    public sealed class DesktopTriggerEvent
    {
        public string TimestampUtc { get; set; } = string.Empty;
        public string TriggerId { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public long Hwnd { get; set; }
        public string ProcessName { get; set; } = string.Empty;
        public string Summary { get; set; } = string.Empty;
        public double? DiffRatio { get; set; }
    }

    public sealed class HotDialogRecord
    {
        public long Hwnd { get; set; }
        public long OwnerHwnd { get; set; }
        public string ProcessName { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string ClassName { get; set; } = string.Empty;
        public bool IsModalBlocking { get; set; }
        public string Source { get; set; } = "Win32";
        public long CapturedAtTick { get; set; }
        public long InspectElapsedMs { get; set; }
        public List<string> Texts { get; set; } = new List<string>();
        public List<NodeSnapshot> Buttons { get; set; } = new List<NodeSnapshot>();
        public List<NodeSnapshot> Controls { get; set; } = new List<NodeSnapshot>();
        public Dictionary<int, IUIAutomationElement> Uia3Elements { get; set; } = new Dictionary<int, IUIAutomationElement>();
        public Win32Input.RECT WindowRect { get; set; }
    }

    /// <summary>
    /// Kernel-pushed WinEvent dialog bus (SetWinEventHook) + always-hot dialog cache +
    /// zero-LLM-roundtrip DialogAutoPilot rule engine.
    /// </summary>
    public sealed class DialogWatcher : IDisposable
    {
        private readonly SafetyGuard _guard;
        private readonly OverlayHud _hud;
        private readonly Uia3Engine _uia3;
        private readonly GpuCaptureEngine? _gpu;

        private readonly ConcurrentDictionary<long, HotDialogRecord> _hotDialogs = new();
        private readonly ConcurrentDictionary<long, long> _handledCooldown = new();
        private readonly BlockingCollection<(IntPtr Hwnd, uint EventId, long EventTick)> _eventQueue = new(256);

        private readonly object _rulesLock = new();
        private readonly List<AutoPilotRule> _rules = new();
        private readonly object _historyLock = new();
        private readonly List<AutoPilotLogEntry> _history = new();

        private readonly object _triggersLock = new();
        private readonly List<DesktopTriggerRule> _triggers = new();
        private readonly List<DesktopTriggerEvent> _triggerEvents = new();
        private ClipboardListenerForm? _clipForm;
        private Thread? _visualTriggerThread;

        private readonly object _waitLock = new();
        private long _eventGeneration;
        private int _activeWaiters;
        private System.Threading.Timer? _hotSweepTimer;

        private Thread? _hookThread;
        private Thread? _workerThread;
        private uint _hookThreadId;
        private volatile bool _disposed;

        // Keep delegates pinned for the lifetime of the hooks!
        private WinEventDelegate? _winEventProc;
        private IntPtr _hookDialogStart;
        private IntPtr _hookObjectShow;
        private IntPtr _hookObjectDestroy;

        public DialogWatcher(SafetyGuard guard, OverlayHud hud, Uia3Engine uia3, GpuCaptureEngine? gpu = null)
        {
            _guard = guard;
            _hud = hud;
            _uia3 = uia3;
            _gpu = gpu;
            Start();
        }

        private void Start()
        {
            _workerThread = new Thread(ProcessEventsLoop)
            {
                IsBackground = true,
                Name = "WinCuaDialogWorker"
            };
            _workerThread.SetApartmentState(ApartmentState.MTA);
            _workerThread.Start();

            _hookThread = new Thread(RunHookPump)
            {
                IsBackground = true,
                Name = "WinCuaWinEventBus"
            };
            _hookThread.SetApartmentState(ApartmentState.STA);
            _hookThread.Start();

            // Periodic 10s sweep evicts stale _hotDialogs (>15s) and releases COM UIA3 proxies to prevent memory/UIA pinning
            _hotSweepTimer = new System.Threading.Timer(_ => SweepStaleHotDialogs(15000), null, 10000, 10000);
        }

        private void RunHookPump()
        {
            _hookThreadId = GetCurrentThreadId();
            _winEventProc = OnWinEvent;

            try
            {
                const uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
                _hookDialogStart = SetWinEventHook(EVENT_SYSTEM_DIALOGSTART, EVENT_SYSTEM_DIALOGSTART, IntPtr.Zero, _winEventProc, 0, 0, flags);
                _hookObjectShow = SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW, IntPtr.Zero, _winEventProc, 0, 0, flags);
                _hookObjectDestroy = SetWinEventHook(EVENT_OBJECT_DESTROY, EVENT_OBJECT_DESTROY, IntPtr.Zero, _winEventProc, 0, 0, flags);

                _clipForm = new ClipboardListenerForm(OnClipboardChanged);
                _ = _clipForm.Handle;

                Application.Run();
            }
            catch { }
            finally
            {
                try { _clipForm?.Dispose(); _clipForm = null; } catch { }
                if (_hookDialogStart != IntPtr.Zero) { UnhookWinEvent(_hookDialogStart); _hookDialogStart = IntPtr.Zero; }
                if (_hookObjectShow != IntPtr.Zero) { UnhookWinEvent(_hookObjectShow); _hookObjectShow = IntPtr.Zero; }
                if (_hookObjectDestroy != IntPtr.Zero) { UnhookWinEvent(_hookObjectDestroy); _hookObjectDestroy = IntPtr.Zero; }
            }
        }

        /// <summary>
        /// Ultra-fast (<0.05ms) WinEvent callback. Never performs blocking Win32/UIA calls on the hook thread.
        /// </summary>
        private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            if (_disposed || hwnd == IntPtr.Zero) return;
            if (idObject != OBJID_WINDOW || idChild != CHILDID_SELF) return;

            long evKey = hwnd.ToInt64();
            _hwndDirtyGen.AddOrUpdate(evKey, 1, (_, v) => v + 1);
            _hwndOsEventGen.AddOrUpdate(evKey, 1, (_, v) => v + 1);
            if (eventType == EVENT_OBJECT_DESTROY)
            {
                if (_hotDialogs.TryRemove(evKey, out var deadRec)) ReleaseHotDialogCom(deadRec);
                _handledCooldown.TryRemove(evKey, out _);
                _hwndDirtyGen.TryRemove(evKey, out _);
                _hwndOsEventGen.TryRemove(evKey, out _);
                return;
            }

            // Fast zero-cost gate on the hook thread: when idle (no AutoPilot rules, no window triggers, no active dialog waiter),
            // do NOT enqueue background Win32/UIA3 inspections that would wake WPF ClientsAreListening on Revit/Office!
            if (!HasActiveRulesFast() && !HasActiveWindowTriggers() && Volatile.Read(ref _activeWaiters) <= 0)
                return;

            // Enqueue non-blockingly for MTA background inspection + AutoPilot evaluation
            _eventQueue.TryAdd((hwnd, eventType, Environment.TickCount64));
        }

        private readonly ConcurrentDictionary<long, long> _hwndDirtyGen = new ConcurrentDictionary<long, long>();
        private readonly ConcurrentDictionary<long, long> _hwndOsEventGen = new ConcurrentDictionary<long, long>();

        public long GetWindowDirtyGen(IntPtr hwnd)
        {
            return _hwndDirtyGen.TryGetValue(hwnd.ToInt64(), out var gen) ? gen : 0;
        }

        /// <summary>
        /// Pure OS-observed WinEvent generation counter (never bumped by self-inflicted MarkWindowDirty),
        /// used by LoopGuard to distinguish real OS UI activity from no-op clicks.
        /// </summary>
        public long GetWindowOsEventGen(IntPtr hwnd)
        {
            return _hwndOsEventGen.TryGetValue(hwnd.ToInt64(), out var gen) ? gen : 0;
        }

        public long MarkWindowDirty(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return 0;
            return _hwndDirtyGen.AddOrUpdate(hwnd.ToInt64(), 1, (_, v) => v + 1);
        }

        private void ProcessEventsLoop()
        {
            while (!_disposed)
            {
                (IntPtr Hwnd, uint EventId, long EventTick) item;
                try
                {
                    item = _eventQueue.Take();
                }
                catch
                {
                    break;
                }

                try
                {
                    HandleWindowEvent(item.Hwnd, item.EventId, item.EventTick);
                }
                catch { }
            }
        }

        private void HandleWindowEvent(IntPtr hwnd, uint eventId, long eventTick)
        {
            if (!Win32Input.IsWindow(hwnd) || !Win32Input.IsWindowVisible(hwnd) || Win32Input.IsIconic(hwnd))
                return;
            if (Win32Input.IsWindowCloaked(hwnd))
                return;
            if (!Win32Input.IsWindowOnVirtualScreen(hwnd, out var rect))
                return;

            int w = rect.Right - rect.Left;
            int h = rect.Bottom - rect.Top;
            if (w < 60 || h < 35) return;

            var cls = Win32Input.GetWindowClassFast(hwnd);
            if (string.Equals(cls, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cls, "tooltips_class32", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cls, "SysShadow", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cls, "ComboLBox", StringComparison.OrdinalIgnoreCase) ||
                cls.StartsWith("Afx:MiniFrame", StringComparison.OrdinalIgnoreCase) ||
                cls.StartsWith("Afx:ControlBar", StringComparison.OrdinalIgnoreCase) ||
                cls.StartsWith("wetype.", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var owner = Win32Input.GetWindow(hwnd, GW_OWNER);
            bool isDialogClass = string.Equals(cls, "#32770", StringComparison.OrdinalIgnoreCase);
            bool isDialogEvent = eventId == EVENT_SYSTEM_DIALOGSTART;
            bool isManagedPopup = cls.StartsWith("HwndWrapper[", StringComparison.OrdinalIgnoreCase) ||
                                  cls.StartsWith("WindowsForms10.Window.", StringComparison.OrdinalIgnoreCase);
            bool hasActiveRules = HasActiveRules();
            bool hasWinTriggers = HasActiveWindowTriggers();
            bool hasWaiters = Volatile.Read(ref _activeWaiters) > 0;

            // Zero-intrusion idle guard: never probe background windows when nothing is watching!
            if (!hasActiveRules && !hasWinTriggers && !hasWaiters)
            {
                return;
            }

            if (!isDialogEvent && !isDialogClass && owner == IntPtr.Zero && !(hasActiveRules && isManagedPopup))
            {
                return;
            }

            var procName = SafetyGuard.GetProcessNameForWindow(hwnd);
            if (_guard.IsProcessBlocked(procName)) return;

            // Only inspect processes targeted by an armed rule, a window trigger, or an active WaitForNextEvent caller
            if (!hasWaiters && !MatchesArmedRuleOrWindowTrigger(procName)) return;

            // Passive hook uses L0 Win32 + DirectUIHWND TaskDialog only (allowWpfUia3=false) so random WPF popups never wake ClientsAreListening!
            var rec = InspectDialogLive(hwnd, allowWpfUia3: false);
            if (rec == null) return;

            if (rec.Buttons.Count == 0 && (rec.Source == "Win32" || isManagedPopup))
            {
                Thread.Sleep(18);
                if (!Win32Input.IsWindow(hwnd)) return;
                rec = InspectDialogLive(hwnd, allowWpfUia3: false) ?? rec;
            }

            StoreHotDialog(rec);
            SignalDialogArrived();
            if (hasWinTriggers) EvaluateWindowTriggers(rec);

            if (hasActiveRules)
            {
                TryRunAutoPilot(rec, eventTick);
            }
        }

        private void SignalDialogArrived()
        {
            lock (_waitLock)
            {
                _eventGeneration++;
                Monitor.PulseAll(_waitLock);
            }
        }

        public long CurrentEventGeneration
        {
            get { lock (_waitLock) { return _eventGeneration; } }
        }

        /// <summary>
        /// Zero-polling wait: wakes within <1ms when SetWinEventHook detects a new dialog/window.
        /// </summary>
        public bool WaitForNextEvent(long lastGeneration, int timeoutMs)
        {
            Interlocked.Increment(ref _activeWaiters);
            try
            {
                lock (_waitLock)
                {
                    if (_eventGeneration != lastGeneration) return true;
                    return Monitor.Wait(_waitLock, Math.Max(1, timeoutMs));
                }
            }
            finally
            {
                Interlocked.Decrement(ref _activeWaiters);
            }
        }

        public HotDialogRecord? GetHotDialog(IntPtr hwnd, int maxAgeMs = 1200)
        {
            if (_hotDialogs.TryGetValue(hwnd.ToInt64(), out var rec))
            {
                if (Win32Input.IsWindow(hwnd) && Win32Input.IsWindowVisible(hwnd) &&
                    Environment.TickCount64 - rec.CapturedAtTick <= maxAgeMs)
                {
                    return rec;
                }
                _hotDialogs.TryRemove(hwnd.ToInt64(), out _);
            }
            return null;
        }

        /// <summary>
        /// Dual-engine dialog inspector:
        /// L0: Pure Win32 EnumChildWindows (<1ms, zero UIA) for #32770 / MFC / WinForms.
        /// L1: Native COM UIA 3.0 single-packet FindAllBuildCache (~8-20ms) for DirectUIHWND (Revit TaskDialog) / WPF.
        /// </summary>
        public HotDialogRecord? InspectDialogLive(IntPtr hwnd, bool allowWpfUia3 = true)
        {
            if (hwnd == IntPtr.Zero || !Win32Input.IsWindow(hwnd)) return null;
            var sw = Stopwatch.StartNew();

            var w32 = Win32Input.InspectWin32DialogFast(hwnd);
            var rec = new HotDialogRecord
            {
                Hwnd = w32.Hwnd,
                OwnerHwnd = w32.OwnerHwnd,
                ProcessName = w32.ProcessName,
                Title = w32.Title,
                ClassName = w32.ClassName,
                IsModalBlocking = w32.IsModalBlocking,
                WindowRect = w32.WindowRect,
                Texts = new List<string>(w32.Texts),
                Source = "Win32"
            };

            int nextId = 1;
            foreach (var c in w32.Controls)
            {
                var snap = new NodeSnapshot
                {
                    Id = nextId++,
                    ParentId = 0,
                    Depth = 1,
                    Role = c.Role,
                    Name = c.Name,
                    AutomationId = c.CtrlId > 0 ? c.CtrlId.ToString() : string.Empty,
                    ClassName = c.ClassName,
                    Value = string.Equals(c.Role, "Edit", StringComparison.OrdinalIgnoreCase) ? c.RawText : null,
                    IsEnabled = c.IsEnabled,
                    IsOffscreen = false,
                    ToggleState = c.ToggleState,
                    NativeHwnd = c.NativeHwnd,
                    Rect = c.Rect,
                    Patterns = string.Equals(c.Role, "Button", StringComparison.OrdinalIgnoreCase)
                        ? new List<string> { "Win32.WM_COMMAND" }
                        : new List<string>()
                };
                rec.Controls.Add(snap);
                if (string.Equals(c.Role, "Button", StringComparison.OrdinalIgnoreCase))
                {
                    rec.Buttons.Add(snap);
                }
            }

            // If dialog hosts DirectUIHWND (Revit TaskDialog!) or WPF/WebView with no native Win32 buttons, run single-packet UIA 3.0!
            // During passive WinEvent hooks (allowWpfUia3=false), only probe genuine DirectUIHWND TaskDialogs so WPF apps are never poisoned with ClientsAreListening!
            bool needsUia3 = w32.HasDirectUiHost || (allowWpfUia3 && w32.HasWpfOrWebHost && rec.Buttons.Count == 0);
            if (needsUia3)
            {
                var uiaScan = _uia3.InspectDialogFast(hwnd, w32.WindowRect);
                if (uiaScan.Texts.Count > 0)
                {
                    var seen = new HashSet<string>(rec.Texts, StringComparer.Ordinal);
                    foreach (var t in uiaScan.Texts)
                    {
                        if (seen.Add(t)) rec.Texts.Add(t);
                    }
                }
                if (uiaScan.Controls.Count > 0)
                {
                    rec.Controls.Clear();
                    rec.Buttons.Clear();
                    rec.Uia3Elements.Clear();
                    foreach (var ctrl in uiaScan.Controls)
                    {
                        rec.Controls.Add(ctrl);
                        if (uiaScan.Elements.TryGetValue(ctrl.Id, out var el))
                        {
                            rec.Uia3Elements[ctrl.Id] = el;
                        }
                        if (string.Equals(ctrl.Role, "Button", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(ctrl.Role, "Hyperlink", StringComparison.OrdinalIgnoreCase))
                        {
                            rec.Buttons.Add(ctrl);
                        }
                    }
                    rec.Source = w32.HasDirectUiHost ? "UIA3.TaskDialog" : "UIA3.WPF";
                }
            }

            rec.InspectElapsedMs = sw.ElapsedMilliseconds;
            rec.CapturedAtTick = Environment.TickCount64;
            StoreHotDialog(rec);
            return rec;
        }

        private void StoreHotDialog(HotDialogRecord rec)
        {
            if (_hotDialogs.TryGetValue(rec.Hwnd, out var prev) && !ReferenceEquals(prev, rec))
                ReleaseHotDialogCom(prev);
            _hotDialogs[rec.Hwnd] = rec;
            if (_hotDialogs.Count > 32) SweepStaleHotDialogs(8000);
        }

        private static void ReleaseHotDialogCom(HotDialogRecord? rec)
        {
            if (rec == null || rec.Uia3Elements.Count == 0) return;
            foreach (var el in rec.Uia3Elements.Values)
            {
                try { if (el != null && Marshal.IsComObject(el)) Marshal.ReleaseComObject(el); } catch { }
            }
            rec.Uia3Elements.Clear();
        }

        private void SweepStaleHotDialogs(long maxAgeMs)
        {
            long now = Environment.TickCount64;
            foreach (var kv in _hotDialogs)
            {
                if (now - kv.Value.CapturedAtTick > maxAgeMs || !Win32Input.IsWindow(new IntPtr(kv.Key)))
                {
                    if (_hotDialogs.TryRemove(kv.Key, out var dead)) ReleaseHotDialogCom(dead);
                }
            }
            foreach (var kv in _handledCooldown)
            {
                if (now - kv.Value > 60000) _handledCooldown.TryRemove(kv.Key, out _);
            }
        }

        public void ReleaseIdleResources()
        {
            foreach (var kv in _hotDialogs)
            {
                if (_hotDialogs.TryRemove(kv.Key, out var rec)) ReleaseHotDialogCom(rec);
            }
            _handledCooldown.Clear();
        }

        private bool HasActiveRulesFast()
        {
            lock (_rulesLock) return _rules.Count > 0;
        }

        private bool HasActiveWindowTriggers()
        {
            lock (_triggersLock)
            {
                for (int i = 0; i < _triggers.Count; i++)
                    if (string.Equals(_triggers[i].Kind, "window", StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
        }

        private bool MatchesArmedRuleOrWindowTrigger(string procName)
        {
            string norm = SafetyGuard.NormalizeProcessName(procName);
            lock (_rulesLock)
            {
                foreach (var r in _rules)
                {
                    if (string.IsNullOrWhiteSpace(r.Process)) return true;
                    if (string.Equals(SafetyGuard.NormalizeProcessName(r.Process), norm, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            lock (_triggersLock)
            {
                foreach (var t in _triggers)
                {
                    if (!string.Equals(t.Kind, "window", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrWhiteSpace(t.Process)) return true;
                    if (string.Equals(SafetyGuard.NormalizeProcessName(t.Process), norm, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            return false;
        }

        // --- DialogAutoPilot Management ---

        public object ArmRules(List<AutoPilotRule> newRules, bool replace, bool sweepExisting = true)
        {
            long now = Environment.TickCount64;
            foreach (var r in newRules)
            {
                if (string.IsNullOrWhiteSpace(r.Id))
                    r.Id = "rule-" + Guid.NewGuid().ToString("N").Substring(0, 6);
                if (r.ExpiresAtTick <= now)
                    r.ExpiresAtTick = now + 300_000; // default 5 min TTL
                r.Compile();
            }

            lock (_rulesLock)
            {
                if (replace) _rules.Clear();
                foreach (var r in newRules)
                {
                    _rules.RemoveAll(x => string.Equals(x.Id, r.Id, StringComparison.OrdinalIgnoreCase));
                    _rules.Add(r);
                }
            }

            int swept = sweepExisting ? SweepExistingWindows() : 0;
            return GetAutoPilotStatus(swept);
        }

        public object DisarmRules(string? ruleId = null)
        {
            lock (_rulesLock)
            {
                if (string.IsNullOrWhiteSpace(ruleId)) _rules.Clear();
                else _rules.RemoveAll(r => string.Equals(r.Id, ruleId.Trim(), StringComparison.OrdinalIgnoreCase));
            }
            if (!HasActiveRulesFast()) ReleaseIdleResources();
            return GetAutoPilotStatus(0);
        }

        public object GetAutoPilotStatus(int lastSwept = 0)
        {
            long now = Environment.TickCount64;
            List<object> activeRules;
            lock (_rulesLock)
            {
                _rules.RemoveAll(r => r.ExpiresAtTick <= now || (r.MaxHits > 0 && r.Hits >= r.MaxHits));
                activeRules = _rules.Select(r => (object)new
                {
                    id = r.Id,
                    process = r.Process,
                    titleRegex = r.TitleRegex,
                    bodyRegex = r.BodyRegex,
                    buttonRegex = r.ButtonRegex,
                    action = r.Action,
                    hits = r.Hits,
                    maxHits = r.MaxHits,
                    remainingMs = Math.Max(0, r.ExpiresAtTick - now)
                }).ToList();
            }

            int historyCount;
            lock (_historyLock) historyCount = _history.Count;

            return new
            {
                armed = activeRules.Count > 0,
                ruleCount = activeRules.Count,
                rules = activeRules,
                historyCount,
                sweptImmediately = lastSwept,
                hotDialogCount = _hotDialogs.Count
            };
        }

        public List<AutoPilotLogEntry> GetHistory(bool clear = false)
        {
            lock (_historyLock)
            {
                var copy = new List<AutoPilotLogEntry>(_history);
                if (clear) _history.Clear();
                return copy;
            }
        }

        private bool HasActiveRules()
        {
            long now = Environment.TickCount64;
            lock (_rulesLock)
            {
                for (int i = _rules.Count - 1; i >= 0; i--)
                {
                    var r = _rules[i];
                    if (r.ExpiresAtTick <= now || (r.MaxHits > 0 && r.Hits >= r.MaxHits))
                        _rules.RemoveAt(i);
                }
                return _rules.Count > 0;
            }
        }

        public int SweepExistingWindows()
        {
            if (!HasActiveRules()) return 0;
            int selfPid = Environment.ProcessId;
            int handled = 0;
            var candidates = new List<IntPtr>();

            EnumWindows((h, _) =>
            {
                if (!Win32Input.IsWindowVisible(h) || Win32Input.IsIconic(h)) return true;
                if (Win32Input.IsWindowCloaked(h)) return true;
                GetWindowThreadProcessId(h, out var pid);
                if (pid == selfPid) return true;
                if (!Win32Input.IsWindowOnVirtualScreen(h, out var r)) return true;
                if (r.Right - r.Left < 60 || r.Bottom - r.Top < 35) return true;

                var cls = Win32Input.GetWindowClassFast(h);
                var owner = Win32Input.GetWindow(h, GW_OWNER);
                bool looksDialog = string.Equals(cls, "#32770", StringComparison.OrdinalIgnoreCase) ||
                                   owner != IntPtr.Zero ||
                                   cls.StartsWith("HwndWrapper[", StringComparison.OrdinalIgnoreCase) ||
                                   cls.StartsWith("WindowsForms10.Window.", StringComparison.OrdinalIgnoreCase);
                if (looksDialog) candidates.Add(h);
                return true;
            }, IntPtr.Zero);

            foreach (var h in candidates)
            {
                var rec = InspectDialogLive(h);
                if (rec != null && TryRunAutoPilot(rec, Environment.TickCount64))
                {
                    handled++;
                }
            }
            return handled;
        }

        private bool TryRunAutoPilot(HotDialogRecord rec, long startedTick)
        {
            if (!_guard.IsProcessAuthorizedForWrite(rec.ProcessName)) return false;

            long now = Environment.TickCount64;
            if (_handledCooldown.TryGetValue(rec.Hwnd, out var lastTick) && now - lastTick < 350)
                return false;

            string body = string.Join("\n", rec.Texts);
            AutoPilotRule? matched = null;

            lock (_rulesLock)
            {
                foreach (var r in _rules)
                {
                    if (r.ExpiresAtTick <= now || (r.MaxHits > 0 && r.Hits >= r.MaxHits)) continue;
                    if (!string.IsNullOrWhiteSpace(r.Process) &&
                        !rec.ProcessName.Contains(r.Process.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (r.CompiledTitle != null && !r.CompiledTitle.IsMatch(rec.Title)) continue;
                    if (r.CompiledBody != null && !r.CompiledBody.IsMatch(body) && !r.CompiledBody.IsMatch(rec.Title)) continue;
                    matched = r;
                    break;
                }
            }

            if (matched == null) return false;

            var hwnd = new IntPtr(rec.Hwnd);
            string clickedButton = "";
            string method = "";
            bool ok = false;

            if (string.Equals(matched.Action, "close", StringComparison.OrdinalIgnoreCase))
            {
                if (rec.Buttons.Any(b => b.IsEnabled && _guard.IsDangerousSemantic(b.Name))) return false;
                Win32Input.PerformWindowAction(hwnd, "close");
                method = "Win32.WM_CLOSE";
                ok = true;
            }
            else if (string.Equals(matched.Action, "keys", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(matched.Keys))
            {
                // DangerGuard rail: never send confirming keys (e.g. Enter/Alt+Y) into a dialog containing destructive buttons
                if (rec.Buttons.Any(b => b.IsEnabled && _guard.IsDangerousSemantic(b.Name))) return false;
                method = Win32Input.BackgroundOrPhysicalSendKeys(hwnd, hwnd, matched.Keys, _guard.AllowPhysicalFallback, _guard);
                clickedButton = matched.Keys;
                ok = true;
            }
            else
            {
                NodeSnapshot? btn = null;
                if (matched.CompiledButton != null)
                {
                    btn = rec.Buttons.FirstOrDefault(b => b.IsEnabled && matched.CompiledButton.IsMatch((b.Name ?? "").Trim()));
                }
                else
                {
                    btn = rec.Buttons.FirstOrDefault(b => b.IsEnabled);
                }

                if (btn != null)
                {
                    // DangerGuard rail: AutoPilot NEVER auto-clicks destructive buttons!
                    if (_guard.IsDangerousSemantic(btn.Name)) return false;
                    ok = ExecuteFastDialogButtonClick(rec, btn, out method);
                    clickedButton = btn.Name;
                }
            }

            if (!ok) return false;

            _handledCooldown[rec.Hwnd] = Environment.TickCount64;
            Interlocked.Increment(ref matched.Hits);
            if (_hotDialogs.TryRemove(rec.Hwnd, out var doneRec)) ReleaseHotDialogCom(doneRec);

            long elapsed = Math.Max(0, Environment.TickCount64 - startedTick);
            var entry = new AutoPilotLogEntry
            {
                TimestampUtc = DateTime.UtcNow.ToString("o"),
                RuleId = matched.Id,
                Hwnd = rec.Hwnd,
                ProcessName = rec.ProcessName,
                Title = rec.Title,
                BodyPreview = body.Length <= 140 ? body : body.Substring(0, 140) + "...",
                Action = matched.Action,
                ClickedButton = clickedButton,
                Method = method,
                ElapsedMs = elapsed
            };

            lock (_historyLock)
            {
                if (_history.Count >= 100) _history.RemoveAt(0);
                _history.Add(entry);
            }

            _hud.ShowRunning(hwnd, rec.Title, $"⚡ 自动消解 → {(string.IsNullOrEmpty(clickedButton) ? matched.Action : clickedButton)} ({elapsed}ms)");
            return true;
        }

        public bool ExecuteFastDialogButtonClick(HotDialogRecord rec, NodeSnapshot btn, out string method)
        {
            var dlgHwnd = new IntPtr(rec.Hwnd);

            // L0-A: Native Win32 button HWND -> non-blocking PostMessage(WM_COMMAND, BN_CLICKED) (<0.1ms!)
            if (btn.NativeHwnd != 0 && btn.NativeHwnd != rec.Hwnd)
            {
                if (Win32Input.BackgroundButtonClick(new IntPtr(btn.NativeHwnd)))
                {
                    method = "Win32.WM_COMMAND";
                    return true;
                }
            }

            // L0-B: UIA 3.0 InvokePattern (TaskDialog DirectUIHWND / WPF Dialog, hard TransactionTimeout=800ms)
            if (rec.Uia3Elements.TryGetValue(btn.Id, out var el))
            {
                if (Uia3Engine.TryInvokeFast(el, out bool sync, waitMs: 140))
                {
                    method = sync ? "UIA3.InvokePattern" : "UIA3.InvokePattern(Async)";
                    return true;
                }
            }

            // L1: Standard #32770 Dialog Command ID fallback (IDOK=1, IDCANCEL=2, IDYES=6, IDNO=7, IDCLOSE=8)
            if (int.TryParse(btn.AutomationId, out int cmdId) && cmdId > 0 && cmdId <= 20 &&
                string.Equals(rec.ClassName, "#32770", StringComparison.OrdinalIgnoreCase))
            {
                if (Win32Input.PostDialogCommand(dlgHwnd, cmdId))
                {
                    method = $"Win32.WM_COMMAND(ID={cmdId})";
                    return true;
                }
            }

            // L2: Background client coordinate click (never steals focus)
            if (btn.Rect.Width > 0 && btn.Rect.Height > 0)
            {
                int cx = btn.Rect.X + btn.Rect.Width / 2;
                int cy = btn.Rect.Y + btn.Rect.Height / 2;
                Win32Input.BackgroundClick(dlgHwnd, cx, cy, "left", 1);
                method = "Win32.PostMessageClick";
                return true;
            }

            method = "None";
            return false;
        }

        // --- Desktop Event Triggers (window / clipboard / visual WGC region) ---

        public object AddTrigger(DesktopTriggerRule rule)
        {
            long now = Environment.TickCount64;
            if (string.IsNullOrWhiteSpace(rule.Id))
                rule.Id = "trg-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            if (rule.ExpiresAtTick <= now)
                rule.ExpiresAtTick = now + 600_000;
            rule.IntervalMs = Math.Clamp(rule.IntervalMs <= 0 ? 150 : rule.IntervalMs, 40, 5000);
            rule.Compile();

            bool needVisualLoop = string.Equals(rule.Kind, "visual", StringComparison.OrdinalIgnoreCase);
            lock (_triggersLock)
            {
                _triggers.RemoveAll(t => string.Equals(t.Id, rule.Id, StringComparison.OrdinalIgnoreCase));
                _triggers.Add(rule);
            }
            if (needVisualLoop) EnsureVisualTriggerThread();
            return ListTriggers();
        }

        public object RemoveTrigger(string? id = null)
        {
            lock (_triggersLock)
            {
                if (string.IsNullOrWhiteSpace(id)) _triggers.Clear();
                else _triggers.RemoveAll(t => string.Equals(t.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
            }
            return ListTriggers();
        }

        public object ListTriggers()
        {
            long now = Environment.TickCount64;
            lock (_triggersLock)
            {
                _triggers.RemoveAll(t => t.ExpiresAtTick <= now || (t.MaxHits > 0 && t.Hits >= t.MaxHits));
                var items = _triggers.Select(t => (object)new
                {
                    id = t.Id,
                    kind = t.Kind,
                    process = t.Process,
                    pattern = t.Pattern,
                    hwnd = t.Hwnd,
                    minDiff = t.MinDiff,
                    hits = t.Hits,
                    maxHits = t.MaxHits,
                    remainingMs = Math.Max(0, t.ExpiresAtTick - now)
                }).ToList();
                return new { ok = true, count = items.Count, triggers = items, eventCount = _triggerEvents.Count };
            }
        }

        public List<DesktopTriggerEvent> GetTriggerEvents(bool clear = false)
        {
            lock (_triggersLock)
            {
                var copy = new List<DesktopTriggerEvent>(_triggerEvents);
                if (clear) _triggerEvents.Clear();
                return copy;
            }
        }

        private void RecordTriggerEvent(DesktopTriggerEvent ev)
        {
            lock (_triggersLock)
            {
                if (_triggerEvents.Count >= 120) _triggerEvents.RemoveAt(0);
                _triggerEvents.Add(ev);
            }
        }

        private void EvaluateWindowTriggers(HotDialogRecord rec)
        {
            long now = Environment.TickCount64;
            string combined = rec.Title + "\n" + string.Join("\n", rec.Texts);
            List<DesktopTriggerRule> matched;
            lock (_triggersLock)
            {
                matched = _triggers.Where(t =>
                    string.Equals(t.Kind, "window", StringComparison.OrdinalIgnoreCase) &&
                    t.ExpiresAtTick > now && (t.MaxHits <= 0 || t.Hits < t.MaxHits) &&
                    (string.IsNullOrWhiteSpace(t.Process) || rec.ProcessName.Contains(t.Process.Trim(), StringComparison.OrdinalIgnoreCase)) &&
                    (t.CompiledPattern == null || t.CompiledPattern.IsMatch(combined))).ToList();
            }
            foreach (var t in matched)
            {
                Interlocked.Increment(ref t.Hits);
                RecordTriggerEvent(new DesktopTriggerEvent
                {
                    TimestampUtc = DateTime.UtcNow.ToString("o"),
                    TriggerId = t.Id,
                    Kind = "window",
                    Hwnd = rec.Hwnd,
                    ProcessName = rec.ProcessName,
                    Summary = $"{rec.Title}: {(combined.Length > 120 ? combined.Substring(0, 120) + "..." : combined)}"
                });
            }
        }

        private void OnClipboardChanged()
        {
            long now = Environment.TickCount64;
            bool anyClip;
            lock (_triggersLock)
            {
                anyClip = _triggers.Any(t => string.Equals(t.Kind, "clipboard", StringComparison.OrdinalIgnoreCase) &&
                                             t.ExpiresAtTick > now && (t.MaxHits <= 0 || t.Hits < t.MaxHits));
            }
            if (!anyClip) return;

            string text;
            try { text = Win32Input.ClipboardGetText(); } catch { return; }
            if (string.IsNullOrEmpty(text)) return;

            List<DesktopTriggerRule> matched;
            lock (_triggersLock)
            {
                matched = _triggers.Where(t =>
                    string.Equals(t.Kind, "clipboard", StringComparison.OrdinalIgnoreCase) &&
                    t.ExpiresAtTick > now && (t.MaxHits <= 0 || t.Hits < t.MaxHits) &&
                    (t.CompiledPattern == null || t.CompiledPattern.IsMatch(text))).ToList();
            }
            foreach (var t in matched)
            {
                Interlocked.Increment(ref t.Hits);
                RecordTriggerEvent(new DesktopTriggerEvent
                {
                    TimestampUtc = DateTime.UtcNow.ToString("o"),
                    TriggerId = t.Id,
                    Kind = "clipboard",
                    Summary = text.Length <= 160 ? text : text.Substring(0, 160) + "..."
                });
            }
        }

        private void EnsureVisualTriggerThread()
        {
            if (_visualTriggerThread != null || _gpu == null) return;
            _visualTriggerThread = new Thread(VisualTriggerLoop)
            {
                IsBackground = true,
                Name = "WinCuaVisualTriggers"
            };
            _visualTriggerThread.SetApartmentState(ApartmentState.MTA);
            _visualTriggerThread.Start();
        }

        private void VisualTriggerLoop()
        {
            while (!_disposed)
            {
                long now = Environment.TickCount64;
                List<DesktopTriggerRule> active;
                lock (_triggersLock)
                {
                    _triggers.RemoveAll(t => t.ExpiresAtTick <= now || (t.MaxHits > 0 && t.Hits >= t.MaxHits));
                    active = _triggers.Where(t => string.Equals(t.Kind, "visual", StringComparison.OrdinalIgnoreCase) && t.Hwnd != 0).ToList();
                }

                if (active.Count == 0)
                {
                    Thread.Sleep(150);
                    continue;
                }

                foreach (var t in active)
                {
                    if (now - t.LastPollTick < t.IntervalMs) continue;
                    t.LastPollTick = now;
                    var frame = _gpu?.TryCaptureWindow(new IntPtr(t.Hwnd), waitNewFrameMs: 8);
                    if (frame == null) continue;
                    if (t.LastVisualFrame != null)
                    {
                        System.Drawing.Rectangle? reg = (t.RegionX.HasValue && t.RegionY.HasValue && t.RegionW.HasValue && t.RegionH.HasValue)
                            ? new System.Drawing.Rectangle(t.RegionX.Value, t.RegionY.Value, t.RegionW.Value, t.RegionH.Value)
                            : null;
                        var (diff, _, _) = VisionEngine.ComputeBgraGridDiff(t.LastVisualFrame, frame, reg);
                        if (diff >= t.MinDiff)
                        {
                            Interlocked.Increment(ref t.Hits);
                            RecordTriggerEvent(new DesktopTriggerEvent
                            {
                                TimestampUtc = DateTime.UtcNow.ToString("o"),
                                TriggerId = t.Id,
                                Kind = "visual",
                                Hwnd = t.Hwnd,
                                ProcessName = SafetyGuard.GetProcessNameForWindow(new IntPtr(t.Hwnd)),
                                Summary = $"Visual change detected (diffRatio={diff})",
                                DiffRatio = diff
                            });
                        }
                    }
                    t.LastVisualFrame = frame;
                }
                Thread.Sleep(40);
            }
        }

        private sealed class ClipboardListenerForm : Form
        {
            private readonly Action _onChanged;
            private const int WM_CLIPBOARDUPDATE = 0x031D;

            public ClipboardListenerForm(Action onChanged)
            {
                _onChanged = onChanged;
                ShowInTaskbar = false;
                FormBorderStyle = FormBorderStyle.None;
                Opacity = 0;
                Size = new System.Drawing.Size(1, 1);
            }

            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                try { AddClipboardFormatListener(Handle); } catch { }
            }

            protected override void OnHandleDestroyed(EventArgs e)
            {
                try { RemoveClipboardFormatListener(Handle); } catch { }
                base.OnHandleDestroyed(e);
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_CLIPBOARDUPDATE)
                {
                    try { _onChanged(); } catch { }
                }
                base.WndProc(ref m);
            }

            [DllImport("user32.dll", SetLastError = true)]
            private static extern bool AddClipboardFormatListener(IntPtr hwnd);

            [DllImport("user32.dll", SetLastError = true)]
            private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
        }

        public void Dispose()
        {
            if (_disposed) return;
            try { _hotSweepTimer?.Dispose(); _hotSweepTimer = null; } catch { }
            ReleaseIdleResources();
            _disposed = true;
            _eventQueue.CompleteAdding();
            if (_hookThreadId != 0)
            {
                try { PostThreadMessage(_hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero); } catch { }
            }
        }

        private const uint EVENT_SYSTEM_DIALOGSTART = 0x0010;
        private const uint EVENT_OBJECT_DESTROY = 0x8001;
        private const uint EVENT_OBJECT_SHOW = 0x8002;
        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
        private const int OBJID_WINDOW = 0;
        private const int CHILDID_SELF = 0;
        private const uint GW_OWNER = 4;
        private const uint WM_QUIT = 0x0012;

        private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool PostThreadMessage(uint idThread, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();
    }
}

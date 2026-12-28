using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace WinCuaDriver
{
    public sealed class LoopCheckResult
    {
        public bool LoopDetected { get; set; }
        public int ConsecutiveStagnantCount { get; set; }
        public string ActionSignature { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public string[] SuggestedRecoveries { get; set; } = Array.Empty<string>();
        public long Hwnd { get; set; }
    }

    /// <summary>
    /// Per-HWND stagnant-action and frozen-UI loop detector.
    /// Tracks a 16-entry ring buffer of (actionSig, uiDirtyGen, quantizedGridHash) tuples per window
    /// to catch repeated no-op actions or completely frozen surfaces before wasting agent turns.
    /// </summary>
    public sealed class LoopGuard
    {
        private const int RingCapacity = 16;

        private static readonly string[] DefaultRecoveries =
        {
            "zoom_inspect",
            "ocr_tier4_or_grounder",
            "check_modal_dialog",
            "scroll_or_replan_system2"
        };

        private sealed class LoopEntry
        {
            public string ActionSig { get; init; } = string.Empty;
            public long UiDirtyGen { get; init; }
            public string GridHash { get; init; } = string.Empty;
            public byte[]? Grid32 { get; init; }
            public long TickMs { get; init; }
            public bool StateChanged { get; init; }
        }

        private sealed class WindowLoopState
        {
            public readonly object Lock = new();
            public readonly LoopEntry?[] Ring = new LoopEntry?[RingCapacity];
            public int Head;
            public int Count;
            public int LoopTriggerCount;
            public long LastLoopTickMs;
            public bool LastLoopDetected;
            public string[] LastRecoveries = Array.Empty<string>();

            public LoopEntry? GetLatestUnlocked()
            {
                if (Count == 0) return null;
                int idx = (Head - 1 + RingCapacity) % RingCapacity;
                return Ring[idx];
            }

            public void PushUnlocked(LoopEntry entry)
            {
                Ring[Head] = entry;
                Head = (Head + 1) % RingCapacity;
                if (Count < RingCapacity) Count++;
            }

            public LoopEntry? GetFromNewestUnlocked(int offsetFromNewest)
            {
                if (offsetFromNewest < 0 || offsetFromNewest >= Count) return null;
                int idx = (Head - 1 - offsetFromNewest + RingCapacity * 2) % RingCapacity;
                return Ring[idx];
            }

            public List<LoopEntry> SnapshotChronologicalUnlocked()
            {
                var list = new List<LoopEntry>(Count);
                int start = Count < RingCapacity ? 0 : Head;
                for (int i = 0; i < Count; i++)
                {
                    var e = Ring[(start + i) % RingCapacity];
                    if (e != null) list.Add(e);
                }
                return list;
            }
        }

        private readonly ConcurrentDictionary<long, WindowLoopState> _windows = new();

        public static string ComputeGridHash(byte[]? grid32)
        {
            if (grid32 == null || grid32.Length == 0)
                return "empty";

            const ulong offsetBasis = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            ulong hash = offsetBasis;

            for (int i = 0; i < grid32.Length; i++)
            {
                hash ^= (byte)(grid32[i] >> 3);
                hash *= prime;
            }

            return hash.ToString("x16");
        }

        public LoopCheckResult RecordAndEvaluate(
            IntPtr hwnd,
            string actionSig,
            long uiDirtyGen,
            byte[]? grid32,
            int repeatThreshold = 3)
        {
            long hwndVal = hwnd.ToInt64();
            string normalizedSig = string.IsNullOrWhiteSpace(actionSig) ? "unknown" : actionSig.Trim();
            int threshold = Math.Clamp(repeatThreshold, 1, RingCapacity);
            string gridHash = ComputeGridHash(grid32);
            long now = Environment.TickCount64;

            if (_windows.Count > 32)
            {
                foreach (var k in _windows.Keys.ToArray())
                {
                    if (k != hwndVal && !Win32Input.IsWindow(new IntPtr(k)))
                        _windows.TryRemove(k, out _);
                }
            }

            var state = _windows.GetOrAdd(hwndVal, _ => new WindowLoopState());

            lock (state.Lock)
            {
                var prev = state.GetLatestUnlocked();
                bool visualProgressed = false;
                if (prev == null)
                {
                    visualProgressed = true;
                }
                else if (grid32 == null)
                {
                    // Capture transiently unavailable — do not fabricate a false loop or false reset
                    return new LoopCheckResult
                    {
                        LoopDetected = state.LastLoopDetected,
                        ConsecutiveStagnantCount = CountTrailingStagnantUnlocked(state),
                        ActionSignature = normalizedSig,
                        Reason = "capture_unavailable",
                        SuggestedRecoveries = state.LastLoopDetected ? (string[])state.LastRecoveries.Clone() : Array.Empty<string>(),
                        Hwnd = hwndVal
                    };
                }
                else if (prev.Grid32 != null && prev.Grid32.Length == grid32.Length && grid32.Length == 32 * 32 * 3)
                {
                    // Use thresholded changedCells (>=3 cells exceeding minLumaDelta=18) so 2-LSB uniform noise cannot defeat stagnation detection!
                    var cmp = VisionEngine.CompareLumaGrid32(prev.Grid32, grid32, minLumaDelta: 18);
                    visualProgressed = cmp.changedCells >= 3 || (cmp.changedCells >= 1 && cmp.diffRatio >= 0.015);
                }
                else
                {
                    visualProgressed = !string.Equals(prev.GridHash, gridHash, StringComparison.Ordinal);
                }

                bool stateChanged = prev == null
                    || prev.UiDirtyGen != uiDirtyGen
                    || visualProgressed;

                state.PushUnlocked(new LoopEntry
                {
                    ActionSig = normalizedSig,
                    UiDirtyGen = uiDirtyGen,
                    GridHash = gridHash,
                    Grid32 = grid32 != null ? (byte[])grid32.Clone() : null,
                    TickMs = now,
                    StateChanged = stateChanged
                });

                if (stateChanged)
                {
                    state.LastLoopDetected = false;
                    state.LastRecoveries = Array.Empty<string>();
                    return new LoopCheckResult
                    {
                        LoopDetected = false,
                        ConsecutiveStagnantCount = 0,
                        ActionSignature = normalizedSig,
                        Reason = "state_changed",
                        SuggestedRecoveries = Array.Empty<string>(),
                        Hwnd = hwndVal
                    };
                }

                // Count consecutive attempts of the same action where each subsequent attempt saw zero state change.
                // Example: attempt 1 (baseline) + attempt 2 (stagnant) + attempt 3 (stagnant) => 3 consecutive stagnant attempts.
                int sameActionStagnantTail = 0;
                for (int i = 0; i < state.Count; i++)
                {
                    var e = state.GetFromNewestUnlocked(i);
                    if (e == null || e.StateChanged) break;
                    if (!string.Equals(e.ActionSig, normalizedSig, StringComparison.OrdinalIgnoreCase)) break;
                    sameActionStagnantTail++;
                }
                var anchor = state.GetFromNewestUnlocked(sameActionStagnantTail);
                bool anchorMatchesSig = anchor != null && string.Equals(anchor.ActionSig, normalizedSig, StringComparison.OrdinalIgnoreCase);
                int sameActionAttempts = sameActionStagnantTail + (anchorMatchesSig ? 1 : 0);

                int anyStagnant = 0;
                for (int i = 0; i < state.Count; i++)
                {
                    var e = state.GetFromNewestUnlocked(i);
                    if (e == null || e.StateChanged) break;
                    anyStagnant++;
                }

                bool sameActionLoop = sameActionAttempts >= threshold;
                bool frozenSurfaceLoop = anyStagnant >= threshold + 1;

                if (sameActionLoop || frozenSurfaceLoop)
                {
                    state.LoopTriggerCount++;
                    state.LastLoopTickMs = now;
                    state.LastLoopDetected = true;
                    state.LastRecoveries = (string[])DefaultRecoveries.Clone();

                    string reason = sameActionLoop
                        ? $"Action '{normalizedSig}' repeated {sameActionAttempts} consecutive times with zero UIA/visual progress (dirtyGen={uiDirtyGen}, gridHash={gridHash})."
                        : $"Surface frozen across {anyStagnant} consecutive stagnant actions (last='{normalizedSig}', dirtyGen={uiDirtyGen}, gridHash={gridHash}).";

                    return new LoopCheckResult
                    {
                        LoopDetected = true,
                        ConsecutiveStagnantCount = sameActionLoop ? sameActionAttempts : anyStagnant,
                        ActionSignature = normalizedSig,
                        Reason = reason,
                        SuggestedRecoveries = (string[])DefaultRecoveries.Clone(),
                        Hwnd = hwndVal
                    };
                }

                state.LastLoopDetected = false;
                state.LastRecoveries = Array.Empty<string>();
                return new LoopCheckResult
                {
                    LoopDetected = false,
                    ConsecutiveStagnantCount = Math.Max(sameActionAttempts, anyStagnant),
                    ActionSignature = normalizedSig,
                    Reason = "stagnant_below_threshold",
                    SuggestedRecoveries = Array.Empty<string>(),
                    Hwnd = hwndVal
                };
            }
        }

        public void ClearLoopAlert(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            if (_windows.TryGetValue(hwnd.ToInt64(), out var st))
            {
                lock (st.Lock)
                {
                    st.LastLoopDetected = false;
                    st.LastRecoveries = Array.Empty<string>();
                }
            }
        }

        public object GetStatus(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                var summaries = new List<object>();
                int totalTriggers = 0;

                foreach (var kv in _windows.OrderBy(k => k.Key))
                {
                    var st = kv.Value;
                    lock (st.Lock)
                    {
                        totalTriggers += st.LoopTriggerCount;
                        var latest = st.GetLatestUnlocked();
                        int stagnant = CountTrailingStagnantUnlocked(st);
                        summaries.Add(new
                        {
                            hwnd = kv.Key,
                            entryCount = st.Count,
                            loopTriggers = st.LoopTriggerCount,
                            consecutiveStagnant = stagnant,
                            lastActionSig = latest?.ActionSig ?? string.Empty,
                            lastUiDirtyGen = latest?.UiDirtyGen ?? 0L,
                            lastGridHash = latest?.GridHash ?? string.Empty,
                            lastStateChanged = latest?.StateChanged ?? true,
                            lastTickMs = latest?.TickMs ?? 0L,
                            lastLoopTickMs = st.LastLoopTickMs
                        });
                    }
                }

                return new
                {
                    ok = true,
                    trackedWindows = summaries.Count,
                    totalLoopTriggers = totalTriggers,
                    windows = summaries
                };
            }

            long key = hwnd.ToInt64();
            if (!_windows.TryGetValue(key, out var state))
            {
                return new
                {
                    ok = true,
                    hwnd = key,
                    tracked = false,
                    loopDetected = false,
                    suggestedRecoveries = Array.Empty<string>(),
                    entryCount = 0,
                    loopTriggers = 0,
                    consecutiveStagnant = 0,
                    recentEntries = Array.Empty<object>()
                };
            }

            lock (state.Lock)
            {
                var entries = state.SnapshotChronologicalUnlocked()
                    .Select(e => (object)new
                    {
                        actionSig = e.ActionSig,
                        uiDirtyGen = e.UiDirtyGen,
                        gridHash = e.GridHash,
                        tickMs = e.TickMs,
                        stateChanged = e.StateChanged
                    })
                    .ToList();

                return new
                {
                    ok = true,
                    hwnd = key,
                    tracked = true,
                    loopDetected = state.LastLoopDetected,
                    suggestedRecoveries = state.LastRecoveries,
                    entryCount = entries.Count,
                    loopTriggers = state.LoopTriggerCount,
                    lastLoopTickMs = state.LastLoopTickMs,
                    consecutiveStagnant = CountTrailingStagnantUnlocked(state),
                    recentEntries = entries
                };
            }
        }

        public object Reset(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                int count = _windows.Count;
                _windows.Clear();
                return new { ok = true, clearedAll = true, clearedCount = count };
            }

            long key = hwnd.ToInt64();
            bool removed = _windows.TryRemove(key, out _);
            return new { ok = true, hwnd = key, cleared = removed };
        }

        private static int CountTrailingStagnantUnlocked(WindowLoopState state)
        {
            int count = 0;
            for (int i = 0; i < state.Count; i++)
            {
                var e = state.GetFromNewestUnlocked(i);
                if (e == null || e.StateChanged) break;
                count++;
            }
            return count;
        }
    }
}

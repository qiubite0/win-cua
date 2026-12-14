using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace WinCuaDriver
{
    public sealed class RouteOracleEntry
    {
        public string Key { get; set; } = string.Empty;
        public string PreferredRoute { get; set; } = string.Empty;
        public Dictionary<string, int> Successes { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> Failures { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public long LastLatencyMs { get; set; }
        public string UpdatedAtUtc { get; set; } = string.Empty;
    }

    /// <summary>
    /// Self-learning per-(process, windowClass, controlRole) execution route affinity oracle.
    /// Remembers which input channel (wm_command, uia3, legacy_ia, leaf_postmsg, physical) actually
    /// produced verified causal effects on tricky surfaces (Electron, WebView2, WeChat, Qt, Revit WPF),
    /// eliminating repeated "silent ghost clicks" on subsequent interactions.
    /// </summary>
    public sealed class RouteOracle
    {
        private readonly string _storePath;
        private readonly object _ioLock = new object();
        private readonly ConcurrentDictionary<string, RouteOracleEntry> _entries =
            new ConcurrentDictionary<string, RouteOracleEntry>(StringComparer.OrdinalIgnoreCase);

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };

        public RouteOracle(string stateDir)
        {
            Directory.CreateDirectory(stateDir);
            _storePath = Path.Combine(stateDir, "route-oracle.json");
            LoadFromDisk();
        }

        public static string BuildKey(string? processName, string? windowClass, string? controlRole)
        {
            var p = SafetyGuard.NormalizeProcessName(processName);
            var c = NormalizeClass(windowClass);
            var r = string.IsNullOrWhiteSpace(controlRole) ? "*" : controlRole.Trim().ToLowerInvariant();
            return $"{p}|{c}|{r}";
        }

        private static string NormalizeClass(string? cls)
        {
            if (string.IsNullOrWhiteSpace(cls)) return "*";
            var s = cls.Trim();
            // Collapse volatile WinForms/WPF instance suffixes like WindowsForms10.Window.8.app.0.141b42a_r7_ad1
            int appIdx = s.IndexOf(".app.", StringComparison.OrdinalIgnoreCase);
            if (appIdx > 0) s = s.Substring(0, appIdx);
            int bracketIdx = s.IndexOf('[');
            if (bracketIdx > 0 && s.StartsWith("HwndWrapper", StringComparison.OrdinalIgnoreCase))
                s = "HwndWrapper";
            return s.ToLowerInvariant();
        }

        public string? RecommendRoute(string? processName, string? windowClass, string? controlRole)
        {
            var key = BuildKey(processName, windowClass, controlRole);
            if (_entries.TryGetValue(key, out var entry) && !string.IsNullOrWhiteSpace(entry.PreferredRoute))
            {
                return entry.PreferredRoute;
            }
            return null;
        }

        public bool IsRouteKnownBad(string? processName, string? windowClass, string? controlRole, string route)
        {
            var key = BuildKey(processName, windowClass, controlRole);
            if (!_entries.TryGetValue(key, out var entry)) return false;
            lock (entry)
            {
                entry.Failures.TryGetValue(route, out int fails);
                entry.Successes.TryGetValue(route, out int succs);
                return fails >= 2 && fails > succs * 2;
            }
        }

        public void RecordOutcome(string? processName, string? windowClass, string? controlRole, string route, bool causalVerified, long latencyMs)
        {
            if (string.IsNullOrWhiteSpace(route)) return;
            var key = BuildKey(processName, windowClass, controlRole);
            var entry = _entries.GetOrAdd(key, k => new RouteOracleEntry { Key = k });

            lock (entry)
            {
                if (causalVerified)
                {
                    entry.Successes.TryGetValue(route, out int s);
                    entry.Successes[route] = s + 1;
                    entry.LastLatencyMs = latencyMs;
                }
                else
                {
                    entry.Failures.TryGetValue(route, out int f);
                    entry.Failures[route] = f + 1;
                }

                // Recompute best route by net reliability score
                string bestRoute = entry.PreferredRoute;
                double bestScore = double.NegativeInfinity;
                var allRoutes = entry.Successes.Keys.Union(entry.Failures.Keys, StringComparer.OrdinalIgnoreCase);
                foreach (var r in allRoutes)
                {
                    entry.Successes.TryGetValue(r, out int sc);
                    entry.Failures.TryGetValue(r, out int fc);
                    if (sc <= 0) continue;
                    double rate = (double)sc / (sc + fc);
                    double score = rate * 100.0 + Math.Min(sc, 10) - fc * 8.0;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestRoute = r;
                    }
                }
                if (bestScore > 0)
                {
                    entry.PreferredRoute = bestRoute;
                }
                entry.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
            }

            SaveToDiskSafe();
        }

        public object GetStats()
        {
            var list = new List<object>();
            foreach (var kv in _entries.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                var e = kv.Value;
                lock (e)
                {
                    list.Add(new
                    {
                        key = e.Key,
                        preferredRoute = e.PreferredRoute,
                        successes = new Dictionary<string, int>(e.Successes),
                        failures = new Dictionary<string, int>(e.Failures),
                        lastLatencyMs = e.LastLatencyMs,
                        updatedAtUtc = e.UpdatedAtUtc
                    });
                }
            }
            return new { ok = true, count = list.Count, storePath = _storePath, entries = list };
        }

        public object Reset()
        {
            _entries.Clear();
            lock (_ioLock)
            {
                try { if (File.Exists(_storePath)) File.Delete(_storePath); } catch { }
            }
            return new { ok = true, cleared = true };
        }

        private void LoadFromDisk()
        {
            try
            {
                if (!File.Exists(_storePath)) return;
                var json = File.ReadAllText(_storePath);
                var items = JsonSerializer.Deserialize<List<RouteOracleEntry>>(json, JsonOpts);
                if (items == null) return;
                foreach (var item in items)
                {
                    if (!string.IsNullOrWhiteSpace(item.Key))
                        _entries[item.Key] = item;
                }
            }
            catch { }
        }

        private void SaveToDiskSafe()
        {
            try
            {
                lock (_ioLock)
                {
                    var snapshot = new List<RouteOracleEntry>(_entries.Count);
                    foreach (var e in _entries.Values)
                    {
                        lock (e)
                        {
                            snapshot.Add(new RouteOracleEntry
                            {
                                Key = e.Key,
                                PreferredRoute = e.PreferredRoute,
                                Successes = new Dictionary<string, int>(e.Successes),
                                Failures = new Dictionary<string, int>(e.Failures),
                                LastLatencyMs = e.LastLatencyMs,
                                UpdatedAtUtc = e.UpdatedAtUtc
                            });
                        }
                    }
                    var tmp = _storePath + ".tmp";
                    File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, JsonOpts));
                    File.Move(tmp, _storePath, overwrite: true);
                }
            }
            catch { }
        }
    }
}

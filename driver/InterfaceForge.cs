using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WinCuaDriver
{
    public sealed class EvolvingCapability
    {
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Process { get; set; } = string.Empty;
        public string? WindowClass { get; set; }
        public string Kind { get; set; } = "ril"; // "ril" | "steps" | "keys"
        public string Payload { get; set; } = string.Empty;
        public List<string> Params { get; set; } = new List<string>();
        public int SuccessCount { get; set; }
        public int FailCount { get; set; }
        public double AvgElapsedMs { get; set; }
        public string UpdatedAtUtc { get; set; } = string.Empty;
        public int Version { get; set; } = 1;
    }

    /// <summary>
    /// Evolving per-process agent interface registry (inspired by Agent S4 Evolving Agent Interfaces).
    /// Persists parameterized RIL / step / key macro capabilities per normalized process under
    /// {stateDir}/interfaces/{sanitized_process}.json with atomic writes and outcome telemetry.
    /// </summary>
    public sealed class InterfaceForge
    {
        private sealed class ProcessCapabilityStore
        {
            public readonly object Lock = new();
            public readonly string ProcessKey;
            public readonly string FilePath;
            public readonly Dictionary<string, EvolvingCapability> Items =
                new Dictionary<string, EvolvingCapability>(StringComparer.OrdinalIgnoreCase);

            public ProcessCapabilityStore(string processKey, string filePath)
            {
                ProcessKey = processKey;
                FilePath = filePath;
            }
        }

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };

        private static readonly Regex TemplateTokenRegex = new Regex(
            @"\{\{\s*([^{}\s]+)\s*\}\}",
            RegexOptions.Compiled);

        private static readonly HashSet<string> AllowedKinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ril",
            "steps",
            "keys"
        };

        private readonly string _interfacesDir;
        private readonly ConcurrentDictionary<string, ProcessCapabilityStore> _stores =
            new ConcurrentDictionary<string, ProcessCapabilityStore>(StringComparer.OrdinalIgnoreCase);

        public InterfaceForge(string stateDir)
        {
            if (string.IsNullOrWhiteSpace(stateDir))
                throw new ArgumentException("stateDir is required.", nameof(stateDir));

            _interfacesDir = Path.Combine(stateDir, "interfaces");
            Directory.CreateDirectory(_interfacesDir);
            LoadAllFromDisk();
        }

        public object Learn(
            string process,
            string name,
            string description,
            string kind,
            string payload,
            List<string>? paramNames = null,
            string? windowClass = null)
        {
            string procKey = NormalizeProcessKey(process);
            if (string.IsNullOrEmpty(procKey))
                throw new CuaException("INVALID_ARGUMENT", "process is required.");

            string capName = (name ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(capName))
                throw new CuaException("INVALID_ARGUMENT", "name is required.");

            string normalizedKind = string.IsNullOrWhiteSpace(kind) ? "ril" : kind.Trim().ToLowerInvariant();
            if (!AllowedKinds.Contains(normalizedKind))
                throw new CuaException("INVALID_ARGUMENT", $"Unsupported capability kind '{kind}'. Expected 'ril', 'steps', or 'keys'.");

            string normalizedPayload = payload ?? string.Empty;
            if (string.IsNullOrWhiteSpace(normalizedPayload))
                throw new CuaException("INVALID_ARGUMENT", "payload is required.");

            List<string> resolvedParams = ResolveParams(paramNames, normalizedPayload);
            string normalizedWindowClass = string.IsNullOrWhiteSpace(windowClass) ? string.Empty : windowClass.Trim();

            var store = GetOrCreateStore(procKey);
            EvolvingCapability snapshot;

            lock (store.Lock)
            {
                if (store.Items.TryGetValue(capName, out var existing))
                {
                    existing.Name = capName;
                    existing.Description = (description ?? string.Empty).Trim();
                    existing.Process = procKey;
                    existing.WindowClass = string.IsNullOrEmpty(normalizedWindowClass) ? null : normalizedWindowClass;
                    existing.Kind = normalizedKind;
                    existing.Payload = normalizedPayload;
                    existing.Params = resolvedParams;
                    existing.Version = Math.Max(1, existing.Version) + 1;
                    existing.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
                    snapshot = CloneCapability(existing);
                }
                else
                {
                    var created = new EvolvingCapability
                    {
                        Name = capName,
                        Description = (description ?? string.Empty).Trim(),
                        Process = procKey,
                        WindowClass = string.IsNullOrEmpty(normalizedWindowClass) ? null : normalizedWindowClass,
                        Kind = normalizedKind,
                        Payload = normalizedPayload,
                        Params = resolvedParams,
                        SuccessCount = 0,
                        FailCount = 0,
                        AvgElapsedMs = 0.0,
                        UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
                        Version = 1
                    };
                    store.Items[capName] = created;
                    snapshot = CloneCapability(created);
                }

                SaveStoreAtomicUnlocked(store);
            }

            return new
            {
                ok = true,
                process = procKey,
                capability = snapshot
            };
        }

        public object List(string? process = null)
        {
            if (!string.IsNullOrWhiteSpace(process))
            {
                string procKey = NormalizeProcessKey(process);
                var items = new List<EvolvingCapability>();

                if (_stores.TryGetValue(procKey, out var store))
                {
                    lock (store.Lock)
                    {
                        items.AddRange(store.Items.Values
                            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                            .Select(CloneCapability));
                    }
                }

                return new
                {
                    ok = true,
                    process = procKey,
                    count = items.Count,
                    capabilities = items
                };
            }

            var all = new List<EvolvingCapability>();
            var processes = new List<string>();

            foreach (var kv in _stores.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                var store = kv.Value;
                lock (store.Lock)
                {
                    if (store.Items.Count == 0) continue;
                    processes.Add(store.ProcessKey);
                    all.AddRange(store.Items.Values
                        .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(CloneCapability));
                }
            }

            return new
            {
                ok = true,
                processCount = processes.Count,
                processes,
                count = all.Count,
                capabilities = all
            };
        }

        public EvolvingCapability? GetCapability(string process, string name)
        {
            if (string.IsNullOrWhiteSpace(process) || string.IsNullOrWhiteSpace(name))
                return null;

            string procKey = NormalizeProcessKey(process);
            if (!_stores.TryGetValue(procKey, out var store))
                return null;

            string capName = name.Trim();
            lock (store.Lock)
            {
                return store.Items.TryGetValue(capName, out var cap) ? CloneCapability(cap) : null;
            }
        }

        public string RenderPayload(EvolvingCapability cap, Dictionary<string, string>? vars)
        {
            if (cap == null || string.IsNullOrEmpty(cap.Payload))
                return string.Empty;

            Dictionary<string, string>? lookup = null;
            if (vars != null && vars.Count > 0)
            {
                lookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in vars)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key))
                        lookup[kv.Key.Trim()] = kv.Value ?? string.Empty;
                }
            }

            return TemplateTokenRegex.Replace(cap.Payload, match =>
            {
                string key = match.Groups[1].Value;
                if (lookup != null && lookup.TryGetValue(key, out var value))
                {
                    if (string.Equals(cap.Kind, "ril", StringComparison.OrdinalIgnoreCase))
                    {
                        // Escape RIL delimiters and quotes inside interpolated variables to prevent command injection
                        return value
                            .Replace("\\", "\\\\")
                            .Replace("\"", "\\\"")
                            .Replace("«", "(")
                            .Replace("»", ")")
                            .Replace("<<", "(")
                            .Replace(">>", ")");
                    }
                    return value;
                }
                return string.Empty;
            });
        }

        public void RecordOutcome(string process, string name, bool success, double elapsedMs)
        {
            if (string.IsNullOrWhiteSpace(process) || string.IsNullOrWhiteSpace(name))
                return;

            string procKey = NormalizeProcessKey(process);
            if (!_stores.TryGetValue(procKey, out var store))
                return;

            string capName = name.Trim();
            double safeElapsed = double.IsFinite(elapsedMs) && elapsedMs >= 0.0 ? elapsedMs : 0.0;

            lock (store.Lock)
            {
                if (!store.Items.TryGetValue(capName, out var cap))
                    return;

                int prevTotal = cap.SuccessCount + cap.FailCount;
                if (success) cap.SuccessCount++;
                else cap.FailCount++;

                int nextTotal = prevTotal + 1;
                cap.AvgElapsedMs = Math.Round(((cap.AvgElapsedMs * prevTotal) + safeElapsed) / nextTotal, 2);
                cap.UpdatedAtUtc = DateTime.UtcNow.ToString("O");

                SaveStoreAtomicUnlocked(store);
            }
        }

        public object Delete(string process, string name)
        {
            string procKey = NormalizeProcessKey(process);
            if (string.IsNullOrEmpty(procKey))
                throw new CuaException("INVALID_ARGUMENT", "process is required.");

            string capName = (name ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(capName))
                throw new CuaException("INVALID_ARGUMENT", "name is required.");

            if (!_stores.TryGetValue(procKey, out var store))
            {
                return new { ok = true, process = procKey, name = capName, deleted = false };
            }

            bool removed;
            lock (store.Lock)
            {
                removed = store.Items.Remove(capName);
                if (removed)
                {
                    SaveStoreAtomicUnlocked(store);
                }
            }

            return new { ok = true, process = procKey, name = capName, deleted = removed };
        }

        public List<object> GetPromptHintsForProcess(string process, int maxItems = 8)
        {
            var result = new List<object>();
            if (string.IsNullOrWhiteSpace(process) || maxItems <= 0)
                return result;

            string procKey = NormalizeProcessKey(process);
            if (!_stores.TryGetValue(procKey, out var store))
                return result;

            int limit = Math.Clamp(maxItems, 1, 64);
            List<EvolvingCapability> snapshot;

            lock (store.Lock)
            {
                snapshot = store.Items.Values.Select(CloneCapability).ToList();
            }

            var ordered = snapshot
                .OrderByDescending(c =>
                {
                    int total = c.SuccessCount + c.FailCount;
                    return total > 0 ? (double)c.SuccessCount / total : 0.5;
                })
                .ThenByDescending(c => c.SuccessCount)
                .ThenByDescending(c => c.UpdatedAtUtc, StringComparer.Ordinal)
                .Take(limit);

            foreach (var cap in ordered)
            {
                int total = cap.SuccessCount + cap.FailCount;
                double successRate = total > 0 ? Math.Round((double)cap.SuccessCount / total, 3) : 0.0;
                result.Add(new
                {
                    name = cap.Name,
                    description = cap.Description,
                    @params = cap.Params,
                    successRate,
                    avgMs = cap.AvgElapsedMs
                });
            }

            return result;
        }

        private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        private ProcessCapabilityStore GetOrCreateStore(string procKey)
        {
            string safeToken = SanitizeFileToken(procKey);
            return _stores.GetOrAdd(safeToken, token =>
            {
                string filePath = Path.Combine(_interfacesDir, token + ".json");
                return new ProcessCapabilityStore(token, filePath);
            });
        }

        private void LoadAllFromDisk()
        {
            try
            {
                if (!Directory.Exists(_interfacesDir)) return;
                foreach (var file in Directory.EnumerateFiles(_interfacesDir, "*.json"))
                {
                    try
                    {
                        string json = File.ReadAllText(file, Encoding.UTF8);
                        var items = JsonSerializer.Deserialize<List<EvolvingCapability>>(json, JsonOpts);
                        if (items == null || items.Count == 0) continue;

                        string fallbackProc = NormalizeProcessKey(Path.GetFileNameWithoutExtension(file));
                        foreach (var item in items)
                        {
                            if (item == null || string.IsNullOrWhiteSpace(item.Name)) continue;
                            string procKey = NormalizeProcessKey(string.IsNullOrWhiteSpace(item.Process) ? fallbackProc : item.Process);
                            if (string.IsNullOrEmpty(procKey)) continue;

                            item.Process = procKey;
                            item.Name = item.Name.Trim();
                            item.Kind = AllowedKinds.Contains(item.Kind ?? string.Empty)
                                ? item.Kind!.Trim().ToLowerInvariant()
                                : "ril";
                            item.Params ??= new List<string>();
                            if (item.Version <= 0) item.Version = 1;

                            var store = GetOrCreateStore(procKey);
                            lock (store.Lock)
                            {
                                store.Items[item.Name] = item;
                            }
                        }
                    }
                    catch
                    {
                        // Ignore malformed individual interface files so valid ones still load.
                    }
                }
            }
            catch
            {
                // Non-fatal startup load error.
            }
        }

        private void SaveStoreAtomicUnlocked(ProcessCapabilityStore store)
        {
            string? tmpPath = null;
            try
            {
                Directory.CreateDirectory(_interfacesDir);
                if (store.Items.Count == 0)
                {
                    if (File.Exists(store.FilePath))
                        File.Delete(store.FilePath);
                    return;
                }

                var list = store.Items.Values
                    .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(CloneCapability)
                    .ToList();

                string json = JsonSerializer.Serialize(list, JsonOpts);
                tmpPath = store.FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tmpPath, json, Encoding.UTF8);
                File.Move(tmpPath, store.FilePath, overwrite: true);
                tmpPath = null;
            }
            catch (Exception ex)
            {
                if (!string.IsNullOrEmpty(tmpPath))
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                }
                throw new CuaException("INTERFACE_PERSIST_FAILED", $"Failed to persist evolved interfaces for '{store.ProcessKey}': {ex.Message}");
            }
        }

        private static List<string> ResolveParams(List<string>? explicitParams, string payload)
        {
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (explicitParams != null)
            {
                foreach (var p in explicitParams)
                {
                    var trimmed = (p ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
                        list.Add(trimmed);
                }
                return list;
            }

            foreach (Match m in TemplateTokenRegex.Matches(payload))
            {
                string token = m.Groups[1].Value.Trim();
                if (!string.IsNullOrEmpty(token) && seen.Add(token))
                    list.Add(token);
            }

            return list;
        }

        private static string NormalizeProcessKey(string? process)
        {
            if (string.IsNullOrWhiteSpace(process)) return string.Empty;
            string raw = process.Trim();
            if (raw.Contains("..", StringComparison.Ordinal) || raw.Contains('/') || raw.Contains('\\'))
            {
                raw = Path.GetFileName(raw.TrimEnd('/', '\\'));
                if (string.IsNullOrWhiteSpace(raw) || raw == "." || raw == "..")
                    return string.Empty;
            }
            string normalized = SafetyGuard.NormalizeProcessName(raw);
            return SanitizeFileToken(normalized);
        }

        private static string SanitizeFileToken(string processKey)
        {
            var sb = new StringBuilder(Math.Min(120, processKey.Length));
            foreach (char c in processKey)
            {
                if (sb.Length >= 100) break;
                if (char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_')
                    sb.Append(char.ToLowerInvariant(c));
                else
                    sb.Append('_');
            }

            string token = sb.ToString().Trim('.', '_', '-');
            if (string.IsNullOrEmpty(token) || token == "exe")
                return string.Empty;
            string stem = Path.GetFileNameWithoutExtension(token);
            if (ReservedWindowsNames.Contains(stem))
                token = "app_" + token;
            return token;
        }

        private static EvolvingCapability CloneCapability(EvolvingCapability c)
        {
            return new EvolvingCapability
            {
                Name = c.Name,
                Description = c.Description,
                Process = c.Process,
                WindowClass = c.WindowClass,
                Kind = c.Kind,
                Payload = c.Payload,
                Params = c.Params != null ? new List<string>(c.Params) : new List<string>(),
                SuccessCount = c.SuccessCount,
                FailCount = c.FailCount,
                AvgElapsedMs = c.AvgElapsedMs,
                UpdatedAtUtc = c.UpdatedAtUtc,
                Version = c.Version
            };
        }
    }
}

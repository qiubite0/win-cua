using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace WinCuaDriver
{
    public sealed class SemanticRecipeStep
    {
        public string Op { get; set; } = string.Empty; // "click" | "set_value" | "type_text" | "send_keys" | "scroll" | "sleep"
        public string? ProcessName { get; set; }
        public string? WindowClass { get; set; }
        public string? Role { get; set; }
        public string? Name { get; set; }
        public string? AutomationId { get; set; }
        public List<string> AncestorFingerprint { get; set; } = new List<string>();
        public string? PreferredRoute { get; set; }
        public string? Text { get; set; }
        public string? Keys { get; set; }
        public string Button { get; set; } = "left";
        public int Clicks { get; set; } = 1;
        public bool ClearFirst { get; set; } = false;
        public string Direction { get; set; } = "down";
        public int Amount { get; set; } = 3;
        public int SleepMs { get; set; } = 0;
        public bool VerifyEffect { get; set; } = false;
        public bool SelfHeal { get; set; } = true;
    }

    public sealed class SemanticRecipe
    {
        public string Id { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string? TargetProcess { get; set; }
        public string CreatedAtUtc { get; set; } = string.Empty;
        public string UpdatedAtUtc { get; set; } = string.Empty;
        public int RunCount { get; set; }
        public long LastRunElapsedMs { get; set; }
        public List<SemanticRecipeStep> Steps { get; set; } = new List<SemanticRecipeStep>();
    }

    /// <summary>
    /// 0-Token Semantic Action Blueprint Auto-Distiller & Self-Healing Replay Engine.
    /// Records coordinate-free, ID-free semantic target descriptors (Role + Name + AutomationId + 4-level AncestorFingerprint)
    /// during verified runs, then replays them in <200ms with 0 LLM tokens and surgical LLM fallback on drift.
    /// </summary>
    public sealed class RecipeEngine
    {
        private readonly string _recipesDir;
        private readonly object _lock = new object();
        private bool _recording;
        private string _recordingId = string.Empty;
        private string _recordingDesc = string.Empty;
        private string? _recordingProcess;
        private readonly List<SemanticRecipeStep> _recordingSteps = new List<SemanticRecipeStep>();

        private static readonly Regex VarRegex = new Regex(@"\{\{\s*([a-zA-Z0-9_\-\.]+)\s*\}\}", RegexOptions.Compiled);
        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };

        public RecipeEngine(string stateDir)
        {
            _recipesDir = Path.Combine(stateDir, "recipes");
            Directory.CreateDirectory(_recipesDir);
        }

        public bool IsRecording
        {
            get { lock (_lock) return _recording; }
        }

        public object StartRecording(string id, string? description = null, string? processName = null)
        {
            var safeId = SanitizeId(id);
            lock (_lock)
            {
                _recording = true;
                _recordingId = safeId;
                _recordingDesc = description ?? string.Empty;
                _recordingProcess = string.IsNullOrWhiteSpace(processName) ? null : SafetyGuard.NormalizeProcessName(processName);
                _recordingSteps.Clear();
            }
            return new { ok = true, recording = true, id = safeId, description = _recordingDesc };
        }

        public void RecordObservedStep(SemanticRecipeStep step)
        {
            lock (_lock)
            {
                if (!_recording) return;
                if (string.IsNullOrWhiteSpace(_recordingProcess) && !string.IsNullOrWhiteSpace(step.ProcessName))
                    _recordingProcess = step.ProcessName;
                _recordingSteps.Add(step);
            }
        }

        public object StopRecording(bool save = true)
        {
            SemanticRecipe? saved = null;
            string id;
            int count;
            lock (_lock)
            {
                _recording = false;
                id = _recordingId;
                count = _recordingSteps.Count;
                if (save && !string.IsNullOrWhiteSpace(id) && count > 0)
                {
                    saved = new SemanticRecipe
                    {
                        Id = id,
                        Description = _recordingDesc,
                        TargetProcess = _recordingProcess,
                        CreatedAtUtc = DateTime.UtcNow.ToString("O"),
                        UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
                        Steps = new List<SemanticRecipeStep>(_recordingSteps)
                    };
                    WriteRecipeUnlocked(saved);
                }
                _recordingSteps.Clear();
                _recordingId = string.Empty;
            }
            return new { ok = true, recording = false, saved = saved != null, id, stepCount = count, recipe = saved };
        }

        public object SaveRecipe(string id, string description, string? targetProcess, List<SemanticRecipeStep> steps)
        {
            var safeId = SanitizeId(id);
            if (steps == null || steps.Count == 0)
                throw new CuaException("INVALID_ARGUMENT", "Recipe must contain at least one step.");

            var recipe = new SemanticRecipe
            {
                Id = safeId,
                Description = description ?? string.Empty,
                TargetProcess = string.IsNullOrWhiteSpace(targetProcess) ? steps.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.ProcessName))?.ProcessName : SafetyGuard.NormalizeProcessName(targetProcess),
                CreatedAtUtc = DateTime.UtcNow.ToString("O"),
                UpdatedAtUtc = DateTime.UtcNow.ToString("O"),
                Steps = steps
            };
            lock (_lock) WriteRecipeUnlocked(recipe);
            return new { ok = true, id = safeId, stepCount = steps.Count, path = GetRecipePath(safeId) };
        }

        public object ListRecipes()
        {
            var list = new List<object>();
            lock (_lock)
            {
                foreach (var file in Directory.EnumerateFiles(_recipesDir, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        var r = JsonSerializer.Deserialize<SemanticRecipe>(File.ReadAllText(file), JsonOpts);
                        if (r == null) continue;
                        list.Add(new
                        {
                            id = r.Id,
                            description = r.Description,
                            targetProcess = r.TargetProcess,
                            stepCount = r.Steps.Count,
                            runCount = r.RunCount,
                            lastRunElapsedMs = r.LastRunElapsedMs,
                            updatedAtUtc = r.UpdatedAtUtc
                        });
                    }
                    catch { }
                }
            }
            return new { ok = true, count = list.Count, recording = IsRecording, recipes = list };
        }

        public SemanticRecipe GetRecipe(string id)
        {
            var safeId = SanitizeId(id);
            var path = GetRecipePath(safeId);
            if (!File.Exists(path))
                throw new CuaException("RECIPE_NOT_FOUND", $"Semantic recipe '{safeId}' not found.");
            var r = JsonSerializer.Deserialize<SemanticRecipe>(File.ReadAllText(path), JsonOpts);
            if (r == null)
                throw new CuaException("RECIPE_CORRUPT", $"Failed to parse recipe '{safeId}'.");
            return r;
        }

        public object DeleteRecipe(string id)
        {
            var safeId = SanitizeId(id);
            var path = GetRecipePath(safeId);
            bool existed = File.Exists(path);
            if (existed) File.Delete(path);
            return new { ok = true, id = safeId, deleted = existed };
        }

        /// <summary>
        /// Zero-Token deterministic semantic replay with 3-tier self-healing rebind and surgical LLM fallback context.
        /// </summary>
        public object RunRecipe(
            string id,
            IntPtr explicitHwnd,
            Dictionary<string, string>? vars,
            UiaEngine uia,
            string captureDir,
            bool surgicalScreenshotOnFail = true)
        {
            var recipe = GetRecipe(id);
            var sw = Stopwatch.StartNew();
            var stepResults = new List<object>(recipe.Steps.Count);

            IntPtr hwnd = explicitHwnd;
            if (hwnd == IntPtr.Zero && !string.IsNullOrWhiteSpace(recipe.TargetProcess))
            {
                var wins = uia.ListWindows(recipe.TargetProcess, null, includeMinimized: false);
                if (wins.Count > 0)
                {
                    dynamic first = wins[0];
                    hwnd = new IntPtr((long)first.hwnd);
                }
            }
            if (hwnd == IntPtr.Zero || !Win32Input.IsWindow(hwnd))
                throw new CuaException("WINDOW_NOT_FOUND", $"Recipe '{recipe.Id}' could not find target window (process='{recipe.TargetProcess ?? ""}').");

            for (int i = 0; i < recipe.Steps.Count; i++)
            {
                var st = recipe.Steps[i];
                var stepSw = Stopwatch.StartNew();
                try
                {
                    if (string.Equals(st.Op, "sleep", StringComparison.OrdinalIgnoreCase))
                    {
                        int ms = Math.Clamp(st.SleepMs > 0 ? st.SleepMs : 100, 1, 30000);
                        Thread.Sleep(ms);
                        stepResults.Add(new { step = i, op = st.Op, ok = true, elapsedMs = stepSw.ElapsedMilliseconds });
                        continue;
                    }

                    string? resolvedText = st.Text == null ? null : SubstituteVars(st.Text, vars);
                    string? resolvedKeys = st.Keys == null ? null : SubstituteVars(st.Keys, vars);
                    string? resolvedName = st.Name == null ? null : SubstituteVars(st.Name, vars);

                    object? res;
                    int? resolvedNodeId = null;
                    object? resolutionMeta = null;

                    bool needsTarget = !string.Equals(st.Op, "send_keys", StringComparison.OrdinalIgnoreCase) ||
                                       !string.IsNullOrWhiteSpace(st.AutomationId) || !string.IsNullOrWhiteSpace(resolvedName);
                    if (needsTarget && (!string.IsNullOrWhiteSpace(st.AutomationId) || !string.IsNullOrWhiteSpace(resolvedName) || !string.IsNullOrWhiteSpace(st.Role)))
                    {
                        var rebind = uia.ResolveBySemanticDescriptor(hwnd, st.Role, resolvedName, st.AutomationId, st.AncestorFingerprint);
                        resolvedNodeId = rebind.NodeId;
                        resolutionMeta = rebind.Resolution;
                    }

                    switch (st.Op.Trim().ToLowerInvariant())
                    {
                        case "click":
                            res = uia.Click(hwnd, resolvedNodeId, null, null, st.Button, st.Clicks, "auto",
                                force: false, allowRebind: true, verifyEffect: st.VerifyEffect, selfHeal: st.SelfHeal);
                            break;
                        case "set_value":
                            if (!resolvedNodeId.HasValue)
                                throw new CuaException("REBIND_FAILED", $"Step #{i} set_value could not resolve target control.");
                            res = uia.SetValue(hwnd, resolvedNodeId.Value, resolvedText ?? string.Empty, verify: true);
                            break;
                        case "type_text":
                            res = uia.TypeText(hwnd, resolvedNodeId, resolvedText ?? string.Empty, st.ClearFirst, "auto");
                            break;
                        case "send_keys":
                            res = uia.SendKeys(hwnd, resolvedNodeId, resolvedKeys ?? string.Empty);
                            break;
                        case "scroll":
                            res = uia.Scroll(hwnd, resolvedNodeId, st.Direction, st.Amount);
                            break;
                        default:
                            throw new CuaException("UNSUPPORTED_RECIPE_OP", $"Unsupported recipe step op '{st.Op}'.");
                    }

                    stepResults.Add(new
                    {
                        step = i,
                        op = st.Op,
                        ok = true,
                        elapsedMs = stepSw.ElapsedMilliseconds,
                        resolution = resolutionMeta,
                        result = res
                    });
                }
                catch (Exception ex)
                {
                    string code = ex is CuaException cex ? cex.Code : "RECIPE_STEP_FAILED";
                    object? surgicalShot = null;
                    if (surgicalScreenshotOnFail)
                    {
                        try
                        {
                            surgicalShot = uia.Screenshot(hwnd, captureDir, null, null, null, null, maxWidth: 1024, includeBase64: false, annotate: false, format: "jpeg", quality: 78, useGpu: true, roiDiff: true);
                        }
                        catch { }
                    }
                    return new
                    {
                        ok = false,
                        zeroLlmTokens = true,
                        recipeId = recipe.Id,
                        hwnd = hwnd.ToInt64(),
                        elapsedMs = sw.ElapsedMilliseconds,
                        completedSteps = i,
                        totalSteps = recipe.Steps.Count,
                        failedStep = i,
                        error = new { code, message = ex.Message },
                        surgicalFallback = new
                        {
                            expectedStep = st,
                            screenshot = surgicalShot,
                            hint = $"Resume via LLM from step #{i} and update recipe '{recipe.Id}'."
                        },
                        steps = stepResults
                    };
                }
            }

            recipe.RunCount++;
            recipe.LastRunElapsedMs = sw.ElapsedMilliseconds;
            recipe.UpdatedAtUtc = DateTime.UtcNow.ToString("O");
            lock (_lock) WriteRecipeUnlocked(recipe);

            return new
            {
                ok = true,
                zeroLlmTokens = true,
                recipeId = recipe.Id,
                hwnd = hwnd.ToInt64(),
                elapsedMs = sw.ElapsedMilliseconds,
                completedSteps = recipe.Steps.Count,
                totalSteps = recipe.Steps.Count,
                runCount = recipe.RunCount,
                steps = stepResults
            };
        }

        private static string SubstituteVars(string input, Dictionary<string, string>? vars)
        {
            if (vars == null || vars.Count == 0 || !input.Contains("{{", StringComparison.Ordinal)) return input;
            return VarRegex.Replace(input, m =>
            {
                var k = m.Groups[1].Value;
                return vars.TryGetValue(k, out var val) ? val : m.Value;
            });
        }

        private static string SanitizeId(string id)
        {
            var raw = (id ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(raw))
                throw new CuaException("INVALID_ARGUMENT", "Recipe id is required.");
            var cleaned = Regex.Replace(raw, @"[^a-zA-Z0-9_\-]", "_");
            return cleaned.Length > 64 ? cleaned.Substring(0, 64) : cleaned;
        }

        private string GetRecipePath(string safeId) => Path.Combine(_recipesDir, safeId + ".json");

        private void WriteRecipeUnlocked(SemanticRecipe recipe)
        {
            var path = GetRecipePath(recipe.Id);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(recipe, JsonOpts));
            File.Move(tmp, path, overwrite: true);
        }
    }
}

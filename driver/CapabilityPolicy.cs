using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace WinCuaDriver
{
    public enum PermissionMode
    {
        Standard,
        Bounded,
        Unrestricted
    }

    public sealed class AppCapabilityRule
    {
        public string Path { get; set; } = string.Empty;
        public string Process { get; set; } = string.Empty;
        public bool Launch { get; set; } = false;
        public bool Terminate { get; set; } = false;
        public string Windows { get; set; } = "all"; // "all" | "readonly" | "none"
    }

    public sealed class CapabilityManifest
    {
        public string Name { get; set; } = "custom-bounded";
        public string? ExpiresAfter { get; set; }
        public string? IdleTimeout { get; set; }
        public List<string> AllowTools { get; set; } = new List<string>();
        public bool AllowCom { get; set; } = false;
        public bool AllowDangerForce { get; set; } = false;
        public bool AllowRunCode { get; set; } = false;
        public bool DesktopDisplay { get; set; } = false;
        public bool DesktopClipboard { get; set; } = false;
        public List<AppCapabilityRule> Apps { get; set; } = new List<AppCapabilityRule>();
        public List<string> FileReadRoots { get; set; } = new List<string>();
        public List<string> FileWriteRoots { get; set; } = new List<string>();
    }

    /// <summary>
    /// Immutable startup-locked security ceiling inspired by cua-driver's bounded capability manifest.
    /// Zero external dependencies: parses JSON manifests natively plus a lightweight YAML subset.
    /// </summary>
    public sealed class CapabilityEnforcer
    {
        private static readonly HashSet<string> AlwaysAllowedInfraMethods = new(StringComparer.OrdinalIgnoreCase)
        {
            "ping", "status", "doctor", "begin_batch", "end_batch", "reset", "finish_hud", "progress"
        };

        private static readonly HashSet<string> BoundedForbiddenMethods = new(StringComparer.OrdinalIgnoreCase)
        {
            "set_policy", "authorize", "shutdown"
        };

        private readonly object _auditLock = new object();
        private readonly string _auditPath;
        private readonly string _captureDir;
        private long _lastActivityTick;

        public PermissionMode Mode { get; }
        public string? ManifestPath { get; }
        public CapabilityManifest? Manifest { get; }
        public DateTime StartedAtUtc { get; }
        public DateTime? ExpiresAtUtc { get; }
        public TimeSpan? IdleTimeout { get; }

        public bool IsBounded => Mode == PermissionMode.Bounded;
        public bool IsUnrestricted => Mode == PermissionMode.Unrestricted;
        public bool CanUseDangerForce => !IsBounded || (Manifest?.AllowDangerForce == true);
        public bool CanReadClipboardPreview => !IsBounded || (Manifest?.DesktopClipboard == true);
        public bool CanUseCom => !IsBounded || (Manifest?.AllowCom == true);
        public bool CanUseRunCode => !IsBounded || (Manifest?.AllowRunCode == true);

        public CapabilityEnforcer(
            PermissionMode mode,
            string? manifestPath,
            bool approveManifest,
            string stateDir,
            string captureDir)
        {
            Mode = mode;
            ManifestPath = string.IsNullOrWhiteSpace(manifestPath) ? null : System.IO.Path.GetFullPath(manifestPath);
            _captureDir = System.IO.Path.GetFullPath(captureDir);
            _auditPath = System.IO.Path.Combine(stateDir, "audit.jsonl");
            StartedAtUtc = DateTime.UtcNow;
            _lastActivityTick = Environment.TickCount64;

            if (Mode == PermissionMode.Bounded)
            {
                if (string.IsNullOrWhiteSpace(ManifestPath) || !File.Exists(ManifestPath))
                {
                    throw new CuaException(
                        "MANIFEST_REQUIRED",
                        "Bounded permission mode requires an existing --manifest <path.json|path.yaml> file.");
                }
                if (!approveManifest)
                {
                    throw new CuaException(
                        "MANIFEST_NOT_APPROVED",
                        "Bounded permission mode requires explicit --approve-manifest (or --approve-capability-manifest) flag at daemon startup.");
                }

                Manifest = LoadManifest(ManifestPath);
                var expSpan = ParseDuration(Manifest.ExpiresAfter);
                if (expSpan.HasValue) ExpiresAtUtc = StartedAtUtc.Add(expSpan.Value);
                IdleTimeout = ParseDuration(Manifest.IdleTimeout);
            }
        }

        public static PermissionMode ParseMode(string? raw)
        {
            var m = (raw ?? "standard").Trim().ToLowerInvariant();
            return m switch
            {
                "bounded" => PermissionMode.Bounded,
                "unrestricted" => PermissionMode.Unrestricted,
                _ => PermissionMode.Standard
            };
        }

        public void TouchActivity()
        {
            Interlocked.Exchange(ref _lastActivityTick, Environment.TickCount64);
        }

        public void EnsureSessionAlive(string method)
        {
            if (!IsBounded) return;
            if (string.Equals(method, "ping", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(method, "status", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(method, "doctor", StringComparison.OrdinalIgnoreCase))
                return;

            if (ExpiresAtUtc.HasValue && DateTime.UtcNow > ExpiresAtUtc.Value)
            {
                WriteAudit("daemon", method, false, "SESSION_EXPIRED", null, "Bounded manifest expires_after exceeded");
                throw new CuaException("SESSION_EXPIRED", $"Bounded session expired at {ExpiresAtUtc.Value:o}. Restart daemon with a fresh approval.");
            }

            if (IdleTimeout.HasValue)
            {
                long idleMs = Environment.TickCount64 - Volatile.Read(ref _lastActivityTick);
                if (idleMs > IdleTimeout.Value.TotalMilliseconds)
                {
                    WriteAudit("daemon", method, false, "SESSION_IDLE_TIMEOUT", null, $"Idle {idleMs}ms > {IdleTimeout.Value.TotalMilliseconds}ms");
                    throw new CuaException("SESSION_IDLE_TIMEOUT", $"Bounded session timed out after {IdleTimeout.Value} of inactivity.");
                }
            }
            TouchActivity();
        }

        public void EnsureMethodAllowed(string method, string? actor = null, bool isLocalAdminShutdown = false)
        {
            EnsureSessionAlive(method);
            if (!IsBounded) return;

            if (string.Equals(method, "shutdown", StringComparison.OrdinalIgnoreCase) && isLocalAdminShutdown)
            {
                WriteAudit(actor ?? "cli", method, true, null, null, "Local CLI shutdown");
                return;
            }

            if (BoundedForbiddenMethods.Contains(method))
            {
                WriteAudit(actor ?? "agent", method, false, "PERMISSION_DENIED_BOUNDED", null, "Immutable policy under bounded mode");
                throw new CuaException(
                    "PERMISSION_DENIED_BOUNDED",
                    $"Method '{method}' is permanently disabled in bounded permission mode.");
            }

            if (AlwaysAllowedInfraMethods.Contains(method)) return;

            var allowed = Manifest?.AllowTools;
            if (allowed == null || allowed.Count == 0)
            {
                WriteAudit(actor ?? "agent", method, false, "PERMISSION_DENIED_BOUNDED", null, "allow.tools is empty");
                throw new CuaException("PERMISSION_DENIED_BOUNDED", $"Method '{method}' is not listed in manifest allow.tools.");
            }

            bool hit = allowed.Any(t =>
                string.Equals(t, "*", StringComparison.Ordinal) ||
                string.Equals(t, method, StringComparison.OrdinalIgnoreCase));

            if (!hit)
            {
                WriteAudit(actor ?? "agent", method, false, "PERMISSION_DENIED_BOUNDED", null, "Not in allow.tools");
                throw new CuaException(
                    "PERMISSION_DENIED_BOUNDED",
                    $"Method '{method}' is denied by bounded capability manifest '{Manifest?.Name}'.");
            }

            if (string.Equals(method, "capture_monitor", StringComparison.OrdinalIgnoreCase) && Manifest?.DesktopDisplay != true)
            {
                WriteAudit(actor ?? "agent", method, false, "PERMISSION_DENIED_BOUNDED", null, "desktop.display=false");
                throw new CuaException("PERMISSION_DENIED_BOUNDED", "Desktop display capture is disabled by bounded manifest (desktop.display=false).");
            }

            if ((string.Equals(method, "clipboard_get", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(method, "clipboard_set", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(method, "clipboard_set_files", StringComparison.OrdinalIgnoreCase)) &&
                Manifest?.DesktopClipboard != true)
            {
                WriteAudit(actor ?? "agent", method, false, "PERMISSION_DENIED_BOUNDED", null, "desktop.clipboard=false");
                throw new CuaException("PERMISSION_DENIED_BOUNDED", "Clipboard access is disabled by bounded manifest (desktop.clipboard=false).");
            }
        }

        public void EnsureAppWindowAllowed(string processName, string? fullExePath, bool isWrite, string? actor = null)
        {
            if (!IsBounded) return;
            var rule = MatchAppRule(processName, fullExePath);
            if (rule == null || string.Equals(rule.Windows, "none", StringComparison.OrdinalIgnoreCase))
            {
                WriteAudit(actor ?? "agent", isWrite ? "window_write" : "window_read", false, "PERMISSION_DENIED_BOUNDED", processName, fullExePath);
                throw new CuaException(
                    "PERMISSION_DENIED_BOUNDED",
                    $"Process '{processName}' is outside bounded manifest resources.apps scope.");
            }

            if (isWrite && string.Equals(rule.Windows, "readonly", StringComparison.OrdinalIgnoreCase))
            {
                WriteAudit(actor ?? "agent", "window_write", false, "PERMISSION_DENIED_BOUNDED", processName, "windows=readonly");
                throw new CuaException(
                    "PERMISSION_DENIED_BOUNDED",
                    $"Write access to '{processName}' is denied because manifest sets windows='readonly'.");
            }
        }

        public void EnsureAppLaunchAllowed(string fileName, string? actor = null)
        {
            if (!IsBounded) return;
            var normProc = SafetyGuard.NormalizeProcessName(fileName);
            string? full = TryGetFullPath(fileName);
            var rule = MatchAppRule(normProc, full);
            if (rule == null || !rule.Launch)
            {
                WriteAudit(actor ?? "agent", "process_launch", false, "PERMISSION_DENIED_BOUNDED", fileName, "launch not allowed");
                throw new CuaException(
                    "PERMISSION_DENIED_BOUNDED",
                    $"Launching '{fileName}' is denied by bounded manifest (launch=false or app not whitelisted).");
            }
        }

        public void EnsureAppTerminateAllowed(string processName, string? fullExePath, string? actor = null)
        {
            if (!IsBounded) return;
            var rule = MatchAppRule(processName, fullExePath);
            if (rule == null || !rule.Terminate)
            {
                WriteAudit(actor ?? "agent", "process_kill", false, "PERMISSION_DENIED_BOUNDED", processName, "terminate not allowed");
                throw new CuaException(
                    "PERMISSION_DENIED_BOUNDED",
                    $"Terminating '{processName}' is denied by bounded manifest (terminate=false or app not whitelisted).");
            }
        }

        public void EnsureFileReadAllowed(string? path, string? actor = null)
        {
            if (!IsBounded || string.IsNullOrWhiteSpace(path)) return;
            var full = TryGetFullPath(path);
            if (full == null)
                throw new CuaException("PERMISSION_DENIED_BOUNDED", $"Invalid file path '{path}'.");

            if (IsPathUnderRoot(full, _captureDir)) return;
            if (Manifest?.FileReadRoots != null && Manifest.FileReadRoots.Any(r => IsPathUnderRoot(full, r)))
                return;

            WriteAudit(actor ?? "agent", "file_read", false, "PERMISSION_DENIED_BOUNDED", full, "Outside file_roots.read");
            throw new CuaException("PERMISSION_DENIED_BOUNDED", $"Reading file '{full}' is outside bounded manifest file_roots.read.");
        }

        public bool IsAppWindowVisibleInBounded(string processName, string? fullExePath)
        {
            if (!IsBounded) return true;
            var rule = MatchAppRule(processName, fullExePath);
            return rule != null && !string.Equals(rule.Windows, "none", StringComparison.OrdinalIgnoreCase);
        }

        private AppCapabilityRule? MatchAppRule(string processName, string? fullExePath)
        {
            if (Manifest?.Apps == null || Manifest.Apps.Count == 0) return null;
            var normProc = SafetyGuard.NormalizeProcessName(processName);
            var normPath = TryGetFullPath(fullExePath);

            foreach (var rule in Manifest.Apps)
            {
                if (!string.IsNullOrWhiteSpace(rule.Path))
                {
                    if (string.Equals(rule.Path.Trim(), "*", StringComparison.Ordinal)) return rule;
                    var ruleFull = TryGetFullPath(rule.Path);
                    if (ruleFull != null && normPath != null &&
                        string.Equals(ruleFull, normPath, StringComparison.OrdinalIgnoreCase))
                        return rule;
                    if (!rule.Path.Contains('\\') && !rule.Path.Contains('/'))
                    {
                        if (string.Equals(SafetyGuard.NormalizeProcessName(rule.Path), normProc, StringComparison.OrdinalIgnoreCase))
                            return rule;
                    }
                }

                if (!string.IsNullOrWhiteSpace(rule.Process))
                {
                    if (string.Equals(rule.Process.Trim(), "*", StringComparison.Ordinal)) return rule;
                    if (string.Equals(SafetyGuard.NormalizeProcessName(rule.Process), normProc, StringComparison.OrdinalIgnoreCase))
                        return rule;
                }
            }
            return null;
        }

        public void WriteAudit(string actor, string method, bool allowed, string? errorCode, string? target, string? detail)
        {
            try
            {
                lock (_auditLock)
                {
                    var dir = System.IO.Path.GetDirectoryName(_auditPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    if (File.Exists(_auditPath) && new FileInfo(_auditPath).Length > 5 * 1024 * 1024)
                    {
                        var rotated = _auditPath + ".1";
                        if (File.Exists(rotated)) File.Delete(rotated);
                        File.Move(_auditPath, rotated);
                    }
                    var line = JsonSerializer.Serialize(new
                    {
                        tsUtc = DateTime.UtcNow.ToString("o"),
                        mode = Mode.ToString().ToLowerInvariant(),
                        actor,
                        method,
                        allowed,
                        errorCode,
                        target,
                        detail
                    });
                    File.AppendAllText(_auditPath, line + "\n", new UTF8Encoding(false));
                }
            }
            catch { }
        }

        public object GetSummary()
        {
            return new
            {
                mode = Mode.ToString().ToLowerInvariant(),
                immutable = IsBounded,
                manifestPath = ManifestPath,
                manifestName = Manifest?.Name,
                startedAtUtc = StartedAtUtc.ToString("o"),
                expiresAtUtc = ExpiresAtUtc?.ToString("o"),
                idleTimeoutSec = IdleTimeout.HasValue ? (int)IdleTimeout.Value.TotalSeconds : (int?)null,
                allowRunCode = CanUseRunCode,
                allowCom = CanUseCom,
                allowDangerForce = CanUseDangerForce,
                desktopDisplay = !IsBounded || Manifest?.DesktopDisplay == true,
                desktopClipboard = CanReadClipboardPreview,
                allowedToolCount = Manifest?.AllowTools.Count ?? 0,
                allowedTools = IsBounded ? Manifest?.AllowTools.ToArray() : null,
                allowedApps = IsBounded
                    ? Manifest?.Apps.Select(a => new
                    {
                        path = a.Path,
                        process = a.Process,
                        launch = a.Launch,
                        terminate = a.Terminate,
                        windows = a.Windows
                    }).ToArray()
                    : null,
                fileReadRoots = IsBounded ? Manifest?.FileReadRoots.ToArray() : null,
                fileWriteRoots = IsBounded ? Manifest?.FileWriteRoots.ToArray() : null,
                auditPath = _auditPath
            };
        }

        private static CapabilityManifest LoadManifest(string path)
        {
            var raw = File.ReadAllText(path, Encoding.UTF8).Trim();
            if (string.IsNullOrEmpty(raw))
                throw new CuaException("INVALID_MANIFEST", $"Manifest file '{path}' is empty.");

            if (raw.StartsWith("{") || path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                return ParseJsonManifest(raw);
            }
            return ParseYamlSubsetManifest(raw);
        }

        private static CapabilityManifest ParseJsonManifest(string raw)
        {
            using var doc = JsonDocument.Parse(raw, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = doc.RootElement;
            var m = new CapabilityManifest();

            if (TryGetStr(root, "name", out var name)) m.Name = name;
            if (TryGetStr(root, "expires_after", out var exp) || TryGetStr(root, "expiresAfter", out exp)) m.ExpiresAfter = exp;
            if (TryGetStr(root, "idle_timeout", out var idle) || TryGetStr(root, "idleTimeout", out idle)) m.IdleTimeout = idle;

            if (root.TryGetProperty("allow", out var allowEl) && allowEl.ValueKind == JsonValueKind.Object)
            {
                if (allowEl.TryGetProperty("tools", out var toolsEl) && toolsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var t in toolsEl.EnumerateArray())
                        if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                            m.AllowTools.Add(t.GetString()!.Trim());
                }
                if (TryGetBool(allowEl, "com", out var allowCom)) m.AllowCom = allowCom;
                if (TryGetBool(allowEl, "danger_force", out var allowForce) || TryGetBool(allowEl, "allow_danger_force", out allowForce)) m.AllowDangerForce = allowForce;
                if (TryGetBool(allowEl, "run_code", out var allowRunCode)) m.AllowRunCode = allowRunCode;
            }

            if (root.TryGetProperty("resources", out var resEl) && resEl.ValueKind == JsonValueKind.Object)
            {
                if (resEl.TryGetProperty("apps", out var appsEl) && appsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in appsEl.EnumerateArray())
                    {
                        if (a.ValueKind != JsonValueKind.Object) continue;
                        var rule = new AppCapabilityRule();
                        if (TryGetStr(a, "path", out var p)) rule.Path = p;
                        if (TryGetStr(a, "process", out var pr)) rule.Process = pr;
                        if (TryGetBool(a, "launch", out var l)) rule.Launch = l;
                        if (TryGetBool(a, "terminate", out var term)) rule.Terminate = term;
                        else if (TryGetStr(a, "terminate", out var termStr)) rule.Terminate = string.Equals(termStr, "allow", StringComparison.OrdinalIgnoreCase) || string.Equals(termStr, "true", StringComparison.OrdinalIgnoreCase);
                        if (TryGetStr(a, "windows", out var w)) rule.Windows = w;
                        m.Apps.Add(rule);
                    }
                }

                if (resEl.TryGetProperty("desktop", out var deskEl) && deskEl.ValueKind == JsonValueKind.Object)
                {
                    if (TryGetBool(deskEl, "display", out var d)) m.DesktopDisplay = d;
                    if (TryGetBool(deskEl, "clipboard", out var c)) m.DesktopClipboard = c;
                }

                if (resEl.TryGetProperty("file_roots", out var frEl) && frEl.ValueKind == JsonValueKind.Object)
                {
                    if (frEl.TryGetProperty("read", out var rArr) && rArr.ValueKind == JsonValueKind.Array)
                        foreach (var x in rArr.EnumerateArray())
                            if (x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString()))
                                m.FileReadRoots.Add(x.GetString()!.Trim());
                    if (frEl.TryGetProperty("write", out var wArr) && wArr.ValueKind == JsonValueKind.Array)
                        foreach (var x in wArr.EnumerateArray())
                            if (x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString()))
                                m.FileWriteRoots.Add(x.GetString()!.Trim());
                }
            }

            return m;
        }

        private static CapabilityManifest ParseYamlSubsetManifest(string raw)
        {
            var m = new CapabilityManifest();
            string section = "";
            string subSection = "";
            AppCapabilityRule? curApp = null;

            foreach (var rawLine in raw.Split('\n'))
            {
                var lineNoComment = StripYamlComment(rawLine).TrimEnd('\r');
                if (string.IsNullOrWhiteSpace(lineNoComment)) continue;
                int indent = lineNoComment.TakeWhile(c => c == ' ').Count();
                var trimmed = lineNoComment.Trim();

                if (indent == 0 && trimmed.EndsWith(":"))
                {
                    section = trimmed.TrimEnd(':').ToLowerInvariant();
                    subSection = "";
                    curApp = null;
                    continue;
                }

                if (indent == 0 && trimmed.Contains(':'))
                {
                    var (k, v) = SplitKv(trimmed);
                    if (k == "name") m.Name = v;
                    else if (k == "expires_after") m.ExpiresAfter = v;
                    else if (k == "idle_timeout") m.IdleTimeout = v;
                    continue;
                }

                if (indent == 2 && trimmed.EndsWith(":"))
                {
                    subSection = trimmed.TrimEnd(':').ToLowerInvariant();
                    curApp = null;
                    continue;
                }

                if (section == "allow")
                {
                    if (subSection == "tools" && trimmed.StartsWith("- "))
                    {
                        m.AllowTools.Add(Unquote(trimmed.Substring(2).Trim()));
                    }
                    else if (trimmed.Contains(':'))
                    {
                        var (k, v) = SplitKv(trimmed);
                        if (k == "com") m.AllowCom = ParseBoolLike(v);
                        else if (k == "danger_force" || k == "allow_danger_force") m.AllowDangerForce = ParseBoolLike(v);
                        else if (k == "run_code") m.AllowRunCode = ParseBoolLike(v);
                    }
                }
                else if (section == "resources")
                {
                    if (subSection == "apps")
                    {
                        if (trimmed.StartsWith("- "))
                        {
                            curApp = new AppCapabilityRule();
                            m.Apps.Add(curApp);
                            var afterDash = trimmed.Substring(2).Trim();
                            if (afterDash.Contains(':')) ApplyAppKv(curApp, afterDash);
                        }
                        else if (curApp != null && trimmed.Contains(':'))
                        {
                            ApplyAppKv(curApp, trimmed);
                        }
                    }
                    else if (subSection == "desktop" && trimmed.Contains(':'))
                    {
                        var (k, v) = SplitKv(trimmed);
                        if (k == "display") m.DesktopDisplay = ParseBoolLike(v);
                        else if (k == "clipboard") m.DesktopClipboard = ParseBoolLike(v);
                    }
                    else if (subSection == "file_roots")
                    {
                        if (trimmed.EndsWith(":"))
                        {
                            subSection = "file_roots." + trimmed.TrimEnd(':').ToLowerInvariant();
                        }
                    }
                    else if (subSection == "file_roots.read" && trimmed.StartsWith("- "))
                    {
                        m.FileReadRoots.Add(Unquote(trimmed.Substring(2).Trim()));
                    }
                    else if (subSection == "file_roots.write" && trimmed.StartsWith("- "))
                    {
                        m.FileWriteRoots.Add(Unquote(trimmed.Substring(2).Trim()));
                    }
                }
            }

            return m;
        }

        private static void ApplyAppKv(AppCapabilityRule app, string line)
        {
            var (k, v) = SplitKv(line);
            if (k == "path" || k == "bundle_id") app.Path = v;
            else if (k == "process") app.Process = v;
            else if (k == "launch") app.Launch = ParseBoolLike(v);
            else if (k == "terminate") app.Terminate = ParseBoolLike(v);
            else if (k == "windows") app.Windows = v;
        }

        private static (string k, string v) SplitKv(string s)
        {
            int idx = s.IndexOf(':');
            if (idx < 0) return (s.Trim().ToLowerInvariant(), "");
            return (s.Substring(0, idx).Trim().ToLowerInvariant(), Unquote(s.Substring(idx + 1).Trim()));
        }

        private static string Unquote(string s)
        {
            if (s.Length >= 2 && ((s.StartsWith("\"") && s.EndsWith("\"")) || (s.StartsWith("'") && s.EndsWith("'"))))
                return s.Substring(1, s.Length - 2);
            return s;
        }

        private static string StripYamlComment(string s)
        {
            bool inS = false, inD = false;
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\'' && !inD) inS = !inS;
                else if (s[i] == '"' && !inS) inD = !inD;
                else if (s[i] == '#' && !inS && !inD && (i == 0 || char.IsWhiteSpace(s[i - 1])))
                    return s.Substring(0, i);
            }
            return s;
        }

        private static bool ParseBoolLike(string v)
        {
            var low = v.Trim().ToLowerInvariant();
            return low == "true" || low == "yes" || low == "allow" || low == "1";
        }

        private static bool TryGetStr(JsonElement el, string key, out string val)
        {
            val = string.Empty;
            if (el.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
            {
                val = v.GetString() ?? string.Empty;
                return !string.IsNullOrWhiteSpace(val);
            }
            return false;
        }

        private static bool TryGetBool(JsonElement el, string key, out bool val)
        {
            val = false;
            if (el.TryGetProperty(key, out var v))
            {
                if (v.ValueKind == JsonValueKind.True) { val = true; return true; }
                if (v.ValueKind == JsonValueKind.False) { val = false; return true; }
            }
            return false;
        }

        public static TimeSpan? ParseDuration(string? spec)
        {
            if (string.IsNullOrWhiteSpace(spec)) return null;
            var m = Regex.Match(spec.Trim(), @"^(\d+(?:\.\d+)?)\s*(ms|s|m|h|d)?$", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            double num = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            var unit = (m.Groups[2].Value ?? "s").ToLowerInvariant();
            return unit switch
            {
                "ms" => TimeSpan.FromMilliseconds(num),
                "s" or "" => TimeSpan.FromSeconds(num),
                "m" => TimeSpan.FromMinutes(num),
                "h" => TimeSpan.FromHours(num),
                "d" => TimeSpan.FromDays(num),
                _ => null
            };
        }

        private static string? TryGetFullPath(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return null;
            try { return System.IO.Path.GetFullPath(p.Trim()); }
            catch { return null; }
        }

        private static bool IsPathUnderRoot(string fullPath, string root)
        {
            var normRoot = TryGetFullPath(root);
            if (normRoot == null) return false;
            if (!normRoot.EndsWith(System.IO.Path.DirectorySeparatorChar))
                normRoot += System.IO.Path.DirectorySeparatorChar;
            return fullPath.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(fullPath.TrimEnd('\\'), normRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
    }
}

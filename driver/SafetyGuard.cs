using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace WinCuaDriver
{
    public sealed class SpeedProfileSpec
    {
        public string Name { get; set; } = "fast"; // "demo" | "normal" | "fast" | "hyper"
        public double CursorPxPerSec { get; set; } = 3600.0;
        public int SettleMs { get; set; } = 25;
        public int ClickHoldMs { get; set; } = 6;
        public int TypeIntervalMs { get; set; } = 2;
        public bool NonBlockingCursor { get; set; } = true;
        public bool EventDrivenSettle { get; set; } = true;

        public static SpeedProfileSpec FromPreset(string? name)
        {
            var n = (name ?? "fast").Trim().ToLowerInvariant();
            return n switch
            {
                "demo" or "slow" or "teach" => new SpeedProfileSpec
                {
                    Name = "demo",
                    CursorPxPerSec = 700.0,
                    SettleMs = 260,
                    ClickHoldMs = 42,
                    TypeIntervalMs = 16,
                    NonBlockingCursor = false,
                    EventDrivenSettle = false
                },
                "normal" or "default" => new SpeedProfileSpec
                {
                    Name = "normal",
                    CursorPxPerSec = 1600.0,
                    SettleMs = 75,
                    ClickHoldMs = 15,
                    TypeIntervalMs = 5,
                    NonBlockingCursor = false,
                    EventDrivenSettle = true
                },
                "hyper" or "turbo" or "instant" or "max" => new SpeedProfileSpec
                {
                    Name = "hyper",
                    CursorPxPerSec = 0.0,
                    SettleMs = 0,
                    ClickHoldMs = 1,
                    TypeIntervalMs = 0,
                    NonBlockingCursor = true,
                    EventDrivenSettle = true
                },
                _ => new SpeedProfileSpec
                {
                    Name = "fast",
                    CursorPxPerSec = 3600.0,
                    SettleMs = 25,
                    ClickHoldMs = 6,
                    TypeIntervalMs = 2,
                    NonBlockingCursor = true,
                    EventDrivenSettle = true
                }
            };
        }
    }

    public sealed class SteerDirective
    {
        public long Seq { get; init; }
        public long TimestampMs { get; init; }
        public string Kind { get; init; } = "redirect"; // "redirect" | "pause" | "resume" | "skip" | "speed" | "abort" | "message"
        public string? Text { get; init; }
        public string? Speed { get; init; }
        public string? Source { get; init; }
    }

    public sealed class SafetyPolicy
    {
        public bool RequireAuthForWrite { get; set; } = false;
        public bool AllowPhysicalFallback { get; set; } = true;
        public bool StopOnLockScreen { get; set; } = false;
        public string HumanYieldMode { get; set; } = "ultimate"; // "ultimate" | "soft_pause" | "off" | "hard_stop"
        public int HumanResumeIdleMs { get; set; } = 2500;
        public int HumanPauseMaxWaitMs { get; set; } = 60000;
        public int StandbyAfterBatchMs { get; set; } = 4500;
        public bool OverlayEnabled { get; set; } = true;
        public bool DangerGuardEnabled { get; set; } = false;          // v6.0 Unrestricted default
        public string FocusPolicy { get; set; } = "activate";          // "activate" | "preserve"
        public string KeyboardPolicy { get; set; } = "activate";       // "activate" | "preserve"
        public string PointerInputPolicy { get; set; } = "physical_allowed"; // "physical_allowed" | "targeted"
        public string SpeedProfile { get; set; } = "fast";             // "demo" | "normal" | "fast" | "hyper"
        public bool DoubleEscStopEnabled { get; set; } = true;
        public bool EphemeralPrivacy { get; set; } = false;
        public bool RedactPasswords { get; set; } = true;
        public List<string> AllowedProcesses { get; set; } = new List<string>();
        public List<string> BlockedProcesses { get; set; } = new List<string>();
    }

    public sealed class CuaException : Exception
    {
        public string Code { get; }
        public object? Details { get; }

        public CuaException(string code, string message, object? details = null)
            : base(message)
        {
            Code = code;
            Details = details;
        }
    }

    public sealed class SafetyGuard
    {
        private readonly string _policyPath;
        private readonly object _lock = new object();
        private readonly HashSet<string> _sessionAllowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private SafetyPolicy _policy = new SafetyPolicy();
        private OverlayHud? _hud;
        public CapabilityEnforcer? Capabilities { get; private set; }

        public void AttachCapabilities(CapabilityEnforcer cap)
        {
            Capabilities = cap;
        }

        // Human intervention & HUD pause/stop controls
        private volatile bool _humanInterrupted;
        private volatile bool _manualPaused;
        private volatile bool _userStopRequested;
        private string? _humanInterruptReason;
        private uint _batchStartInputTick;
        private IntPtr _activeTargetRootHwnd = IntPtr.Zero;
        private volatile bool _batchActive;
        private volatile string _activeAgentId = string.Empty;
        private volatile int _queuedCount;
        private CancellationTokenSource? _monitorCts;
        private Thread? _monitorThread;
        private CancellationTokenSource? _batchCts;
        private Thread? _escThread;
        private CancellationTokenSource? _escCts;
        private SpeedProfileSpec _speed = SpeedProfileSpec.FromPreset("fast");
        private readonly System.Collections.Concurrent.ConcurrentQueue<SteerDirective> _steerQueue = new();
        private long _steerSeq;

        public event Action? EmergencyStopTriggered;
        public CancellationToken BatchToken
        {
            get
            {
                lock (_lock) return _batchCts?.Token ?? CancellationToken.None;
            }
        }

        public SpeedProfileSpec Speed
        {
            get
            {
                lock (_lock)
                {
                    return new SpeedProfileSpec
                    {
                        Name = _speed.Name,
                        CursorPxPerSec = _speed.CursorPxPerSec,
                        SettleMs = _speed.SettleMs,
                        ClickHoldMs = _speed.ClickHoldMs,
                        TypeIntervalMs = _speed.TypeIntervalMs,
                        NonBlockingCursor = _speed.NonBlockingCursor,
                        EventDrivenSettle = _speed.EventDrivenSettle
                    };
                }
            }
        }

        public bool EphemeralPrivacy { get { lock (_lock) return _policy.EphemeralPrivacy; } }
        public bool RedactPasswords { get { lock (_lock) return _policy.RedactPasswords; } }
        public bool DoubleEscStopEnabled { get { lock (_lock) return _policy.DoubleEscStopEnabled; } }

        public void ThrowIfStopped()
        {
            var cts = Volatile.Read(ref _batchCts);
            if (_userStopRequested || (cts != null && cts.IsCancellationRequested))
                throw new CuaException("USER_STOPPED", _humanInterruptReason ?? "Stopped by user (Double-Esc / HUD Stop).");
        }

        public object SetSpeedProfile(string? preset, double? cursorPxPerSec = null, int? settleMs = null, int? clickHoldMs = null, int? typeIntervalMs = null, bool? nonBlockingCursor = null, bool persist = false)
        {
            if (persist && Capabilities?.IsBounded == true)
                throw new CuaException("PERMISSION_DENIED_BOUNDED", "Policy cannot be persisted under bounded permission mode.");
            lock (_lock)
            {
                var spec = string.IsNullOrWhiteSpace(preset)
                    ? new SpeedProfileSpec
                    {
                        Name = _speed.Name,
                        CursorPxPerSec = _speed.CursorPxPerSec,
                        SettleMs = _speed.SettleMs,
                        ClickHoldMs = _speed.ClickHoldMs,
                        TypeIntervalMs = _speed.TypeIntervalMs,
                        NonBlockingCursor = _speed.NonBlockingCursor,
                        EventDrivenSettle = _speed.EventDrivenSettle
                    }
                    : SpeedProfileSpec.FromPreset(preset);
                if (cursorPxPerSec.HasValue) spec.CursorPxPerSec = Math.Clamp(cursorPxPerSec.Value, 0.0, 20000.0);
                if (settleMs.HasValue) spec.SettleMs = Math.Clamp(settleMs.Value, 0, 3000);
                if (clickHoldMs.HasValue) spec.ClickHoldMs = Math.Clamp(clickHoldMs.Value, 0, 500);
                if (typeIntervalMs.HasValue) spec.TypeIntervalMs = Math.Clamp(typeIntervalMs.Value, 0, 200);
                if (nonBlockingCursor.HasValue) spec.NonBlockingCursor = nonBlockingCursor.Value;
                _speed = spec;
                _policy.SpeedProfile = spec.Name;
                _hud?.SetSpeedProfile(spec.Name, spec.CursorPxPerSec, spec.NonBlockingCursor);
                if (persist) SavePolicyUnlocked();
                return new
                {
                    ok = true,
                    speed = spec
                };
            }
        }

        public object PushSteer(string kind, string? text = null, string? speed = null, string? source = null)
        {
            string k = string.IsNullOrWhiteSpace(kind) ? "redirect" : kind.Trim().ToLowerInvariant();
            long seq = Interlocked.Increment(ref _steerSeq);
            var dir = new SteerDirective
            {
                Seq = seq,
                TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Kind = k,
                Text = text,
                Speed = speed,
                Source = string.IsNullOrWhiteSpace(source) ? "user" : source.Trim()
            };

            if (k == "abort" || k == "stop")
            {
                RequestEmergencyStop(string.IsNullOrWhiteSpace(text) ? "实时纠偏中止" : $"实时纠偏中止: {text}");
            }
            else if (k == "pause")
            {
                _manualPaused = true;
                _hud?.ShowPaused(_activeTargetRootHwnd, string.IsNullOrWhiteSpace(text) ? "已实时暂停" : text, null);
            }
            else if (k == "resume")
            {
                _manualPaused = false;
                _humanInterrupted = false;
                _humanInterruptReason = null;
                RefreshInputBaseline();
            }
            else if (k == "speed" && !string.IsNullOrWhiteSpace(speed))
            {
                SetSpeedProfile(speed);
            }

            _steerQueue.Enqueue(dir);
            while (_steerQueue.Count > 64) _steerQueue.TryDequeue(out _);

            return new { ok = true, directive = dir, queueDepth = _steerQueue.Count };
        }

        public List<SteerDirective> DrainSteerDirectives()
        {
            var list = new List<SteerDirective>();
            while (_steerQueue.TryDequeue(out var d))
                list.Add(d);
            return list;
        }

        public object PollSteer(bool consume = true)
        {
            var items = consume ? DrainSteerDirectives() : _steerQueue.ToList();
            return new { ok = true, count = items.Count, directives = items };
        }

        public object ClearSteer()
        {
            int n = 0;
            while (_steerQueue.TryDequeue(out _)) n++;
            return new { ok = true, cleared = n };
        }

        public static bool IsElevated { get; } = CheckIsElevated();

        private static bool CheckIsElevated()
        {
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };

        public SafetyGuard(string policyPath)
        {
            _policyPath = policyPath;
            LoadPolicy();
        }

        public void AttachHud(OverlayHud hud)
        {
            _hud = hud;
            _hud.Enabled = _policy.OverlayEnabled;
            _hud.GetPolicySnapshot = () =>
            {
                lock (_lock)
                {
                    return new HudPolicySnapshot
                    {
                        OverlayEnabled = _policy.OverlayEnabled,
                        StopOnLockScreen = _policy.StopOnLockScreen,
                        HumanYieldMode = _policy.HumanYieldMode
                    };
                }
            };
            _hud.OverlayToggledFromTray += (enabled) => UpdatePolicy(null, null, null, null, null, null, enabled, persist: true);
            _hud.YieldModeChangedFromTray += (mode) => UpdatePolicy(null, null, null, mode, null, null, null, persist: true);
            _hud.LockScreenPolicyChangedFromTray += (stopOnLock) => UpdatePolicy(null, null, stopOnLock, null, null, null, null, persist: true);

            _hud.UserPauseRequested += () =>
            {
                _manualPaused = true;
                _humanInterrupted = true;
                _humanInterruptReason = "已手动暂停";
                _hud.ShowPaused(_activeTargetRootHwnd, "已手动暂停，点击「继续」恢复", null);
            };
            _hud.UserResumeRequested += () =>
            {
                _manualPaused = false;
                _humanInterrupted = false;
                _humanInterruptReason = null;
                RefreshInputBaseline();
                _hud.ShowRunning(_activeTargetRootHwnd, "", "已恢复执行");
            };
            _hud.UserStopRequested += () => RequestEmergencyStop("用户点击 HUD 终止按钮");
        }

        public void RequestEmergencyStop(string reason = "用户主动终止")
        {
            _userStopRequested = true;
            _manualPaused = false;
            _humanInterruptReason = reason;
            lock (_lock)
            {
                try { _batchCts?.Cancel(); } catch { }
            }
            try { Win32Input.RestoreAllGhostWindows(); } catch { }
            _hud?.DismissOnComplete(stoppedByUser: true);
            try { EmergencyStopTriggered?.Invoke(); } catch { }
        }

        public void SetQueueState(string? activeAgent, int queuedCount)
        {
            if (activeAgent != null) _activeAgentId = activeAgent;
            _queuedCount = Math.Max(0, queuedCount);
            _hud?.SetModeAndAgent(IsUltimateMode, _activeAgentId, _queuedCount);
        }

        public static string NormalizeProcessName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            var trimmed = Path.GetFileName(name.Trim());
            if (!trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                trimmed += ".exe";
            }
            return trimmed.ToLowerInvariant();
        }

        public void LoadPolicy()
        {
            lock (_lock)
            {
                try
                {
                    if (File.Exists(_policyPath))
                    {
                        var text = File.ReadAllText(_policyPath, Encoding.UTF8);
                        var parsed = JsonSerializer.Deserialize<SafetyPolicy>(text, JsonOpts);
                        if (parsed != null)
                        {
                            _policy = parsed;
                            _policy.HumanYieldMode = NormalizeYieldMode(_policy.HumanYieldMode);
                            _policy.HumanResumeIdleMs = Math.Clamp(_policy.HumanResumeIdleMs <= 0 ? 2500 : _policy.HumanResumeIdleMs, 500, 30000);
                            _policy.HumanPauseMaxWaitMs = Math.Clamp(_policy.HumanPauseMaxWaitMs <= 0 ? 60000 : _policy.HumanPauseMaxWaitMs, 3000, 300000);
                            _policy.StandbyAfterBatchMs = Math.Clamp(_policy.StandbyAfterBatchMs < 0 ? 4500 : _policy.StandbyAfterBatchMs, 0, 30000);
                            _policy.AllowedProcesses = (_policy.AllowedProcesses ?? new List<string>())
                                .Select(NormalizeProcessName).Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                            _policy.BlockedProcesses = (_policy.BlockedProcesses ?? new List<string>())
                                .Select(NormalizeProcessName).Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                            _speed = SpeedProfileSpec.FromPreset(_policy.SpeedProfile);
                            return;
                        }
                    }
                }
                catch { }

                _policy = new SafetyPolicy();
                SavePolicyUnlocked();
            }
        }

        private static string NormalizeYieldMode(string? mode)
        {
            var m = (mode ?? "ultimate").Trim().ToLowerInvariant();
            return m switch
            {
                "ultimate" or "ult" or "unstoppable" or "god" => "ultimate",
                "off" or "none" or "disabled" => "off",
                "hard_stop" or "hard" or "strict" => "hard_stop",
                "soft_pause" or "soft" => "soft_pause",
                _ => "ultimate"
            };
        }

        public string FocusPolicy { get { lock (_lock) return _policy.FocusPolicy; } }
        public string KeyboardPolicy { get { lock (_lock) return _policy.KeyboardPolicy; } }
        public string PointerInputPolicy { get { lock (_lock) return _policy.PointerInputPolicy; } }

        public object UpdatePolicy(
            bool? requireAuthForWrite,
            bool? allowPhysicalFallback,
            bool? stopOnLockScreen,
            string? humanYieldMode,
            int? humanResumeIdleMs,
            int? standbyAfterBatchMs,
            bool? overlayEnabled,
            bool persist,
            bool? dangerGuardEnabled = null,
            string? focusPolicy = null,
            string? keyboardPolicy = null,
            string? pointerInputPolicy = null,
            string? speedProfile = null,
            bool? doubleEscStopEnabled = null,
            bool? ephemeralPrivacy = null,
            bool? redactPasswords = null)
        {
            if (Capabilities?.IsBounded == true)
                throw new CuaException("PERMISSION_DENIED_BOUNDED", "Policy cannot be modified at runtime under bounded permission mode.");
            lock (_lock)
            {
                if (requireAuthForWrite.HasValue) _policy.RequireAuthForWrite = requireAuthForWrite.Value;
                if (allowPhysicalFallback.HasValue) _policy.AllowPhysicalFallback = allowPhysicalFallback.Value;
                if (stopOnLockScreen.HasValue) _policy.StopOnLockScreen = stopOnLockScreen.Value;
                if (dangerGuardEnabled.HasValue) _policy.DangerGuardEnabled = dangerGuardEnabled.Value;
                if (doubleEscStopEnabled.HasValue) _policy.DoubleEscStopEnabled = doubleEscStopEnabled.Value;
                if (ephemeralPrivacy.HasValue) _policy.EphemeralPrivacy = ephemeralPrivacy.Value;
                if (redactPasswords.HasValue) _policy.RedactPasswords = redactPasswords.Value;
                if (!string.IsNullOrWhiteSpace(humanYieldMode))
                {
                    _policy.HumanYieldMode = NormalizeYieldMode(humanYieldMode);
                    _hud?.SetModeAndAgent(IsUltimateMode, _activeAgentId, _queuedCount);
                }
                if (humanResumeIdleMs.HasValue) _policy.HumanResumeIdleMs = Math.Clamp(humanResumeIdleMs.Value, 500, 30000);
                if (standbyAfterBatchMs.HasValue) _policy.StandbyAfterBatchMs = Math.Clamp(standbyAfterBatchMs.Value, 0, 30000);
                if (overlayEnabled.HasValue)
                {
                    _policy.OverlayEnabled = overlayEnabled.Value;
                    if (_hud != null) _hud.Enabled = overlayEnabled.Value;
                }
                if (!string.IsNullOrWhiteSpace(focusPolicy))
                {
                    var fp = focusPolicy.Trim().ToLowerInvariant();
                    _policy.FocusPolicy = (fp == "preserve") ? "preserve" : "activate";
                }
                if (!string.IsNullOrWhiteSpace(keyboardPolicy))
                {
                    var kp = keyboardPolicy.Trim().ToLowerInvariant();
                    _policy.KeyboardPolicy = (kp == "preserve") ? "preserve" : "activate";
                }
                if (!string.IsNullOrWhiteSpace(pointerInputPolicy))
                {
                    var pp = pointerInputPolicy.Trim().ToLowerInvariant();
                    _policy.PointerInputPolicy = (pp == "targeted") ? "targeted" : "physical_allowed";
                }
                if (!string.IsNullOrWhiteSpace(speedProfile))
                {
                    _speed = SpeedProfileSpec.FromPreset(speedProfile);
                    _policy.SpeedProfile = _speed.Name;
                    _hud?.SetSpeedProfile(_speed.Name, _speed.CursorPxPerSec, _speed.NonBlockingCursor);
                }
                if (persist) SavePolicyUnlocked();
                return GetStatusUnlocked();
            }
        }

        private void SavePolicyUnlocked()
        {
            var dir = Path.GetDirectoryName(_policyPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(_policy, JsonOpts);
            File.WriteAllText(_policyPath, json, new UTF8Encoding(false));
        }

        public object GetStatus()
        {
            lock (_lock) { return GetStatusUnlocked(); }
        }

        private object GetStatusUnlocked()
        {
            var (locked, lockReason) = CheckScreenLocked();
            return new
            {
                requireAuthForWrite = _policy.RequireAuthForWrite,
                allowPhysicalFallback = _policy.AllowPhysicalFallback,
                focusPolicy = _policy.FocusPolicy,
                keyboardPolicy = _policy.KeyboardPolicy,
                pointerInputPolicy = _policy.PointerInputPolicy,
                stopOnLockScreen = _policy.StopOnLockScreen,
                humanYieldMode = _policy.HumanYieldMode,
                isUltimateMode = IsUltimateMode,
                isElevated = IsElevated,
                activeAgent = string.IsNullOrEmpty(_activeAgentId) ? null : _activeAgentId,
                queuedCount = _queuedCount,
                userStopRequested = _userStopRequested,
                humanResumeIdleMs = _policy.HumanResumeIdleMs,
                standbyAfterBatchMs = _policy.StandbyAfterBatchMs,
                overlayEnabled = _policy.OverlayEnabled,
                dangerGuardEnabled = _policy.DangerGuardEnabled,
                speedProfile = _speed.Name,
                speed = _speed,
                doubleEscStopEnabled = _policy.DoubleEscStopEnabled,
                ephemeralPrivacy = _policy.EphemeralPrivacy,
                redactPasswords = _policy.RedactPasswords,
                steerQueueDepth = _steerQueue.Count,
                ghostWindowCount = Win32Input.ListGhostWindows().Count,
                screenLocked = locked,
                screenLockReason = lockReason,
                humanInterrupted = _humanInterrupted,
                manualPaused = _manualPaused,
                humanInterruptReason = _humanInterruptReason,
                persistentAllowed = _policy.AllowedProcesses.OrderBy(x => x).ToArray(),
                sessionAllowed = _sessionAllowed.OrderBy(x => x).ToArray(),
                blockedProcesses = _policy.BlockedProcesses.OrderBy(x => x).ToArray(),
                policyPath = _policyPath,
                permission = Capabilities?.GetSummary()
            };
        }

        public object Authorize(string processName, string scope, bool allow)
        {
            if (Capabilities?.IsBounded == true)
                throw new CuaException("PERMISSION_DENIED_BOUNDED", "Authorization cannot be modified at runtime under bounded permission mode.");
            var norm = NormalizeProcessName(processName);
            if (string.IsNullOrEmpty(norm))
                throw new CuaException("INVALID_ARGUMENT", "processName is required.");

            lock (_lock)
            {
                if (allow && _policy.BlockedProcesses.Any(p => string.Equals(p, norm, StringComparison.OrdinalIgnoreCase)))
                    throw new CuaException("BLOCKED_PROCESS", $"Process '{norm}' is on the configured blocklist in policy.json.");

                if (string.Equals(scope, "persistent", StringComparison.OrdinalIgnoreCase))
                {
                    if (allow)
                    {
                        if (!_policy.AllowedProcesses.Any(p => string.Equals(p, norm, StringComparison.OrdinalIgnoreCase)))
                            _policy.AllowedProcesses.Add(norm);
                    }
                    else
                    {
                        _policy.AllowedProcesses.RemoveAll(p => string.Equals(p, norm, StringComparison.OrdinalIgnoreCase));
                        _sessionAllowed.Remove(norm);
                    }
                    SavePolicyUnlocked();
                }
                else
                {
                    if (allow) _sessionAllowed.Add(norm);
                    else _sessionAllowed.Remove(norm);
                }

                return new
                {
                    processName = norm,
                    scope = string.Equals(scope, "persistent", StringComparison.OrdinalIgnoreCase) ? "persistent" : "session",
                    allowed = allow,
                    persistentAllowed = _policy.AllowedProcesses.OrderBy(x => x).ToArray(),
                    sessionAllowed = _sessionAllowed.OrderBy(x => x).ToArray()
                };
            }
        }

        public bool IsProcessBlocked(string processName)
        {
            var norm = NormalizeProcessName(processName);
            lock (_lock)
            {
                return _policy.BlockedProcesses.Any(p => string.Equals(p, norm, StringComparison.OrdinalIgnoreCase));
            }
        }

        public bool IsProcessAuthorizedForWrite(string processName)
        {
            var norm = NormalizeProcessName(processName);
            lock (_lock)
            {
                if (_policy.BlockedProcesses.Any(p => string.Equals(p, norm, StringComparison.OrdinalIgnoreCase)))
                    return false;
                if (!_policy.RequireAuthForWrite)
                    return true;
                return _sessionAllowed.Contains(norm) ||
                       _policy.AllowedProcesses.Any(p => string.Equals(p, norm, StringComparison.OrdinalIgnoreCase));
            }
        }

        public bool AllowPhysicalFallback { get { lock (_lock) { return _policy.AllowPhysicalFallback; } } }
        public bool OverlayEnabled { get { lock (_lock) { return _policy.OverlayEnabled; } } }
        public bool DangerGuardEnabled { get { lock (_lock) { return _policy.DangerGuardEnabled; } } }
        public bool IsUltimateMode { get { lock (_lock) { return string.Equals(_policy.HumanYieldMode, "ultimate", StringComparison.OrdinalIgnoreCase); } } }
        public bool IsUserStopRequested => _userStopRequested;

        private static readonly System.Text.RegularExpressions.Regex DangerSemanticRegex = new(
            @"^(永久删除|彻底删除|清空回收站|全部清空|格式化|立即格式化|卸载|确认卸载|立即转账|确认转账|立即支付|确认付款|立即关机|重启电脑|注销登录|恢复出厂|Delete Permanently|Empty Recycle Bin|Format Disk|Uninstall|Transfer Now|Pay Now|Confirm Payment|Shut down|Factory Reset)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// Control-level semantic DangerGuard (<0.05ms): blocks destructive buttons (permanent delete, format, payment, shutdown)
        /// unless the caller explicitly passes force=true or disables dangerGuardEnabled in policy.json.
        /// </summary>
        public void EnsureNotDangerousAction(string? controlName, string? windowTitle, bool force)
        {
            if (!DangerGuardEnabled || string.IsNullOrWhiteSpace(controlName)) return;
            bool effectiveForce = force && (Capabilities == null || Capabilities.CanUseDangerForce);
            if (effectiveForce) return;
            var cleaned = controlName.Trim();
            if (DangerSemanticRegex.IsMatch(cleaned))
            {
                Capabilities?.WriteAudit(_activeAgentId, "danger_guard", false, "DANGER_ACTION_BLOCKED", cleaned, windowTitle);
                var hint = (Capabilities != null && !Capabilities.CanUseDangerForce)
                    ? "Bounded manifest prohibits { force: true } bypass on destructive buttons."
                    : "Pass { force: true } to confirm this high-risk action.";
                throw new CuaException(
                    "DANGER_ACTION_BLOCKED",
                    $"DangerGuard blocked destructive button '{cleaned}' in window '{windowTitle ?? ""}'. {hint}",
                    new { button = cleaned, windowTitle = windowTitle ?? "", hint });
            }
        }

        public bool IsDangerousSemantic(string? controlName)
        {
            if (!DangerGuardEnabled || string.IsNullOrWhiteSpace(controlName)) return false;
            return DangerSemanticRegex.IsMatch(controlName.Trim());
        }

        public void EnsureScreenUnlockedIfConfigured()
        {
            if (!_policy.StopOnLockScreen) return;
            var (locked, reason) = CheckScreenLocked();
            if (locked)
            {
                throw new CuaException("LOCKED_SCREEN", $"Operation aborted because stopOnLockScreen=true and Windows is locked ({reason}).");
            }
        }

        public void EnsureAuthorized(IntPtr hwnd, bool isWrite)
        {
            EnsureScreenUnlockedIfConfigured();
            var procName = GetProcessNameForWindow(hwnd);
            var exePath = GetProcessPathForWindow(hwnd);
            if (IsProcessBlocked(procName))
                throw new CuaException("BLOCKED_PROCESS", $"Process '{procName}' is listed in blockedProcesses.");
            Capabilities?.EnsureAppWindowAllowed(procName, exePath, isWrite, _activeAgentId);
            if (isWrite && !IsProcessAuthorizedForWrite(procName))
                throw new CuaException("AUTH_REQUIRED", $"Write operation on '{procName}' requires authorization. Call cua_authorize(processName='{procName}') first.", new { processName = procName, hwnd = hwnd.ToInt64() });
        }

        public void EnsureLaunchAllowed(string fileName)
        {
            EnsureScreenUnlockedIfConfigured();
            var norm = NormalizeProcessName(fileName);
            if (IsProcessBlocked(norm))
                throw new CuaException("BLOCKED_PROCESS", $"Refusing to launch blocked process '{norm}'.");
            Capabilities?.EnsureAppLaunchAllowed(fileName, _activeAgentId);
            if (!IsProcessAuthorizedForWrite(norm))
                throw new CuaException("AUTH_REQUIRED", $"Launching '{norm}' requires write authorization.");
        }

        public void EnsureKillAllowed(string processName, string? exePath = null)
        {
            EnsureScreenUnlockedIfConfigured();
            var norm = NormalizeProcessName(processName);
            if (IsProcessBlocked(norm))
                throw new CuaException("BLOCKED_PROCESS", $"Refusing to kill blocked process '{norm}'.");
            Capabilities?.EnsureAppTerminateAllowed(norm, exePath, _activeAgentId);
            if (!IsProcessAuthorizedForWrite(norm))
                throw new CuaException("AUTH_REQUIRED", $"Terminating '{norm}' requires write authorization.");
        }

        public void BeginBatch(IntPtr targetHwnd, string? agentId = null)
        {
            EnsureScreenUnlockedIfConfigured();
            lock (_lock)
            {
                _humanInterrupted = false;
                _manualPaused = false;
                _userStopRequested = false;
                _humanInterruptReason = null;
                _activeAgentId = string.IsNullOrWhiteSpace(agentId) ? "agent" : agentId.Trim();
                _batchStartInputTick = GetLastInputTick();
                _activeTargetRootHwnd = targetHwnd != IntPtr.Zero ? GetRootWindow(targetHwnd) : IntPtr.Zero;
                _batchActive = true;
                Volatile.Write(ref _batchCts, new CancellationTokenSource());
                _hud?.SetModeAndAgent(IsUltimateMode, _activeAgentId, _queuedCount);
                _hud?.SetSpeedProfile(_speed.Name, _speed.CursorPxPerSec, _speed.NonBlockingCursor);

                StopMonitorUnlocked();
                if (_policy.DoubleEscStopEnabled)
                {
                    _escCts = new CancellationTokenSource();
                    var escCt = _escCts.Token;
                    _escThread = new Thread(() => MonitorDoubleEscLoop(escCt))
                    {
                        IsBackground = true,
                        Name = "WinCuaDoubleEscWatcher"
                    };
                    _escThread.Start();
                }
                if (!string.Equals(_policy.HumanYieldMode, "off", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(_policy.HumanYieldMode, "ultimate", StringComparison.OrdinalIgnoreCase))
                {
                    _monitorCts = new CancellationTokenSource();
                    var ct = _monitorCts.Token;
                    _monitorThread = new Thread(() => MonitorHumanLoop(ct))
                    {
                        IsBackground = true,
                        Name = "WinCuaHumanMonitor"
                    };
                    _monitorThread.Start();
                }
            }
        }

        public void UpdateActiveTarget(IntPtr targetHwnd)
        {
            if (targetHwnd == IntPtr.Zero) return;
            _activeTargetRootHwnd = GetRootWindow(targetHwnd);
        }

        public void RefreshInputBaseline()
        {
            _batchStartInputTick = GetLastInputTick();
        }

        public IntPtr ActiveTargetRootHwnd => _activeTargetRootHwnd;

        public void EndBatch(bool success, long elapsedMs, bool isFinal, int? standbyOverrideMs, IntPtr preferredNextHwnd, string? standbyHint)
        {
            bool stopped = _userStopRequested;
            IntPtr lastTarget = _activeTargetRootHwnd;
            int standbyMs = standbyOverrideMs ?? _policy.StandbyAfterBatchMs;

            lock (_lock)
            {
                _batchActive = false;
                _activeTargetRootHwnd = IntPtr.Zero;
                Volatile.Write(ref _batchCts, null);
                StopMonitorUnlocked();
            }

            if (stopped || isFinal || !success || standbyMs <= 0)
            {
                _hud?.DismissOnComplete(stoppedByUser: stopped);
                return;
            }

            // Smooth standby glow for multi-turn / popup follow-up (auto-fades out if idle)
            var followTarget = preferredNextHwnd != IntPtr.Zero ? preferredNextHwnd : lastTarget;
            if (followTarget != IntPtr.Zero)
            {
                _hud?.EnterStandby(followTarget, standbyMs, standbyHint);
            }
            else
            {
                _hud?.DismissOnComplete(stoppedByUser: false);
            }
        }

        public void ResetHumanInterrupt()
        {
            lock (_lock)
            {
                _humanInterrupted = false;
                _manualPaused = false;
                _userStopRequested = false;
                _humanInterruptReason = null;
                Volatile.Write(ref _batchCts, null);
                while (_steerQueue.TryDequeue(out _)) { }
            }
            _hud?.HideAllImmediate();
        }

        /// <summary>
        /// Polite check before any physical fallback so we never steal focus while the user is actively typing in another window.
        /// </summary>
        public void WaitForTypingGapBeforePhysical()
        {
            if (_userStopRequested)
                throw new CuaException("USER_STOPPED", "Stopped by user via WinCUA HUD.");

            // In Ultimate / Off mode, user mouse/typing NEVER delays CUA execution!
            string mode = _policy.HumanYieldMode;
            if (string.Equals(mode, "ultimate", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase))
                return;

            var deadline = Environment.TickCount64 + 900;
            while (Environment.TickCount64 < deadline)
            {
                if (_userStopRequested)
                    throw new CuaException("USER_STOPPED", "Stopped by user via WinCUA HUD.");

                uint idleMs = unchecked((uint)Environment.TickCount - GetLastInputTick());
                if (idleMs >= 450) return;
                Thread.Sleep(50);
            }
        }

        /// <summary>
        /// Ultimate mode: completely immune to user mouse/keyboard — only stops when user clicks HUD Stop / Ctrl+Alt+Pause.
        /// Soft-pause mode: shows amber HUD with Resume/Stop buttons and auto-resumes after user leaves target window idle.
        /// </summary>
        public void CheckHumanIntervention(IntPtr targetHwnd)
        {
            if (targetHwnd != IntPtr.Zero) UpdateActiveTarget(targetHwnd);

            if (_userStopRequested)
                throw new CuaException("USER_STOPPED", "Stopped by user via WinCUA HUD.");

            string mode = _policy.HumanYieldMode;
            if ((string.Equals(mode, "ultimate", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase)) && !_manualPaused)
                return;

            bool triggered = _manualPaused || _humanInterrupted;
            if (!triggered && _batchActive && EvaluateHumanTouch(out var reason))
            {
                _humanInterrupted = true;
                _humanInterruptReason = reason;
                triggered = true;
            }

            if (!triggered) return;

            if (string.Equals(mode, "hard_stop", StringComparison.OrdinalIgnoreCase) && !_manualPaused)
            {
                _hud?.DismissOnComplete(stoppedByUser: true);
                throw new CuaException("HUMAN_INTERVENTION", $"Paused to yield control to user: {_humanInterruptReason}. Call cua_reset() when ready.");
            }

            // Soft-pause loop: friendly HUD + countdown auto-resume + instant Resume / Stop buttons
            long pauseStarted = Environment.TickCount64;
            long lastTouchTick = Environment.TickCount64;
            uint prevInputTick = GetLastInputTick();
            int idleNeeded = _policy.HumanResumeIdleMs;
            int maxWait = _policy.HumanPauseMaxWaitMs;

            while (true)
            {
                if (_userStopRequested)
                    throw new CuaException("USER_STOPPED", "Stopped by user via WinCUA HUD.");

                if (!_manualPaused && !_humanInterrupted)
                {
                    // User clicked Resume button!
                    RefreshInputBaseline();
                    return;
                }

                long now = Environment.TickCount64;
                if (now - pauseStarted > maxWait)
                {
                    _hud?.DismissOnComplete(stoppedByUser: true);
                    throw new CuaException("HUMAN_PAUSE_TIMEOUT", $"Soft-pause waited over {maxWait / 1000}s without resuming.");
                }

                if (_manualPaused)
                {
                    _hud?.ShowPaused(targetHwnd, "已暂停，点击「继续」恢复", null);
                }
                else
                {
                    uint curTick = GetLastInputTick();
                    bool stillTouchingTarget = IsCursorOverTarget() || (curTick != prevInputTick && IsTargetForeground());
                    if (stillTouchingTarget)
                    {
                        lastTouchTick = now;
                        prevInputTick = curTick;
                    }

                    long idleElapsed = now - lastTouchTick;
                    if (idleElapsed >= idleNeeded)
                    {
                        // User finished touching target window -> smoothly resume!
                        _humanInterrupted = false;
                        _humanInterruptReason = null;
                        RefreshInputBaseline();
                        _hud?.ShowRunning(targetHwnd, "", "已自动恢复执行");
                        return;
                    }

                    double remainSec = Math.Max(0.1, (idleNeeded - idleElapsed) / 1000.0);
                    _hud?.ShowPaused(targetHwnd, "检测到你在操作，已让路", remainSec);
                }

                Thread.Sleep(70);
            }
        }

        private void StopMonitorUnlocked()
        {
            var mCts = _monitorCts;
            _monitorCts = null;
            _monitorThread = null;
            if (mCts != null) { try { mCts.Cancel(); } catch { } try { mCts.Dispose(); } catch { } }

            var eCts = _escCts;
            _escCts = null;
            _escThread = null;
            if (eCts != null) { try { eCts.Cancel(); } catch { } try { eCts.Dispose(); } catch { } }
        }

        private void MonitorDoubleEscLoop(CancellationToken ct)
        {
            const int VK_ESCAPE = 0x1B;
            long lastEscTick = 0;
            bool escWasDown = false;
            while (!ct.IsCancellationRequested && _batchActive)
            {
                try
                {
                    bool down = (GetAsyncKeyState(VK_ESCAPE) & 0x8000) != 0;
                    if (down && !escWasDown)
                    {
                        long now = Environment.TickCount64;
                        if (lastEscTick > 0 && (now - lastEscTick) <= 800)
                        {
                            lastEscTick = 0;
                            RequestEmergencyStop("双按 Esc (<800ms) 原子急停");
                            break;
                        }
                        lastEscTick = now;
                    }
                    escWasDown = down;
                    Thread.Sleep(18);
                }
                catch { break; }
            }
        }

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private void MonitorHumanLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _batchActive)
            {
                try
                {
                    if (!_humanInterrupted && !_manualPaused && EvaluateHumanTouch(out var reason))
                    {
                        _humanInterrupted = true;
                        _humanInterruptReason = reason;
                    }
                    Thread.Sleep(45);
                }
                catch { break; }
            }
        }

        private bool IsCursorOverTarget()
        {
            var targetRoot = _activeTargetRootHwnd;
            if (targetRoot == IntPtr.Zero) return false;
            if (GetCursorPos(out var pt))
            {
                var under = WindowFromPoint(pt);
                if (under != IntPtr.Zero && GetRootWindow(under) == targetRoot)
                    return true;
            }
            return false;
        }

        private bool IsTargetForeground()
        {
            var targetRoot = _activeTargetRootHwnd;
            if (targetRoot == IntPtr.Zero) return false;
            var fg = GetForegroundWindow();
            return fg != IntPtr.Zero && GetRootWindow(fg) == targetRoot;
        }

        private bool EvaluateHumanTouch(out string reason)
        {
            reason = string.Empty;
            var targetRoot = _activeTargetRootHwnd;
            if (targetRoot == IntPtr.Zero) return false;

            var lastTick = GetLastInputTick();
            if (lastTick == _batchStartInputTick) return false;

            if (IsCursorOverTarget())
            {
                reason = "鼠标进入目标窗口";
                return true;
            }
            if (IsTargetForeground())
            {
                reason = "正在前台操作目标窗口";
                return true;
            }
            return false;
        }

        public static (bool locked, string? reason) CheckScreenLocked()
        {
            var hDesk = OpenInputDesktop(0, false, DESKTOP_READOBJECTS | DESKTOP_SWITCHDESKTOP);
            if (hDesk == IntPtr.Zero)
            {
                hDesk = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
                if (hDesk == IntPtr.Zero) return (true, "secure/locked desktop");
            }

            try
            {
                var buf = new byte[256];
                if (GetUserObjectInformationW(hDesk, UOI_NAME, buf, buf.Length, out var needed))
                {
                    var deskName = Encoding.Unicode.GetString(buf, 0, Math.Max(0, needed - 2)).TrimEnd('\0');
                    if (!string.Equals(deskName, "Default", StringComparison.OrdinalIgnoreCase))
                        return (true, $"input desktop is '{deskName}'");
                }
            }
            finally { CloseDesktop(hDesk); }

            var fg = GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                var proc = GetProcessNameForWindow(fg);
                if (string.Equals(proc, "lockapp.exe", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(proc, "logonui.exe", StringComparison.OrdinalIgnoreCase))
                    return (true, $"foreground process is '{proc}'");
            }

            return (false, null);
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, (string Name, string? ExePath, long ExpireTick)> _pidNameCache = new();

        public static string GetProcessNameForWindow(IntPtr hwnd)
        {
            return ResolveProcessIdentityForWindow(hwnd).Name;
        }

        public static string? GetProcessPathForWindow(IntPtr hwnd)
        {
            return ResolveProcessIdentityForWindow(hwnd).ExePath;
        }

        private static (string Name, string? ExePath) ResolveProcessIdentityForWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return (string.Empty, null);
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0) return (string.Empty, null);
            long now = Environment.TickCount64;
            if (_pidNameCache.TryGetValue(pid, out var cached) && now < cached.ExpireTick)
            {
                return (cached.Name, cached.ExePath);
            }
            string resolved;
            string? exePath = null;
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                resolved = NormalizeProcessName(proc.ProcessName);
                try { exePath = proc.MainModule?.FileName; } catch { }
            }
            catch { resolved = $"pid-{pid}.exe"; }
            if (_pidNameCache.Count > 256) _pidNameCache.Clear();
            _pidNameCache[pid] = (resolved, exePath, now + 5000);
            return (resolved, exePath);
        }

        public static IntPtr GetRootWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return IntPtr.Zero;
            var root = GetAncestor(hwnd, GA_ROOT);
            return root != IntPtr.Zero ? root : hwnd;
        }

        private static uint GetLastInputTick()
        {
            var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            return GetLastInputInfo(ref info) ? info.dwTime : 0;
        }

        private const uint DESKTOP_READOBJECTS = 0x0001;
        private const uint DESKTOP_SWITCHDESKTOP = 0x0100;
        private const int UOI_NAME = 2;
        private const uint GA_ROOT = 2;

        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X; public int Y; }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(IntPtr hDesktop);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool GetUserObjectInformationW(IntPtr hObj, int nIndex, byte[] pvInfo, int nLength, out int lpnLengthNeeded);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll")]
        private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(POINT point);
    }
}

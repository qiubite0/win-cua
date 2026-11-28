using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace WinCuaDriver
{
    public sealed class SafetyPolicy
    {
        public bool RequireAuthForWrite { get; set; } = false;
        public bool AllowPhysicalFallback { get; set; } = true;
        public bool HumanYieldEnabled { get; set; } = true;
        public List<string> AllowedProcesses { get; set; } = new List<string>();
        public List<string> BlockedProcesses { get; set; } = new List<string>
        {
            "lockapp.exe",
            "logonui.exe",
            "lsass.exe"
        };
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

        // Human intervention tracking
        private volatile bool _humanInterrupted;
        private string? _humanInterruptReason;
        private uint _batchStartInputTick;
        private IntPtr _activeTargetRootHwnd = IntPtr.Zero;
        private volatile bool _batchActive;
        private CancellationTokenSource? _monitorCts;
        private Thread? _monitorThread;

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
                            _policy.AllowedProcesses = (_policy.AllowedProcesses ?? new List<string>())
                                .Select(NormalizeProcessName).Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                            _policy.BlockedProcesses = (_policy.BlockedProcesses ?? new List<string>())
                                .Select(NormalizeProcessName).Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                            return;
                        }
                    }
                }
                catch
                {
                    // Fallback to defaults if corrupted
                }

                _policy = new SafetyPolicy();
                SavePolicyUnlocked();
            }
        }

        public object UpdatePolicy(bool? requireAuthForWrite, bool? allowPhysicalFallback, bool? humanYieldEnabled, bool persist)
        {
            lock (_lock)
            {
                if (requireAuthForWrite.HasValue) _policy.RequireAuthForWrite = requireAuthForWrite.Value;
                if (allowPhysicalFallback.HasValue) _policy.AllowPhysicalFallback = allowPhysicalFallback.Value;
                if (humanYieldEnabled.HasValue) _policy.HumanYieldEnabled = humanYieldEnabled.Value;
                if (persist) SavePolicyUnlocked();
                return GetStatusUnlocked();
            }
        }

        private void SavePolicyUnlocked()
        {
            var dir = Path.GetDirectoryName(_policyPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            var json = JsonSerializer.Serialize(_policy, JsonOpts);
            File.WriteAllText(_policyPath, json, new UTF8Encoding(false));
        }

        public object GetStatus()
        {
            lock (_lock)
            {
                return GetStatusUnlocked();
            }
        }

        private object GetStatusUnlocked()
        {
            var (locked, lockReason) = CheckScreenLocked();
            return new
            {
                requireAuthForWrite = _policy.RequireAuthForWrite,
                allowPhysicalFallback = _policy.AllowPhysicalFallback,
                humanYieldEnabled = _policy.HumanYieldEnabled,
                screenLocked = locked,
                screenLockReason = lockReason,
                humanInterrupted = _humanInterrupted,
                humanInterruptReason = _humanInterruptReason,
                persistentAllowed = _policy.AllowedProcesses.OrderBy(x => x).ToArray(),
                sessionAllowed = _sessionAllowed.OrderBy(x => x).ToArray(),
                blockedProcesses = _policy.BlockedProcesses.OrderBy(x => x).ToArray(),
                policyPath = _policyPath
            };
        }

        public object Authorize(string processName, string scope, bool allow)
        {
            var norm = NormalizeProcessName(processName);
            if (string.IsNullOrEmpty(norm))
            {
                throw new CuaException("INVALID_ARGUMENT", "processName is required.");
            }

            lock (_lock)
            {
                if (allow && _policy.BlockedProcesses.Any(p => string.Equals(p, norm, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new CuaException("BLOCKED_PROCESS", $"Process '{norm}' is on the hard security blocklist and cannot be authorized.");
                }

                if (string.Equals(scope, "persistent", StringComparison.OrdinalIgnoreCase))
                {
                    if (allow)
                    {
                        if (!_policy.AllowedProcesses.Any(p => string.Equals(p, norm, StringComparison.OrdinalIgnoreCase)))
                        {
                            _policy.AllowedProcesses.Add(norm);
                        }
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
                    if (allow)
                    {
                        _sessionAllowed.Add(norm);
                    }
                    else
                    {
                        _sessionAllowed.Remove(norm);
                    }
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
                {
                    return false;
                }
                if (!_policy.RequireAuthForWrite)
                {
                    return true;
                }
                return _sessionAllowed.Contains(norm) ||
                       _policy.AllowedProcesses.Any(p => string.Equals(p, norm, StringComparison.OrdinalIgnoreCase));
            }
        }

        public bool AllowPhysicalFallback
        {
            get { lock (_lock) { return _policy.AllowPhysicalFallback; } }
        }

        public void EnsureScreenUnlocked()
        {
            var (locked, reason) = CheckScreenLocked();
            if (locked)
            {
                throw new CuaException("LOCKED_SCREEN", $"Operation aborted because Windows desktop is locked or switched ({reason}).");
            }
        }

        public void EnsureAuthorized(IntPtr hwnd, bool isWrite)
        {
            EnsureScreenUnlocked();
            var procName = GetProcessNameForWindow(hwnd);
            if (IsProcessBlocked(procName))
            {
                throw new CuaException("BLOCKED_PROCESS", $"Access to security-sensitive process '{procName}' is permanently blocked.");
            }
            if (isWrite && !IsProcessAuthorizedForWrite(procName))
            {
                throw new CuaException(
                    "AUTH_REQUIRED",
                    $"Write operation on '{procName}' requires authorization. Call cua_authorize(processName='{procName}') first.",
                    new { processName = procName, hwnd = hwnd.ToInt64() });
            }
        }

        public void BeginBatch(IntPtr targetHwnd)
        {
            EnsureScreenUnlocked();
            lock (_lock)
            {
                _humanInterrupted = false;
                _humanInterruptReason = null;
                _batchStartInputTick = GetLastInputTick();
                _activeTargetRootHwnd = targetHwnd != IntPtr.Zero ? GetRootWindow(targetHwnd) : IntPtr.Zero;
                _batchActive = true;

                StopMonitorUnlocked();
                if (_policy.HumanYieldEnabled)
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
            // Called right after our own physical fallback input so we don't trip our own human-touch monitor
            _batchStartInputTick = GetLastInputTick();
        }

        public void EndBatch()
        {
            lock (_lock)
            {
                _batchActive = false;
                _activeTargetRootHwnd = IntPtr.Zero;
                StopMonitorUnlocked();
            }
        }

        public void ResetHumanInterrupt()
        {
            lock (_lock)
            {
                _humanInterrupted = false;
                _humanInterruptReason = null;
            }
        }

        public void CheckHumanIntervention(IntPtr targetHwnd)
        {
            if (!_policy.HumanYieldEnabled) return;
            if (targetHwnd != IntPtr.Zero)
            {
                UpdateActiveTarget(targetHwnd);
            }

            if (_humanInterrupted)
            {
                throw new CuaException(
                    "HUMAN_INTERVENTION",
                    $"Paused immediately to yield control to user: {_humanInterruptReason ?? "human touched target window"}. Call cua_reset() when ready to resume.");
            }

            if (_batchActive && EvaluateHumanTouch(out var reason))
            {
                _humanInterrupted = true;
                _humanInterruptReason = reason;
                throw new CuaException(
                    "HUMAN_INTERVENTION",
                    $"Paused immediately to yield control to user: {reason}. Call cua_reset() when ready to resume.");
            }
        }

        private void StopMonitorUnlocked()
        {
            try
            {
                _monitorCts?.Cancel();
            }
            catch { }
            _monitorCts = null;
            _monitorThread = null;
        }

        private void MonitorHumanLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _batchActive)
            {
                try
                {
                    if (EvaluateHumanTouch(out var reason))
                    {
                        _humanInterrupted = true;
                        _humanInterruptReason = reason;
                        break;
                    }
                    Thread.Sleep(35);
                }
                catch
                {
                    break;
                }
            }
        }

        private bool EvaluateHumanTouch(out string reason)
        {
            reason = string.Empty;
            var targetRoot = _activeTargetRootHwnd;
            if (targetRoot == IntPtr.Zero) return false;

            var lastTick = GetLastInputTick();
            if (lastTick == _batchStartInputTick)
            {
                return false;
            }

            if (GetCursorPos(out var pt))
            {
                var underCursor = WindowFromPoint(pt);
                if (underCursor != IntPtr.Zero)
                {
                    var cursorRoot = GetRootWindow(underCursor);
                    if (cursorRoot == targetRoot)
                    {
                        reason = "physical cursor entered target window";
                        return true;
                    }
                }
            }

            var fg = GetForegroundWindow();
            if (fg != IntPtr.Zero && GetRootWindow(fg) == targetRoot)
            {
                reason = "physical input detected while target window is foreground";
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
                if (hDesk == IntPtr.Zero)
                {
                    return (true, "OpenInputDesktop failed (secure/locked desktop)");
                }
            }

            try
            {
                var buf = new byte[256];
                if (GetUserObjectInformationW(hDesk, UOI_NAME, buf, buf.Length, out var needed))
                {
                    var deskName = Encoding.Unicode.GetString(buf, 0, Math.Max(0, needed - 2)).TrimEnd('\0');
                    if (!string.Equals(deskName, "Default", StringComparison.OrdinalIgnoreCase))
                    {
                        return (true, $"input desktop is '{deskName}'");
                    }
                }
            }
            finally
            {
                CloseDesktop(hDesk);
            }

            var fg = GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                var proc = GetProcessNameForWindow(fg);
                if (string.Equals(proc, "lockapp.exe", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(proc, "logonui.exe", StringComparison.OrdinalIgnoreCase))
                {
                    return (true, $"foreground process is '{proc}'");
                }
            }

            return (false, null);
        }

        public static string GetProcessNameForWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return string.Empty;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0) return string.Empty;
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                return NormalizeProcessName(proc.ProcessName);
            }
            catch
            {
                return $"pid-{pid}.exe";
            }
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
        private struct LASTINPUTINFO
        {
            public uint cbSize;
            public uint dwTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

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

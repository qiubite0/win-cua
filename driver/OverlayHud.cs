using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace WinCuaDriver
{
    public enum HudState
    {
        Hidden,
        Running,
        Standby,
        Paused,
        FadingOut
    }

    public sealed class ActionTraceItem
    {
        public Rectangle ScreenRect { get; set; }
        public string Label { get; set; } = string.Empty;
        public long CreatedTick { get; set; }
        public int DurationMs { get; set; } = 820;
        public Color AccentColor { get; set; } = Color.FromArgb(56, 189, 248);
    }

    public sealed class CoachAnnotationItem
    {
        public string Id { get; set; } = string.Empty;
        public IntPtr Hwnd { get; set; } = IntPtr.Zero;
        public Rectangle Rect { get; set; } // window-relative if Hwnd != 0, otherwise screen coords
        public string Shape { get; set; } = "circle"; // "circle" | "box" | "arrow" | "spotlight"
        public string Label { get; set; } = string.Empty;
        public string? StepBadge { get; set; }
        public Color AccentColor { get; set; } = Color.FromArgb(6, 182, 212);
        public Color BgColor { get; set; } = Color.FromArgb(232, 15, 23, 42);
        public Color TextColor { get; set; } = Color.White;
        public long CreatedTick { get; set; }
        public int TtlMs { get; set; } = 15000;
    }

    public sealed class HudPolicySnapshot
    {
        public bool OverlayEnabled { get; set; }
        public bool StopOnLockScreen { get; set; }
        public string HumanYieldMode { get; set; } = "soft_pause";
    }

    /// <summary>
    /// Commercial-grade 32-bit Per-Pixel Alpha Aurora Rainbow Glow Border,
    /// Action Trace with Click Ripples, Non-Activating Bottom-Docked Aurora Island,
    /// System Tray quick controls, Global Panic Hotkey, and 2.5s Zero-Residue Watchdog.
    /// </summary>
    public sealed class OverlayHud : IDisposable
    {
        private readonly ManualResetEventSlim _ready = new ManualResetEventSlim(false);
        private Thread? _uiThread;
        private AuroraGlowForm? _glowForm;
        private AuroraIslandForm? _islandForm;
        private VirtualCursorSpriteForm? _cursorForm;
        private PiPMirrorForm? _pipForm;
        private CoachOverlayForm? _coachForm;
        private NotifyIcon? _trayIcon;
        private Mutex? _trayMutex;
        private bool _ownsTrayMutex;
        private volatile bool _disposed;
        private volatile bool _enabled = true;

        public event Action? UserPauseRequested;
        public event Action? UserResumeRequested;
        public event Action? UserStopRequested;
        public event Action<bool>? OverlayToggledFromTray;
        public event Action<string>? YieldModeChangedFromTray;
        public event Action<bool>? LockScreenPolicyChangedFromTray;
        public Func<HudPolicySnapshot>? GetPolicySnapshot;
        public Func<IntPtr, GpuFrame?>? CapturePipFrame;

        public OverlayHud(bool enabled)
        {
            _enabled = enabled;
            StartUiThread();
        }

        public bool Enabled
        {
            get => _enabled;
            set
            {
                _enabled = value;
                if (!value) HideAllImmediate();
            }
        }

        private void StartUiThread()
        {
            _uiThread = new Thread(() =>
            {
                try { Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); } catch { }

                try
                {
                    _glowForm = new AuroraGlowForm();
                    _islandForm = new AuroraIslandForm();
                    _cursorForm = new VirtualCursorSpriteForm();
                    _pipForm = new PiPMirrorForm(() => CapturePipFrame);
                    _coachForm = new CoachOverlayForm();
                    _islandForm.PauseClicked += () => UserPauseRequested?.Invoke();
                    _islandForm.ResumeClicked += () => UserResumeRequested?.Invoke();
                    _islandForm.StopClicked += () => UserStopRequested?.Invoke();
                    _islandForm.PanicHotkeyPressed += () => UserStopRequested?.Invoke();
                    _islandForm.WatchdogExpired += () => _glowForm?.StartFadeOut(280);

                    var hGlow = _glowForm.Handle;
                    var hIsland = _islandForm.Handle;
                    var hCursor = _cursorForm.Handle;
                    var hPip = _pipForm.Handle;
                    var hCoach = _coachForm.Handle;
                    ExcludeFromCapture(hGlow);
                    ExcludeFromCapture(hIsland);
                    ExcludeFromCapture(hCursor);
                    ExcludeFromCapture(hPip);
                    ExcludeFromCapture(hCoach);
                    _islandForm.RegisterPanicHotkey();

                    InitSingleInstanceTrayIcon();

                    _ready.Set();
                    Application.Run();
                }
                catch
                {
                    _ready.Set();
                }
            })
            {
                IsBackground = true,
                Name = "WinCuaAuroraHud"
            };
            _uiThread.SetApartmentState(ApartmentState.STA);
            _uiThread.Start();
            _ready.Wait(1500);
        }

        private void InitSingleInstanceTrayIcon()
        {
            try
            {
                _trayMutex = new Mutex(false, @"Local\WinCuaTrayIcon_Single");
                try { _ownsTrayMutex = _trayMutex.WaitOne(0); }
                catch (AbandonedMutexException) { _ownsTrayMutex = true; }
                if (!_ownsTrayMutex) return;

                var menu = new ContextMenuStrip();
                var header = new ToolStripMenuItem("WinCUA v7.0 FlashCore · 实时 Hybrid-RIL 桌面内核") { Enabled = false };
                var miGlow = new ToolStripMenuItem("彩色流光 HUD 与操作留痕") { CheckOnClick = false };
                var miUltimate = new ToolStripMenuItem("⚡ 终极模式（鼠标不打断，仅点终止才停）");
                var miSoft = new ToolStripMenuItem("人手让路：柔和软暂停 (2.5s 自动继续)");
                var miOff = new ToolStripMenuItem("挂机全速模式 (不暂停)");
                var miLock = new ToolStripMenuItem("远程锁屏不停手 (RDP 挂机友好)");
                var miStop = new ToolStripMenuItem("⏹ 立即终止当前及排队任务 (Ctrl+Alt+Pause)");
                var miHide = new ToolStripMenuItem("立即隐藏发光层");

                menu.Opening += (_, _) =>
                {
                    var snap = GetPolicySnapshot?.Invoke() ?? new HudPolicySnapshot { OverlayEnabled = _enabled };
                    miGlow.Checked = snap.OverlayEnabled;
                    miUltimate.Checked = string.Equals(snap.HumanYieldMode, "ultimate", StringComparison.OrdinalIgnoreCase);
                    miSoft.Checked = string.Equals(snap.HumanYieldMode, "soft_pause", StringComparison.OrdinalIgnoreCase);
                    miOff.Checked = string.Equals(snap.HumanYieldMode, "off", StringComparison.OrdinalIgnoreCase);
                    miLock.Checked = !snap.StopOnLockScreen;
                };

                miGlow.Click += (_, _) =>
                {
                    var next = !_enabled;
                    _enabled = next;
                    OverlayToggledFromTray?.Invoke(next);
                    if (!next) HideAllImmediate();
                };
                miUltimate.Click += (_, _) => YieldModeChangedFromTray?.Invoke("ultimate");
                miSoft.Click += (_, _) => YieldModeChangedFromTray?.Invoke("soft_pause");
                miOff.Click += (_, _) => YieldModeChangedFromTray?.Invoke("off");
                miLock.Click += (_, _) =>
                {
                    var snap = GetPolicySnapshot?.Invoke();
                    bool currentlyContinuesOnLock = snap == null || !snap.StopOnLockScreen;
                    // Toggle StopOnLockScreen
                    LockScreenPolicyChangedFromTray?.Invoke(currentlyContinuesOnLock);
                };
                miStop.Click += (_, _) => UserStopRequested?.Invoke();
                miHide.Click += (_, _) => HideAllImmediate();

                menu.Items.AddRange(new ToolStripItem[]
                {
                    header,
                    new ToolStripSeparator(),
                    miGlow,
                    miUltimate,
                    miSoft,
                    miOff,
                    miLock,
                    new ToolStripSeparator(),
                    miStop,
                    miHide
                });

                _trayIcon = new NotifyIcon
                {
                    Icon = CreateAuroraTrayIcon(),
                    Text = "WinCUA v7.0 FlashCore — OS 原生实时桌面内核",
                    ContextMenuStrip = menu,
                    Visible = true
                };
            }
            catch { }
        }

        private static Icon CreateAuroraTrayIcon()
        {
            using var bmp = new Bitmap(24, 24, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using var bgBrush = new LinearGradientBrush(new Rectangle(1, 1, 22, 22), Color.FromArgb(0, 240, 255), Color.FromArgb(168, 85, 247), 45f);
                g.FillEllipse(bgBrush, 1, 1, 22, 22);
                using var innerBrush = new SolidBrush(Color.FromArgb(12, 18, 34));
                g.FillEllipse(innerBrush, 4, 4, 16, 16);
                using var pen = new Pen(Color.FromArgb(56, 232, 255), 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLines(pen, new[] { new Point(7, 12), new Point(11, 16), new Point(17, 9) });
            }
            IntPtr hIcon = bmp.GetHicon();
            try
            {
                return (Icon)Icon.FromHandle(hIcon).Clone();
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }

        private void RunOnUi(Action action)
        {
            if (_disposed) return;
            var form = _islandForm;
            if (form == null || form.IsDisposed || !form.IsHandleCreated) return;
            try { form.BeginInvoke(action); } catch { }
        }

        private volatile bool _isUltimateMode = true;
        private volatile string _agentLabel = string.Empty;
        private volatile int _queuedCount;

        public void SetModeAndAgent(bool isUltimate, string? agentId, int queuedCount)
        {
            _isUltimateMode = isUltimate;
            _agentLabel = string.IsNullOrWhiteSpace(agentId) ? string.Empty : agentId.Trim();
            _queuedCount = Math.Max(0, queuedCount);
            RunOnUi(() => _islandForm?.SetModeAndAgent(isUltimate, _agentLabel, _queuedCount));
        }

        public void SetSpeedProfile(string profileName, double cursorPxPerSec, bool nonBlocking)
        {
            RunOnUi(() => _cursorForm?.SetSpeed(cursorPxPerSec, nonBlocking));
        }

        public object ShowCoachAnnotations(List<CoachAnnotationItem> items, bool clearExisting = false)
        {
            var list = items ?? new List<CoachAnnotationItem>();
            RunOnUi(() => _coachForm?.SetAnnotations(list, clearExisting));
            return new
            {
                ok = true,
                visible = list.Count > 0,
                count = list.Count,
                excludedFromCapture = true
            };
        }

        public object ClearCoachAnnotations()
        {
            RunOnUi(() => _coachForm?.ClearAll());
            return new { ok = true, cleared = true, visible = false };
        }

        public object GetCoachStatus()
        {
            var f = _coachForm;
            return new
            {
                ok = true,
                visible = f?.HasActiveAnnotations == true,
                count = f?.ActiveCount ?? 0,
                excludedFromCapture = true
            };
        }

        public static Color ParseHexColor(string? hex, Color fallback)
        {
            if (string.IsNullOrWhiteSpace(hex)) return fallback;
            try
            {
                string s = hex.Trim();
                if (!s.StartsWith("#")) s = "#" + s;
                return ColorTranslator.FromHtml(s);
            }
            catch { return fallback; }
        }

        public void ShowRunning(IntPtr targetHwnd, string windowTitle, string actionText, double? progress = null)
        {
            if (!_enabled) return;
            RunOnUi(() =>
            {
                if (targetHwnd != IntPtr.Zero)
                    _glowForm?.SetTarget(targetHwnd, HudState.Running);
                _islandForm?.SetModeAndAgent(_isUltimateMode, _agentLabel, _queuedCount);
                _islandForm?.UpdateRunning(targetHwnd, FormatStatus(windowTitle, actionText), progress);
            });
        }

        public void FlashAction(IntPtr targetHwnd, Rectangle relativeControlRect, string label, Color? accent = null)
        {
            if (!_enabled || targetHwnd == IntPtr.Zero) return;
            if (!Win32Input.GetWindowBounds(targetHwnd, out var wRect)) return;

            var screenRect = new Rectangle(
                wRect.Left + relativeControlRect.X,
                wRect.Top + relativeControlRect.Y,
                Math.Max(18, relativeControlRect.Width),
                Math.Max(18, relativeControlRect.Height));

            RunOnUi(() =>
            {
                _glowForm?.SetTarget(targetHwnd, HudState.Running);
                _glowForm?.AddTrace(new ActionTraceItem
                {
                    ScreenRect = screenRect,
                    Label = label,
                    CreatedTick = Environment.TickCount64,
                    DurationMs = 820,
                    AccentColor = accent ?? Color.FromArgb(56, 189, 248)
                });
                _cursorForm?.ShowAt(
                    screenRect.Left + screenRect.Width / 2,
                    screenRect.Top + screenRect.Height / 2,
                    string.IsNullOrWhiteSpace(_agentLabel) ? "agent" : _agentLabel,
                    accent ?? Color.FromArgb(56, 189, 248));
                _islandForm?.UpdateRunning(targetHwnd, label, null);
            });
        }

        public void ShowPaused(IntPtr targetHwnd, string message, double? autoResumeRemainingSec)
        {
            if (!_enabled) return;
            var text = autoResumeRemainingSec.HasValue
                ? $"{message} · {autoResumeRemainingSec.Value:0.0}s 后自动继续"
                : message;
            RunOnUi(() =>
            {
                if (targetHwnd != IntPtr.Zero)
                    _glowForm?.SetTarget(targetHwnd, HudState.Paused);
                _islandForm?.UpdatePaused(targetHwnd, text);
            });
        }

        /// <summary>
        /// Smoothly transitions into a gentle standby glow for multi-turn / popup follow-up (no abrupt flicker).
        /// Automatically fades out smoothly if no follow-up action arrives within standbyMs.
        /// </summary>
        public void EnterStandby(IntPtr preferredHwnd, int standbyMs, string? hintText = null)
        {
            if (!_enabled) return;
            int clamped = Math.Clamp(standbyMs, 800, 30000);
            var msg = string.IsNullOrWhiteSpace(hintText) ? "等待后续识别与控制…" : hintText;
            RunOnUi(() =>
            {
                _glowForm?.EnterStandby(preferredHwnd, clamped);
                _islandForm?.EnterStandby(preferredHwnd, msg, clamped);
            });
        }

        /// <summary>
        /// Unconditionally dismisses both the glow border and floating island smoothly when a task finishes.
        /// Never depends on targetHwnd so zero residue is guaranteed.
        /// </summary>
        public void DismissOnComplete(bool stoppedByUser = false)
        {
            RunOnUi(() =>
            {
                if (stoppedByUser)
                {
                    _glowForm?.StartFadeOut(320);
                    _cursorForm?.HideImmediate();
                    _coachForm?.ClearAll();
                    _islandForm?.ShowBriefDismiss("已停止", isStop: true, fadeMs: 420);
                }
                else
                {
                    _glowForm?.StartFadeOut(360);
                    _cursorForm?.StartFadeOut(320);
                    _islandForm?.StartFadeOut(360);
                }
            });
        }

        public void HideAllImmediate()
        {
            RunOnUi(() =>
            {
                _glowForm?.HideOverlay();
                _cursorForm?.HideImmediate();
                _coachForm?.ClearAll();
                _islandForm?.HideIsland();
            });
        }

        public object ShowPip(IntPtr hwnd, string? title = null, int? zoom = null, bool forceOverrideCooldown = true)
        {
            if (hwnd == IntPtr.Zero || !Win32Input.IsWindow(hwnd))
                throw new CuaException("WINDOW_NOT_FOUND", $"PiP target window {hwnd.ToInt64()} does not exist.");
            string resolvedTitle = string.IsNullOrWhiteSpace(title) ? Win32Input.GetWindowTitleFast(hwnd) : title;
            int z = zoom.HasValue ? Math.Clamp(zoom.Value, 1, 3) : 1;
            RunOnUi(() => _pipForm?.AttachAndShow(hwnd, resolvedTitle, z, forceOverrideCooldown));
            return new { ok = true, active = true, hwnd = hwnd.ToInt64(), title = resolvedTitle, zoom = z };
        }

        public object HidePip()
        {
            RunOnUi(() => _pipForm?.HideManual(applyCooldown: false));
            return new { ok = true, active = false };
        }

        public object GetPipStatus()
        {
            if (_pipForm == null)
                return new { ok = true, active = false, hwnd = 0L, zoom = 1, fps = 0 };
            return _pipForm.GetStatusSnapshot();
        }

        private static string FormatStatus(string windowTitle, string actionText)
        {
            var shortTitle = string.IsNullOrWhiteSpace(windowTitle) ? "" :
                (windowTitle.Length > 14 ? windowTitle.Substring(0, 14) + "…" : windowTitle);
            if (string.IsNullOrEmpty(shortTitle)) return actionText;
            return $"{shortTitle} · {actionText}";
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                var form = _islandForm;
                if (form != null && form.IsHandleCreated && !form.IsDisposed)
                {
                    form.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            if (_trayIcon != null)
                            {
                                _trayIcon.Visible = false;
                                _trayIcon.Dispose();
                                _trayIcon = null;
                            }
                        }
                        catch { }
                        _islandForm?.UnregisterPanicHotkey();
                        _cursorForm?.Close();
                        _pipForm?.Close();
                        _coachForm?.Close();
                        _glowForm?.Close();
                        _islandForm?.Close();
                        if (_ownsTrayMutex)
                        {
                            try { _trayMutex?.ReleaseMutex(); } catch { }
                            _ownsTrayMutex = false;
                        }
                        Application.ExitThread();
                    }));
                    try { _uiThread?.Join(800); } catch { }
                }
            }
            catch { }

            try { _trayMutex?.Dispose(); } catch { }
            try { _ready.Dispose(); } catch { }
        }

        // =========================================================================
        // 1. Aurora Rainbow Gradient Glow Border + Click Ripple Action Trace Form
        // =========================================================================
        private sealed class AuroraGlowForm : Form
        {
            private const int PAD = 14;
            private readonly System.Windows.Forms.Timer _animTimer;
            private readonly List<ActionTraceItem> _traces = new List<ActionTraceItem>();
            private IntPtr _targetHwnd = IntPtr.Zero;
            private HudState _state = HudState.Hidden;
            private long _fadeStartTick;
            private long _standbyUntilTick;
            private int _fadeDurationMs = 320;
            private float _gradAngle;

            private static readonly Color[] AuroraColors =
            {
                Color.FromArgb(0, 245, 255),    // Electric Cyan
                Color.FromArgb(59, 130, 246),   // Aurora Blue
                Color.FromArgb(168, 85, 247),   // Neon Violet
                Color.FromArgb(236, 72, 153),   // Magenta Pink
                Color.FromArgb(249, 115, 22),   // Sunset Coral
                Color.FromArgb(16, 185, 129),   // Emerald
                Color.FromArgb(0, 245, 255)     // Loop back seamlessly
            };
            private static readonly float[] AuroraPositions = { 0f, 0.18f, 0.36f, 0.54f, 0.72f, 0.88f, 1f };

            private static readonly Color[] PauseColors =
            {
                Color.FromArgb(245, 158, 11),
                Color.FromArgb(251, 191, 36),
                Color.FromArgb(249, 115, 22),
                Color.FromArgb(245, 158, 11)
            };
            private static readonly float[] PausePositions = { 0f, 0.35f, 0.7f, 1f };

            public AuroraGlowForm()
            {
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                TopMost = true;
                StartPosition = FormStartPosition.Manual;
                Bounds = new Rectangle(-32000, -32000, 1, 1);

                _animTimer = new System.Windows.Forms.Timer { Interval = 22 }; // ~45fps smooth flow
                _animTimer.Tick += (_, _) => RenderFrame();
            }

            protected override bool ShowWithoutActivation => true;

            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE;
                    return cp;
                }
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATE; return; }
                if (m.Msg == WM_NCHITTEST) { m.Result = (IntPtr)HTTRANSPARENT; return; }
                base.WndProc(ref m);
            }

            public void SetTarget(IntPtr hwnd, HudState state)
            {
                if (hwnd == IntPtr.Zero) return;
                _targetHwnd = hwnd;
                _state = state;
                _fadeStartTick = 0;
                _standbyUntilTick = 0;
                if (!Visible)
                {
                    ShowWindow(Handle, SW_SHOWNOACTIVATE);
                    SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                }
                if (!_animTimer.Enabled) _animTimer.Start();
                RenderFrame();
            }

            public void EnterStandby(IntPtr preferredHwnd, int standbyMs)
            {
                if (preferredHwnd != IntPtr.Zero && Win32Input.IsWindow(preferredHwnd))
                    _targetHwnd = preferredHwnd;
                if (_targetHwnd == IntPtr.Zero || !Win32Input.IsWindow(_targetHwnd))
                {
                    StartFadeOut(300);
                    return;
                }
                _state = HudState.Standby;
                _fadeStartTick = 0;
                _standbyUntilTick = Environment.TickCount64 + standbyMs;
                if (!Visible)
                {
                    ShowWindow(Handle, SW_SHOWNOACTIVATE);
                    SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                }
                if (!_animTimer.Enabled) _animTimer.Start();
                RenderFrame();
            }

            public void AddTrace(ActionTraceItem item)
            {
                _traces.Add(item);
                if (_traces.Count > 6) _traces.RemoveAt(0);
                if (!_animTimer.Enabled) _animTimer.Start();
                RenderFrame();
            }

            public void StartFadeOut(int durationMs)
            {
                if (_state == HudState.Hidden) return;
                _state = HudState.FadingOut;
                _fadeStartTick = Environment.TickCount64;
                _fadeDurationMs = Math.Max(120, durationMs);
                if (!_animTimer.Enabled) _animTimer.Start();
            }

            public void HideOverlay()
            {
                _state = HudState.Hidden;
                _traces.Clear();
                _fadeStartTick = 0;
                _animTimer.Stop();
                if (Visible) ShowWindow(Handle, SW_HIDE);
            }

            private void RenderFrame()
            {
                if (_state == HudState.Hidden || _targetHwnd == IntPtr.Zero || !Win32Input.IsWindow(_targetHwnd) || Win32Input.IsIconic(_targetHwnd))
                {
                    HideOverlay();
                    return;
                }

                long now = Environment.TickCount64;
                if (_state == HudState.Standby && _standbyUntilTick > 0 && now >= _standbyUntilTick)
                {
                    StartFadeOut(420);
                    return;
                }

                float masterAlpha = _state == HudState.Standby ? 0.62f : 1.0f;
                if (_state == HudState.FadingOut && _fadeStartTick > 0)
                {
                    float t = (now - _fadeStartTick) / (float)_fadeDurationMs;
                    if (t >= 1.0f)
                    {
                        HideOverlay();
                        return;
                    }
                    masterAlpha = (1.0f - t) * (1.0f - t);
                }

                if (!Win32Input.GetWindowBounds(_targetHwnd, out var wRect)) return;
                int rawW = Math.Max(40, wRect.Right - wRect.Left);
                int rawH = Math.Max(40, wRect.Bottom - wRect.Top);

                // Clamp maximized windows smoothly inside screen bounds so rainbow edges are always visible!
                var scr = Screen.FromRectangle(new Rectangle(wRect.Left, wRect.Top, rawW, rawH)).WorkingArea;
                bool isMaximizedLike = wRect.Left <= scr.Left + 2 && wRect.Right >= scr.Right - 2 && wRect.Top <= scr.Top + 2;

                int left, top, bmpW, bmpH;
                Rectangle borderRect;
                int cornerR;
                if (isMaximizedLike)
                {
                    left = scr.Left;
                    top = scr.Top;
                    bmpW = scr.Width;
                    bmpH = scr.Height;
                    borderRect = new Rectangle(4, 4, bmpW - 8, bmpH - 8);
                    cornerR = 10;
                }
                else
                {
                    left = wRect.Left - PAD;
                    top = wRect.Top - PAD;
                    bmpW = rawW + PAD * 2;
                    bmpH = rawH + PAD * 2;
                    borderRect = new Rectangle(PAD - 1, PAD - 1, rawW + 2, rawH + 2);
                    cornerR = 11;
                }

                _gradAngle = (_gradAngle + (_state == HudState.Standby ? 1.4f : 3.4f)) % 360f;
                bool isPaused = _state == HudState.Paused;

                using var bmp = new Bitmap(bmpW, bmpH, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.Clear(Color.Transparent);

                    DrawRainbowGlowRect(g, borderRect, cornerR, _gradAngle, isPaused, masterAlpha, outerSpread: isMaximizedLike ? 0 : 4);

                    // Draw active control highlights with rainbow aura + expanding click ripple + floating tag
                    _traces.RemoveAll(tr => now - tr.CreatedTick > tr.DurationMs);
                    foreach (var tr in _traces)
                    {
                        float age = (now - tr.CreatedTick) / (float)Math.Max(1, tr.DurationMs);
                        float alpha = Math.Clamp(1.0f - age * age, 0f, 1f) * masterAlpha;
                        if (alpha <= 0.02f) continue;

                        var localRect = new Rectangle(
                            tr.ScreenRect.X - left,
                            tr.ScreenRect.Y - top,
                            tr.ScreenRect.Width,
                            tr.ScreenRect.Height);

                        if (localRect.Right < 0 || localRect.Bottom < 0 || localRect.Left > bmpW || localRect.Top > bmpH)
                            continue;

                        // Soft tinted fill + rainbow stroke on target control
                        using (var fillPath = CreateRoundedPath(localRect, 6))
                        using (var fillBrush = new SolidBrush(Color.FromArgb((int)(42 * alpha), tr.AccentColor)))
                        {
                            g.FillPath(fillBrush, fillPath);
                        }
                        DrawRainbowGlowRect(g, localRect, 6, (_gradAngle + 90f) % 360f, false, alpha, outerSpread: 2);

                        // Expanding ripple ring from control center
                        int cx = localRect.Left + localRect.Width / 2;
                        int cy = localRect.Top + localRect.Height / 2;
                        float rRad = 6f + age * 28f;
                        int rAlpha = (int)(190 * (1f - age) * masterAlpha);
                        if (rAlpha > 5)
                        {
                            using var ripPen = new Pen(Color.FromArgb(rAlpha, 0, 245, 255), 2.0f);
                            g.DrawEllipse(ripPen, cx - rRad, cy - rRad, rRad * 2, rRad * 2);
                        }

                        // Compact frosted action tag near the control
                        if (!string.IsNullOrWhiteSpace(tr.Label))
                        {
                            using var font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold);
                            var ts = g.MeasureString(tr.Label, font);
                            int bw = (int)Math.Ceiling(ts.Width) + 16;
                            int bh = (int)Math.Ceiling(ts.Height) + 6;
                            int bx = Math.Clamp(localRect.Left, 8, Math.Max(8, bmpW - bw - 8));
                            int by = localRect.Top - bh - 5;
                            if (by < 8) by = Math.Min(bmpH - bh - 8, localRect.Bottom + 5);

                            var badgeRect = new Rectangle(bx, by, bw, bh);
                            using var bgPath = CreateRoundedPath(badgeRect, bh / 2);
                            using var bgBrush = new SolidBrush(Color.FromArgb((int)(225 * alpha), 12, 18, 34));
                            using var txtBrush = new SolidBrush(Color.FromArgb((int)(250 * alpha), 241, 245, 249));
                            g.FillPath(bgBrush, bgPath);
                            DrawRainbowBorderThin(g, badgeRect, bh / 2, _gradAngle, alpha, 1.3f);
                            g.DrawString(tr.Label, font, txtBrush, bx + 8, by + 3);
                        }
                    }
                }

                ApplyLayeredBitmap(Handle, bmp, left, top);
            }

            private static void DrawRainbowGlowRect(Graphics g, Rectangle rect, int radius, float angle, bool paused, float alpha, int outerSpread)
            {
                if (rect.Width < 4 || rect.Height < 4 || alpha <= 0.01f) return;

                var colors = paused ? PauseColors : AuroraColors;
                var positions = paused ? PausePositions : AuroraPositions;

                void DrawLayer(Rectangle r, int rad, float width, float layerAlpha)
                {
                    if (r.Width < 4 || r.Height < 4) return;
                    using var brush = new LinearGradientBrush(r, colors[0], colors[^1], angle, true);
                    var blend = new ColorBlend
                    {
                        Positions = positions,
                        Colors = Array.ConvertAll(colors, c => Color.FromArgb((int)Math.Clamp(layerAlpha * alpha, 0, 255), c))
                    };
                    brush.InterpolationColors = blend;
                    using var pen = new Pen(brush, width) { LineJoin = LineJoin.Round };
                    using var path = CreateRoundedPath(r, rad);
                    g.DrawPath(pen, path);
                }

                if (outerSpread > 0)
                {
                    DrawLayer(Rectangle.Inflate(rect, outerSpread, outerSpread), radius + outerSpread, 9.5f, 52f);
                    DrawLayer(Rectangle.Inflate(rect, 1, 1), radius + 1, 4.8f, 125f);
                }
                else
                {
                    DrawLayer(rect, radius, 8.0f, 65f);
                    DrawLayer(rect, radius, 4.2f, 140f);
                }
                DrawLayer(rect, radius, 2.2f, 245f);
            }

            private static void DrawRainbowBorderThin(Graphics g, Rectangle rect, int radius, float angle, float alpha, float width)
            {
                if (rect.Width < 4 || rect.Height < 4) return;
                using var brush = new LinearGradientBrush(rect, AuroraColors[0], AuroraColors[^1], angle, true);
                var blend = new ColorBlend
                {
                    Positions = AuroraPositions,
                    Colors = Array.ConvertAll(AuroraColors, c => Color.FromArgb((int)Math.Clamp(220 * alpha, 0, 255), c))
                };
                brush.InterpolationColors = blend;
                using var pen = new Pen(brush, width);
                using var path = CreateRoundedPath(rect, radius);
                g.DrawPath(pen, path);
            }
        }

        // =========================================================================
        // 2. Full 32-bit Per-Pixel Alpha Custom-Painted "Aurora Island" Pill
        //    - True anti-aliased rounded pill with animated rainbow border
        //    - Bottom-docked to never block Revit/Office/Browser top Ribbon
        //    - Non-activating interactive Pause / Resume / Stop micro-buttons
        //    - Built-in 2.5s idle watchdog + smooth 320ms fade-out on completion
        // =========================================================================
        private sealed class AuroraIslandForm : Form
        {
            private const int HOTKEY_ID_1 = 0x5743; // 'WC'
            private const int PILL_H = 36;
            private const int PAD = 8; // outer glow margin around pill

            private readonly System.Windows.Forms.Timer _animTimer;
            private HudState _state = HudState.Hidden;
            private IntPtr _targetHwnd = IntPtr.Zero;
            private string _text = "";
            private double? _progress;
            private bool _briefStopBanner;
            private float _gradAngle;
            private long _lastHeartbeatTick;
            private long _standbyUntilTick;
            private long _fadeStartTick;
            private int _fadeDurationMs = 320;

            // Interactive hit-test button rectangles (in bitmap/form local coords)
            private Rectangle _btnPrimaryRect = Rectangle.Empty; // Pause (running) or Resume (paused)
            private Rectangle _btnStopRect = Rectangle.Empty;
            private int _hoveredBtn; // 0=none, 1=primary, 2=stop
            private bool _isUltimate = true;
            private string _agentLabel = string.Empty;
            private int _queuedCount;
            private readonly Bitmap _measureBmp = new Bitmap(1, 1);
            private readonly Graphics _measureGraphics;
            private readonly Font _measureFont = new Font("Microsoft YaHei UI", 9.0f, FontStyle.Bold);

            public void SetModeAndAgent(bool isUltimate, string agentLabel, int queuedCount)
            {
                _isUltimate = isUltimate;
                _agentLabel = agentLabel ?? string.Empty;
                _queuedCount = Math.Max(0, queuedCount);
            }

            private static readonly Color[] AuroraColors =
            {
                Color.FromArgb(0, 245, 255),
                Color.FromArgb(59, 130, 246),
                Color.FromArgb(168, 85, 247),
                Color.FromArgb(236, 72, 153),
                Color.FromArgb(249, 115, 22),
                Color.FromArgb(0, 245, 255)
            };
            private static readonly float[] AuroraPos = { 0f, 0.22f, 0.44f, 0.66f, 0.84f, 1f };

            public event Action? PauseClicked;
            public event Action? ResumeClicked;
            public event Action? StopClicked;
            public event Action? PanicHotkeyPressed;
            public event Action? WatchdogExpired;

            public AuroraIslandForm()
            {
                _measureGraphics = Graphics.FromImage(_measureBmp);
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                TopMost = true;
                StartPosition = FormStartPosition.Manual;
                Bounds = new Rectangle(-32000, -32000, 1, 1);

                _animTimer = new System.Windows.Forms.Timer { Interval = 25 };
                _animTimer.Tick += (_, _) => OnTick();

                MouseMove += (_, e) =>
                {
                    int prev = _hoveredBtn;
                    if (!_btnPrimaryRect.IsEmpty && _btnPrimaryRect.Contains(e.Location)) _hoveredBtn = 1;
                    else if (!_btnStopRect.IsEmpty && _btnStopRect.Contains(e.Location)) _hoveredBtn = 2;
                    else _hoveredBtn = 0;
                    Cursor = _hoveredBtn > 0 ? Cursors.Hand : Cursors.Default;
                    if (prev != _hoveredBtn) RenderPill();
                };

                MouseLeave += (_, _) =>
                {
                    if (_hoveredBtn != 0)
                    {
                        _hoveredBtn = 0;
                        Cursor = Cursors.Default;
                        RenderPill();
                    }
                };

                MouseDown += (_, e) =>
                {
                    if (e.Button != MouseButtons.Left) return;
                    if (!_btnPrimaryRect.IsEmpty && _btnPrimaryRect.Contains(e.Location))
                    {
                        if (_state == HudState.Paused) ResumeClicked?.Invoke();
                        else if (_state == HudState.Running) PauseClicked?.Invoke();
                    }
                    else if (!_btnStopRect.IsEmpty && _btnStopRect.Contains(e.Location))
                    {
                        StopClicked?.Invoke();
                    }
                };
            }

            protected override bool ShowWithoutActivation => true;

            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE;
                    return cp;
                }
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATE; return; }
                if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_ID_1)
                {
                    PanicHotkeyPressed?.Invoke();
                    return;
                }
                base.WndProc(ref m);
            }

            public void RegisterPanicHotkey()
            {
                try
                {
                    // Ctrl + Alt + Pause (VK_PAUSE = 0x13)
                    RegisterHotKey(Handle, HOTKEY_ID_1, MOD_CONTROL | MOD_ALT, 0x13);
                }
                catch { }
            }

            public void UnregisterPanicHotkey()
            {
                try { UnregisterHotKey(Handle, HOTKEY_ID_1); } catch { }
            }

            public void UpdateRunning(IntPtr targetHwnd, string text, double? progress)
            {
                if (targetHwnd != IntPtr.Zero) _targetHwnd = targetHwnd;
                _text = string.IsNullOrWhiteSpace(text) ? "WinCUA 后台运行中" : text;
                if (progress.HasValue) _progress = Math.Clamp(progress.Value, 0.0, 1.0);
                _state = HudState.Running;
                _briefStopBanner = false;
                _fadeStartTick = 0;
                _standbyUntilTick = 0;
                _lastHeartbeatTick = Environment.TickCount64;
                if (!Visible)
                {
                    ShowWindow(Handle, SW_SHOWNOACTIVATE);
                    SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                }
                if (!_animTimer.Enabled) _animTimer.Start();
                RenderPill();
            }

            public void EnterStandby(IntPtr preferredHwnd, string text, int standbyMs)
            {
                if (preferredHwnd != IntPtr.Zero && Win32Input.IsWindow(preferredHwnd))
                    _targetHwnd = preferredHwnd;
                _text = text;
                _progress = null;
                _state = HudState.Standby;
                _briefStopBanner = false;
                _fadeStartTick = 0;
                _standbyUntilTick = Environment.TickCount64 + standbyMs;
                _lastHeartbeatTick = Environment.TickCount64;
                if (!Visible)
                {
                    ShowWindow(Handle, SW_SHOWNOACTIVATE);
                    SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                }
                if (!_animTimer.Enabled) _animTimer.Start();
                RenderPill();
            }

            public void UpdatePaused(IntPtr targetHwnd, string text)
            {
                if (targetHwnd != IntPtr.Zero) _targetHwnd = targetHwnd;
                _text = text;
                _state = HudState.Paused;
                _briefStopBanner = false;
                _fadeStartTick = 0;
                _lastHeartbeatTick = Environment.TickCount64;
                if (!Visible)
                {
                    ShowWindow(Handle, SW_SHOWNOACTIVATE);
                    SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                }
                if (!_animTimer.Enabled) _animTimer.Start();
                RenderPill();
            }

            public void ShowBriefDismiss(string text, bool isStop, int fadeMs)
            {
                _text = text;
                _briefStopBanner = isStop;
                _progress = null;
                StartFadeOut(fadeMs);
            }

            public void StartFadeOut(int durationMs)
            {
                if (_state == HudState.Hidden) return;
                _state = HudState.FadingOut;
                _fadeStartTick = Environment.TickCount64;
                _fadeDurationMs = Math.Max(120, durationMs);
                if (!_animTimer.Enabled) _animTimer.Start();
                RenderPill();
            }

            public void HideIsland()
            {
                _state = HudState.Hidden;
                _progress = null;
                _fadeStartTick = 0;
                _hoveredBtn = 0;
                _animTimer.Stop();
                if (Visible) ShowWindow(Handle, SW_HIDE);
            }

            private void OnTick()
            {
                if (_state == HudState.Hidden)
                {
                    _animTimer.Stop();
                    return;
                }

                // Smooth standby timeout: auto-fade out cleanly if no next-turn instruction arrives
                long now = Environment.TickCount64;
                if (_state == HudState.Standby && _standbyUntilTick > 0 && now >= _standbyUntilTick)
                {
                    WatchdogExpired?.Invoke();
                    StartFadeOut(420);
                    return;
                }

                // Zero-residue idle watchdog: if running without any new heartbeat for >8s, auto-fade out!
                if (_state == HudState.Running && _lastHeartbeatTick > 0 && now - _lastHeartbeatTick > 8000)
                {
                    WatchdogExpired?.Invoke();
                    StartFadeOut(320);
                    return;
                }

                RenderPill();
            }

            private void RenderPill()
            {
                if (_state == HudState.Hidden) return;

                long now = Environment.TickCount64;
                float alpha = _state == HudState.Standby ? 0.86f : 1.0f;
                if (_state == HudState.FadingOut && _fadeStartTick > 0)
                {
                    float t = (now - _fadeStartTick) / (float)_fadeDurationMs;
                    if (t >= 1.0f)
                    {
                        HideIsland();
                        return;
                    }
                    alpha = (1f - t) * (1f - t);
                }

                _gradAngle = (_gradAngle + (_state == HudState.Standby ? 1.8f : 4.0f)) % 360f;

                // Measure dynamic text width accurately using a scratch Graphics
                string prefix = _isUltimate ? "⚡ " : "";
                string agentTag = string.IsNullOrWhiteSpace(_agentLabel) ? "" : $"[{_agentLabel}] ";
                string queueTag = _queuedCount > 0 ? $" · 排队{_queuedCount}" : "";
                string combined = $"{prefix}{agentTag}{_text}{queueTag}";
                string displayText = combined.Length > 42 ? combined.Substring(0, 42) + "…" : combined;
                int textW = (int)Math.Ceiling(_measureGraphics.MeasureString(displayText, _measureFont).Width);

                bool showButtons = _state == HudState.Running || _state == HudState.Paused || _state == HudState.Standby;
                int primaryW = _state == HudState.Paused ? 56 : 26;
                int stopW = _isUltimate ? 58 : 26;
                int btnAreaW = showButtons ? (primaryW + stopW + 14) : 0;

                int pillW = Math.Clamp(34 + textW + 14 + btnAreaW + 10, 200, 640);
                int bmpW = pillW + PAD * 2;
                int bmpH = PILL_H + PAD * 2;

                var pillRect = new Rectangle(PAD, PAD, pillW, PILL_H);
                int pillRadius = PILL_H / 2;

                using var bmp = new Bitmap(bmpW, bmpH, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.Clear(Color.Transparent);

                    // Soft outer colored aura around the island
                    Color glowColor = _state == HudState.Paused
                        ? Color.FromArgb((int)(75 * alpha), 245, 158, 11)
                        : _briefStopBanner
                            ? Color.FromArgb((int)(75 * alpha), 239, 68, 68)
                            : Color.FromArgb((int)(65 * alpha), 56, 189, 248);
                    using (var auraPath = CreateRoundedPath(Rectangle.Inflate(pillRect, 2, 2), pillRadius + 2))
                    using (var auraPen = new Pen(glowColor, 6f))
                    {
                        g.DrawPath(auraPen, auraPath);
                    }

                    // Frosted dark glass body
                    using (var bodyPath = CreateRoundedPath(pillRect, pillRadius))
                    using (var bodyBrush = new LinearGradientBrush(
                        pillRect,
                        Color.FromArgb((int)(232 * alpha), 15, 23, 42),
                        Color.FromArgb((int)(240 * alpha), 10, 15, 30),
                        90f))
                    {
                        g.FillPath(bodyBrush, bodyPath);
                    }

                    // Animated rainbow border (or amber when paused)
                    using (var borderPath = CreateRoundedPath(pillRect, pillRadius))
                    {
                        if (_state == HudState.Paused)
                        {
                            using var pPen = new Pen(Color.FromArgb((int)(235 * alpha), 245, 158, 11), 1.8f);
                            g.DrawPath(pPen, borderPath);
                        }
                        else if (_briefStopBanner)
                        {
                            using var sPen = new Pen(Color.FromArgb((int)(235 * alpha), 239, 68, 68), 1.8f);
                            g.DrawPath(sPen, borderPath);
                        }
                        else
                        {
                            using var rBrush = new LinearGradientBrush(pillRect, AuroraColors[0], AuroraColors[^1], _gradAngle, true);
                            rBrush.InterpolationColors = new ColorBlend
                            {
                                Positions = AuroraPos,
                                Colors = Array.ConvertAll(AuroraColors, c => Color.FromArgb((int)(235 * alpha), c))
                            };
                            using var rPen = new Pen(rBrush, 1.8f);
                            g.DrawPath(rPen, borderPath);
                        }
                    }

                    // Optional ultra-thin rainbow progress line along inner bottom edge
                    if (_progress.HasValue && _state == HudState.Running)
                    {
                        int pMargin = 16;
                        int pFullW = pillW - pMargin * 2;
                        int pCurW = Math.Max(6, (int)(pFullW * _progress.Value));
                        var pRect = new Rectangle(pillRect.Left + pMargin, pillRect.Bottom - 4, pCurW, 2);
                        using var pBrush = new LinearGradientBrush(pillRect, Color.FromArgb((int)(230 * alpha), 0, 245, 255), Color.FromArgb((int)(230 * alpha), 236, 72, 153), 0f);
                        g.FillRectangle(pBrush, pRect);
                    }

                    // Breathing glowing status orb on left
                    int orbX = pillRect.Left + 14;
                    int orbY = pillRect.Top + (PILL_H - 10) / 2;
                    Color orbColor = _state == HudState.Paused
                        ? Color.FromArgb((int)(255 * alpha), 251, 191, 36)
                        : _briefStopBanner
                            ? Color.FromArgb((int)(255 * alpha), 248, 113, 113)
                            : Color.FromArgb((int)(255 * alpha), 0, 245, 255);
                    using (var orbGlow = new SolidBrush(Color.FromArgb((int)(80 * alpha), orbColor)))
                    {
                        g.FillEllipse(orbGlow, orbX - 3, orbY - 3, 16, 16);
                    }
                    using (var orbBrush = new SolidBrush(orbColor))
                    {
                        g.FillEllipse(orbBrush, orbX, orbY, 10, 10);
                    }

                    // Crisp anti-aliased status text
                    using (var font = new Font("Microsoft YaHei UI", 9.0f, FontStyle.Bold))
                    using (var txtBrush = new SolidBrush(Color.FromArgb((int)(248 * alpha), 241, 245, 249)))
                    {
                        g.DrawString(displayText, font, txtBrush, pillRect.Left + 31, pillRect.Top + 9);
                    }

                    // Custom vector micro-buttons (Pause/Resume + Stop)
                    if (showButtons)
                    {
                        int rightX = pillRect.Right - 8;
                        _btnStopRect = new Rectangle(rightX - stopW, pillRect.Top + 6, stopW, 24);
                        _btnPrimaryRect = new Rectangle(_btnStopRect.Left - 6 - primaryW, pillRect.Top + 6, primaryW, 24);

                        // Primary button (Pause icon or "▶ 继续")
                        Color pBg = _state == HudState.Paused
                            ? (_hoveredBtn == 1 ? Color.FromArgb((int)(245 * alpha), 16, 185, 129) : Color.FromArgb((int)(210 * alpha), 16, 185, 129))
                            : (_hoveredBtn == 1 ? Color.FromArgb((int)(230 * alpha), 71, 85, 105) : Color.FromArgb((int)(165 * alpha), 51, 65, 85));
                        using (var pPath = CreateRoundedPath(_btnPrimaryRect, 12))
                        using (var pBrush = new SolidBrush(pBg))
                        {
                            g.FillPath(pBrush, pPath);
                        }
                        if (_state == HudState.Paused)
                        {
                            using var bFont = new Font("Microsoft YaHei UI", 8.0f, FontStyle.Bold);
                            using var wBrush = new SolidBrush(Color.FromArgb((int)(250 * alpha), 255, 255, 255));
                            g.DrawString("▶ 继续", bFont, wBrush, _btnPrimaryRect.Left + 7, _btnPrimaryRect.Top + 4);
                        }
                        else
                        {
                            // Crisp vector pause bars ||
                            using var barBrush = new SolidBrush(Color.FromArgb((int)(240 * alpha), 226, 232, 240));
                            int cx = _btnPrimaryRect.Left + _btnPrimaryRect.Width / 2;
                            int cy = _btnPrimaryRect.Top + _btnPrimaryRect.Height / 2;
                            g.FillRectangle(barBrush, cx - 4, cy - 5, 3, 10);
                            g.FillRectangle(barBrush, cx + 1, cy - 5, 3, 10);
                        }

                        // Stop button (prominent red "⏹ 终止" pill in Ultimate Mode, crisp red square otherwise)
                        Color sBg = _hoveredBtn == 2
                            ? Color.FromArgb((int)(250 * alpha), 239, 68, 68)
                            : (_isUltimate ? Color.FromArgb((int)(225 * alpha), 220, 38, 38) : Color.FromArgb((int)(185 * alpha), 185, 28, 28));
                        using (var sPath = CreateRoundedPath(_btnStopRect, 12))
                        using (var sBrush = new SolidBrush(sBg))
                        {
                            g.FillPath(sBrush, sPath);
                        }
                        if (_isUltimate)
                        {
                            using var bFont = new Font("Microsoft YaHei UI", 8.2f, FontStyle.Bold);
                            using var wBrush = new SolidBrush(Color.FromArgb((int)(255 * alpha), 255, 255, 255));
                            g.DrawString("⏹ 终止", bFont, wBrush, _btnStopRect.Left + 7, _btnStopRect.Top + 4);
                        }
                        else
                        {
                            using (var sqBrush = new SolidBrush(Color.FromArgb((int)(245 * alpha), 255, 255, 255)))
                            {
                                int sx = _btnStopRect.Left + (_btnStopRect.Width - 8) / 2;
                                int sy = _btnStopRect.Top + (_btnStopRect.Height - 8) / 2;
                                g.FillRectangle(sqBrush, sx, sy, 8, 8);
                            }
                        }
                    }
                    else
                    {
                        _btnPrimaryRect = Rectangle.Empty;
                        _btnStopRect = Rectangle.Empty;
                    }
                }

                var (sxPos, syPos) = ComputeBottomDockedPosition(bmpW, bmpH);
                ApplyLayeredBitmap(Handle, bmp, sxPos, syPos);
            }

            /// <summary>
            /// Smart bottom-center docking: avoids covering top Ribbon/Menu/Tabs in Revit, CAD, Office, and Browsers.
            /// </summary>
            private (int x, int y) ComputeBottomDockedPosition(int bmpW, int bmpH)
            {
                var scr = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
                int px = scr.Left + (scr.Width - bmpW) / 2;
                int py = scr.Bottom - bmpH - 18;

                if (_targetHwnd != IntPtr.Zero && Win32Input.IsWindow(_targetHwnd) && !Win32Input.IsIconic(_targetHwnd) &&
                    Win32Input.GetWindowBounds(_targetHwnd, out var wRect))
                {
                    int w = Math.Max(1, wRect.Right - wRect.Left);
                    int h = Math.Max(1, wRect.Bottom - wRect.Top);
                    var tgtScr = Screen.FromRectangle(new Rectangle(wRect.Left, wRect.Top, w, h)).WorkingArea;
                    int centerX = wRect.Left + w / 2;
                    px = Math.Clamp(centerX - bmpW / 2, tgtScr.Left + 8, Math.Max(tgtScr.Left + 8, tgtScr.Right - bmpW - 8));

                    // Dock near bottom inner edge of target window (above status bar), or just below short windows
                    int clampedBottom = Math.Min(wRect.Bottom, tgtScr.Bottom);
                    if (h >= 160)
                    {
                        py = clampedBottom - bmpH - 18;
                    }
                    else
                    {
                        int belowY = wRect.Bottom + 6;
                        py = belowY + bmpH <= tgtScr.Bottom ? belowY : Math.Max(tgtScr.Top + 8, wRect.Top - bmpH - 6);
                    }
                    py = Math.Clamp(py, tgtScr.Top + 8, Math.Max(tgtScr.Top + 8, tgtScr.Bottom - bmpH - 8));
                }

                return (px, py);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    try { _measureGraphics.Dispose(); } catch { }
                    try { _measureBmp.Dispose(); } catch { }
                    try { _measureFont.Dispose(); } catch { }
                }
                base.Dispose(disposing);
            }
        }

        // =========================================================================
        // 3. Lightweight Synthetic Virtual Cursor Sprite (<45 KB, WDA_EXCLUDEFROMCAPTURE)
        //    - Shows non-hijacking background agent pointer + label capsule at target point
        //    - Supports negative multi-monitor coordinates & per-monitor DPI scaling
        // =========================================================================
        private sealed class VirtualCursorSpriteForm : Form
        {
            private readonly System.Windows.Forms.Timer _animTimer;
            private float _curX;
            private float _curY;
            private float _startX;
            private float _startY;
            private int _targetX;
            private int _targetY;
            private long _moveStartTick;
            private int _moveDurationMs;
            private bool _hasOrigin;
            private string _agent = "agent";
            private Color _accent = Color.FromArgb(56, 189, 248);
            private long _shownTick;
            private long _fadeStartTick;
            private int _fadeDurationMs = 360;
            private bool _active;

            private double _cursorSpeedPxPerSec = 3600.0;
            private bool _nonBlocking = true;
            private const double CursorAccelPxPerSec2 = 12000.0;

            public void SetSpeed(double pxPerSec, bool nonBlocking)
            {
                _cursorSpeedPxPerSec = Math.Clamp(pxPerSec, 0.0, 20000.0);
                _nonBlocking = nonBlocking;
            }

            public VirtualCursorSpriteForm()
            {
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                TopMost = true;
                StartPosition = FormStartPosition.Manual;
                Bounds = new Rectangle(-32000, -32000, 1, 1);
                _animTimer = new System.Windows.Forms.Timer { Interval = 16 }; // ~60 FPS trapezoidal motion
                _animTimer.Tick += (_, _) => OnTick();
            }

            protected override bool ShowWithoutActivation => true;

            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE;
                    return cp;
                }
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_NCHITTEST) { m.Result = (IntPtr)HTTRANSPARENT; return; }
                if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATE; return; }
                base.WndProc(ref m);
            }

            private int ComputeTrapezoidalDurationMs(double distance)
            {
                if (distance < 4.0 || _cursorSpeedPxPerSec <= 1.0) return 0;
                double spd = _cursorSpeedPxPerSec;
                double accelDist = (spd * spd) / CursorAccelPxPerSec2;
                double rawSec = distance <= accelDist
                    ? 2.0 * Math.Sqrt(distance / CursorAccelPxPerSec2)
                    : (2.0 * spd / CursorAccelPxPerSec2) + ((distance - accelDist) / spd);
                return Math.Clamp((int)Math.Round(rawSec * 1000.0), _nonBlocking ? 0 : 32, 320);
            }

            private static double SmoothTrapezoid(double t)
            {
                if (t <= 0) return 0;
                if (t >= 1) return 1;
                // Smooth cubic-quintic ease-in-out approximating physical acceleration/deceleration
                return t < 0.5
                    ? 4.0 * t * t * t
                    : 1.0 - Math.Pow(-2.0 * t + 2.0, 3.0) / 2.0;
            }

            public void ShowAt(int screenX, int screenY, string agentLabel, Color accent)
            {
                long now = Environment.TickCount64;
                if (_hasOrigin && _active)
                {
                    _startX = _curX;
                    _startY = _curY;
                }
                else
                {
                    _startX = screenX;
                    _startY = screenY;
                    _curX = screenX;
                    _curY = screenY;
                    _hasOrigin = true;
                }

                _targetX = screenX;
                _targetY = screenY;
                double dx = _targetX - _startX;
                double dy = _targetY - _startY;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                _moveDurationMs = ComputeTrapezoidalDurationMs(dist);
                _moveStartTick = now;

                _agent = string.IsNullOrWhiteSpace(agentLabel) ? "agent" : (agentLabel.Length > 14 ? agentLabel.Substring(0, 14) : agentLabel);
                _accent = accent;
                _shownTick = now;
                _fadeStartTick = 0;
                _active = true;
                if (!Visible)
                {
                    ShowWindow(Handle, SW_SHOWNOACTIVATE);
                    SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                }
                if (!_animTimer.Enabled) _animTimer.Start();
                RenderSprite(1.0f, 0.0f);
            }

            public void StartFadeOut(int durationMs)
            {
                if (!_active) return;
                _fadeStartTick = Environment.TickCount64;
                _fadeDurationMs = Math.Max(120, durationMs);
            }

            public void HideImmediate()
            {
                _active = false;
                _hasOrigin = false;
                _fadeStartTick = 0;
                _animTimer.Stop();
                if (Visible) ShowWindow(Handle, SW_HIDE);
            }

            private void OnTick()
            {
                if (!_active) { _animTimer.Stop(); return; }
                long now = Environment.TickCount64;
                bool moving = false;
                if (_moveDurationMs > 0)
                {
                    double rawT = (now - _moveStartTick) / (double)_moveDurationMs;
                    if (rawT < 1.0)
                    {
                        double frac = SmoothTrapezoid(rawT);
                        _curX = (float)(_startX + (_targetX - _startX) * frac);
                        _curY = (float)(_startY + (_targetY - _startY) * frac);
                        moving = true;
                    }
                    else
                    {
                        _curX = _targetX;
                        _curY = _targetY;
                        _moveDurationMs = 0;
                    }
                }

                // Pulse ripple for 260ms after arriving at target
                float pulse = 0f;
                long sinceArrive = now - (_moveStartTick + _moveDurationMs);
                if (!moving && sinceArrive >= 0 && sinceArrive <= 260)
                {
                    pulse = sinceArrive / 260f;
                }

                if (_fadeStartTick == 0 && now - _shownTick > 1650)
                {
                    _fadeStartTick = now;
                    _fadeDurationMs = 360;
                }
                if (_fadeStartTick > 0)
                {
                    float t = (now - _fadeStartTick) / (float)_fadeDurationMs;
                    if (t >= 1.0f) { HideImmediate(); return; }
                    RenderSprite((1f - t) * (1f - t), 0f);
                }
                else if (moving || pulse > 0f)
                {
                    RenderSprite(1.0f, pulse);
                }
            }

            private void RenderSprite(float alpha, float pulse)
            {
                int ix = (int)Math.Round(_curX);
                int iy = (int)Math.Round(_curY);
                float scale = GetDpiScaleForPoint(ix, iy);
                int w = Math.Clamp((int)Math.Round(184 * scale), 144, 380);
                int h = Math.Clamp((int)Math.Round(64 * scale), 48, 130);
                int tipOff = (int)Math.Round(14 * scale);

                using var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.Clear(Color.Transparent);

                    // Subtle causal arrival pulse ring centered on cursor tip
                    if (pulse > 0.01f && pulse < 0.99f)
                    {
                        float rPulse = (4f + 10f * pulse) * scale;
                        int pAlpha = (int)((1f - pulse) * 190 * alpha);
                        using var pPen = new Pen(Color.FromArgb(Math.Clamp(pAlpha, 0, 255), _accent), Math.Max(1.4f, 1.8f * scale));
                        g.DrawEllipse(pPen, tipOff - rPulse, tipOff - rPulse, rPulse * 2f, rPulse * 2f);
                    }

                    // Crisp synthetic pointer polygon anchored at (tipOff, tipOff)
                    var pts = new[]
                    {
                        new PointF(tipOff, tipOff),
                        new PointF(tipOff, tipOff + 20f * scale),
                        new PointF(tipOff + 5.5f * scale, tipOff + 15.5f * scale),
                        new PointF(tipOff + 10f * scale, tipOff + 23f * scale),
                        new PointF(tipOff + 13f * scale, tipOff + 21.5f * scale),
                        new PointF(tipOff + 8.5f * scale, tipOff + 14f * scale),
                        new PointF(tipOff + 15.5f * scale, tipOff + 14f * scale)
                    };
                    using (var fill = new SolidBrush(Color.FromArgb((int)(240 * alpha), _accent)))
                    using (var border = new Pen(Color.FromArgb((int)(250 * alpha), 10, 15, 30), Math.Max(1.4f, 1.5f * scale)))
                    {
                        g.FillPolygon(fill, pts);
                        g.DrawPolygon(border, pts);
                    }

                    // Compact agent label capsule to the right of pointer
                    using var font = new Font("Microsoft YaHei UI", 8.0f * scale, FontStyle.Bold, GraphicsUnit.Point);
                    var sz = g.MeasureString(_agent, font);
                    int pillX = (int)Math.Round(tipOff + 18 * scale);
                    int pillY = (int)Math.Round(tipOff + 10 * scale);
                    int pillW = Math.Min(w - pillX - 2, (int)Math.Ceiling(sz.Width) + (int)Math.Round(12 * scale));
                    int pillH = Math.Min(h - pillY - 2, (int)Math.Ceiling(sz.Height) + (int)Math.Round(4 * scale));
                    if (pillW > 16 && pillH > 12)
                    {
                        var r = new Rectangle(pillX, pillY, pillW, pillH);
                        using var pPath = CreateRoundedPath(r, pillH / 2);
                        using var bg = new SolidBrush(Color.FromArgb((int)(228 * alpha), 15, 23, 42));
                        using var pen = new Pen(Color.FromArgb((int)(235 * alpha), _accent), Math.Max(1.1f, 1.2f * scale));
                        using var txt = new SolidBrush(Color.FromArgb((int)(250 * alpha), 241, 245, 249));
                        g.FillPath(bg, pPath);
                        g.DrawPath(pen, pPath);
                        g.DrawString(_agent, font, txt, pillX + 6 * scale, pillY + 2 * scale);
                    }
                }

                ApplyLayeredBitmap(Handle, bmp, ix - tipOff, iy - tipOff);
            }
        }

        // =========================================================================
        // 4) Native WGC 12 FPS Non-Activating Floating PiP Mirror Window
        //    - Mirrors live background / Ghost-mode invisible window directly from GPU RAM (zero disk)
        //    - TopMost + WS_EX_NOACTIVATE (never steals focus) + WDA_EXCLUDEFROMCAPTURE
        //    - Draggable, double-click toggles 1x/2x/3x zoom, close button has 5s cooldown, auto-hide 60s idle
        // =========================================================================
        private sealed class PiPMirrorForm : Form
        {
            private readonly Func<Func<IntPtr, GpuFrame?>?> _frameProviderGetter;
            private readonly System.Windows.Forms.Timer _refreshTimer;
            private IntPtr _targetHwnd;
            private string _title = string.Empty;
            private int _zoom = 1;
            private long _cooldownUntilTick;
            private long _lastFrameTick;
            private int _framesRendered;
            private Bitmap? _latestBmp;
            private bool _dragging;
            private Point _dragStartScreen;
            private Point _dragStartLoc;
            private Rectangle _closeRect;
            private bool _hovering;

            public PiPMirrorForm(Func<Func<IntPtr, GpuFrame?>?> frameProviderGetter)
            {
                _frameProviderGetter = frameProviderGetter;
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                TopMost = true;
                DoubleBuffered = true;
                StartPosition = FormStartPosition.Manual;
                BackColor = Color.FromArgb(12, 18, 32);
                Size = new Size(320, 200);
                var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
                Location = new Point(wa.Right - 340, wa.Top + 20);

                _refreshTimer = new System.Windows.Forms.Timer { Interval = 83 }; // ~12 FPS
                _refreshTimer.Tick += (_, _) => OnRefreshTick();
            }

            protected override bool ShowWithoutActivation => true;

            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE;
                    return cp;
                }
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATE; return; }
                base.WndProc(ref m);
            }

            public void AttachAndShow(IntPtr hwnd, string title, int zoom, bool forceOverrideCooldown)
            {
                long now = Environment.TickCount64;
                if (!forceOverrideCooldown && now < _cooldownUntilTick) return;

                _targetHwnd = hwnd;
                _title = string.IsNullOrWhiteSpace(title) ? $"HWND {hwnd.ToInt64()}" : title;
                _zoom = Math.Clamp(zoom, 1, 3);
                _lastFrameTick = now;
                ApplyZoomBounds(keepAnchorRight: true);

                if (!Visible)
                {
                    ShowWindow(Handle, SW_SHOWNOACTIVATE);
                    SetWindowPos(Handle, HWND_TOPMOST, Left, Top, Width, Height, SWP_NOACTIVATE);
                }
                if (!_refreshTimer.Enabled) _refreshTimer.Start();
                OnRefreshTick();
            }

            public void HideManual(bool applyCooldown)
            {
                _refreshTimer.Stop();
                if (applyCooldown) _cooldownUntilTick = Environment.TickCount64 + 5000;
                _targetHwnd = IntPtr.Zero;
                if (Visible) ShowWindow(Handle, SW_HIDE);
            }

            public object GetStatusSnapshot()
            {
                return new
                {
                    ok = true,
                    active = Visible && _targetHwnd != IntPtr.Zero,
                    hwnd = _targetHwnd.ToInt64(),
                    title = _title,
                    zoom = _zoom,
                    width = Width,
                    height = Height,
                    framesRendered = _framesRendered,
                    cooldownRemainingMs = Math.Max(0, _cooldownUntilTick - Environment.TickCount64)
                };
            }

            private void ApplyZoomBounds(bool keepAnchorRight)
            {
                int baseW = _zoom switch { 2 => 520, 3 => 760, _ => 320 };
                double aspect = 10.0 / 16.0;
                if (_latestBmp != null && _latestBmp.Width > 0 && _latestBmp.Height > 0)
                    aspect = Math.Clamp((double)_latestBmp.Height / _latestBmp.Width, 0.42, 1.35);
                int targetH = Math.Clamp((int)Math.Round(baseW * aspect) + 26, 156, 680);
                int oldRight = Right;
                Size = new Size(baseW, targetH);
                if (keepAnchorRight)
                {
                    var wa = Screen.FromPoint(Location).WorkingArea;
                    int nx = Math.Clamp(oldRight - baseW, wa.Left + 8, wa.Right - baseW - 8);
                    int ny = Math.Clamp(Top, wa.Top + 8, wa.Bottom - targetH - 8);
                    Location = new Point(nx, ny);
                }
            }

            private void OnRefreshTick()
            {
                if (_targetHwnd == IntPtr.Zero || !Win32Input.IsWindow(_targetHwnd))
                {
                    HideManual(applyCooldown: false);
                    return;
                }
                long now = Environment.TickCount64;
                if (now - _lastFrameTick > 60_000)
                {
                    HideManual(applyCooldown: false);
                    return;
                }

                var provider = _frameProviderGetter();
                if (provider == null) return;
                try
                {
                    var frame = provider(_targetHwnd);
                    if (frame != null && frame.Width > 0 && frame.Height > 0 && frame.Bgra.Length >= frame.Width * frame.Height * 4)
                    {
                        var bmp = new Bitmap(frame.Width, frame.Height, PixelFormat.Format32bppArgb);
                        var bd = bmp.LockBits(new Rectangle(0, 0, frame.Width, frame.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                        try
                        {
                            int rowBytes = frame.Width * 4;
                            if (bd.Stride == rowBytes)
                                Marshal.Copy(frame.Bgra, 0, bd.Scan0, rowBytes * frame.Height);
                            else
                            {
                                for (int y = 0; y < frame.Height; y++)
                                    Marshal.Copy(frame.Bgra, y * rowBytes, IntPtr.Add(bd.Scan0, y * bd.Stride), rowBytes);
                            }
                        }
                        finally { bmp.UnlockBits(bd); }

                        var prev = _latestBmp;
                        _latestBmp = bmp;
                        prev?.Dispose();
                        _framesRendered++;
                        _lastFrameTick = now;
                        if (_framesRendered == 1) ApplyZoomBounds(keepAnchorRight: true);
                        Invalidate();
                    }
                }
                catch { }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.Clear(Color.FromArgb(10, 16, 28));

                // Top header strip (26px)
                const int barH = 26;
                using (var barBg = new SolidBrush(Color.FromArgb(15, 23, 42)))
                    g.FillRectangle(barBg, 0, 0, Width, barH);
                using (var dot = new SolidBrush(Color.FromArgb(16, 185, 129)))
                    g.FillEllipse(dot, 10, 9, 8, 8);
                using (var font = new Font("Microsoft YaHei UI", 8.0f, FontStyle.Bold))
                using (var txtBrush = new SolidBrush(Color.FromArgb(226, 232, 240)))
                {
                    string header = $"PiP {_zoom}× · {_title}";
                    if (header.Length > 34) header = header.Substring(0, 34) + "…";
                    g.DrawString(header, font, txtBrush, 24, 5);
                }

                // Close button (top-right)
                _closeRect = new Rectangle(Width - 24, 4, 18, 18);
                using (var cBg = new SolidBrush(_hovering ? Color.FromArgb(185, 28, 28) : Color.FromArgb(51, 65, 85)))
                    g.FillEllipse(cBg, _closeRect);
                using (var xPen = new Pen(Color.White, 1.5f))
                {
                    g.DrawLine(xPen, _closeRect.X + 5, _closeRect.Y + 5, _closeRect.Right - 5, _closeRect.Bottom - 5);
                    g.DrawLine(xPen, _closeRect.Right - 5, _closeRect.Y + 5, _closeRect.X + 5, _closeRect.Bottom - 5);
                }

                // Live GPU frame preview
                var body = new Rectangle(1, barH, Math.Max(1, Width - 2), Math.Max(1, Height - barH - 1));
                if (_latestBmp != null)
                {
                    g.DrawImage(_latestBmp, body);
                }
                else
                {
                    using var waitFont = new Font("Microsoft YaHei UI", 9.0f);
                    using var muted = new SolidBrush(Color.FromArgb(148, 163, 184));
                    g.DrawString("WGC GPU 采集中…", waitFont, muted, 16, barH + 16);
                }

                // Crisp emerald-cyan 1px border
                using var border = new Pen(Color.FromArgb(16, 185, 129), 1.5f);
                g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
            }

            protected override void OnMouseEnter(EventArgs e) { _hovering = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { _hovering = false; Invalidate(); base.OnMouseLeave(e); }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left)
                {
                    if (_closeRect.Contains(e.Location))
                    {
                        HideManual(applyCooldown: true);
                        return;
                    }
                    _dragging = true;
                    _dragStartScreen = Cursor.Position;
                    _dragStartLoc = Location;
                }
                base.OnMouseDown(e);
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                if (_dragging)
                {
                    var cur = Cursor.Position;
                    Location = new Point(_dragStartLoc.X + (cur.X - _dragStartScreen.X), _dragStartLoc.Y + (cur.Y - _dragStartScreen.Y));
                }
                base.OnMouseMove(e);
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                _dragging = false;
                base.OnMouseUp(e);
            }

            protected override void OnMouseDoubleClick(MouseEventArgs e)
            {
                if (!_closeRect.Contains(e.Location))
                {
                    _zoom = _zoom >= 3 ? 1 : _zoom + 1;
                    ApplyZoomBounds(keepAnchorRight: true);
                    Invalidate();
                }
                base.OnMouseDoubleClick(e);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _refreshTimer.Stop();
                    _refreshTimer.Dispose();
                    _latestBmp?.Dispose();
                }
                base.Dispose(disposing);
            }
        }

        // =========================================================================
        // 5. WinCUA v6.0 Semantic-Locked On-Screen Visual Coaching Overlay
        //    - Click-through (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE) + WDA_EXCLUDEFROMCAPTURE
        //    - Supports circle / box / arrow / spotlight + numbered step badge + custom colors
        //    - Tracks target HWND moves/resizes at 30Hz so circles never drift!
        // =========================================================================
        private sealed class CoachOverlayForm : Form
        {
            private readonly List<CoachAnnotationItem> _items = new();
            private readonly System.Windows.Forms.Timer _timer;
            private volatile int _activeCount;

            public bool HasActiveAnnotations => _activeCount > 0;
            public int ActiveCount => _activeCount;

            public CoachOverlayForm()
            {
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                TopMost = true;
                StartPosition = FormStartPosition.Manual;
                Bounds = new Rectangle(-32000, -32000, 1, 1);
                _timer = new System.Windows.Forms.Timer { Interval = 33 }; // ~30 FPS pulse & window tracking
                _timer.Tick += (_, _) => RenderFrame();
            }

            protected override bool ShowWithoutActivation => true;

            protected override CreateParams CreateParams
            {
                get
                {
                    var cp = base.CreateParams;
                    cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE;
                    return cp;
                }
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_NCHITTEST) { m.Result = (IntPtr)HTTRANSPARENT; return; }
                if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATE; return; }
                base.WndProc(ref m);
            }

            public void SetAnnotations(List<CoachAnnotationItem> incoming, bool clearExisting)
            {
                if (clearExisting) _items.Clear();
                long now = Environment.TickCount64;
                foreach (var it in incoming)
                {
                    if (it.CreatedTick <= 0) it.CreatedTick = now;
                    if (!string.IsNullOrWhiteSpace(it.Id))
                        _items.RemoveAll(x => string.Equals(x.Id, it.Id, StringComparison.OrdinalIgnoreCase));
                    _items.Add(it);
                }
                _activeCount = _items.Count;
                if (_items.Count == 0)
                {
                    ClearAll();
                    return;
                }
                if (!Visible)
                {
                    ShowWindow(Handle, SW_SHOWNOACTIVATE);
                    SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                }
                if (!_timer.Enabled) _timer.Start();
                RenderFrame();
            }

            public void ClearAll()
            {
                _items.Clear();
                _activeCount = 0;
                _timer.Stop();
                if (Visible) ShowWindow(Handle, SW_HIDE);
            }

            private void RenderFrame()
            {
                long now = Environment.TickCount64;
                _items.RemoveAll(x => x.TtlMs > 0 && (now - x.CreatedTick) > x.TtlMs);
                _activeCount = _items.Count;
                if (_items.Count == 0)
                {
                    ClearAll();
                    return;
                }

                // Resolve all items to screen rectangles & compute tight union canvas
                var resolved = new List<(CoachAnnotationItem item, Rectangle sr)>(_items.Count);
                bool hasSpotlight = false;
                IntPtr spotlightHwnd = IntPtr.Zero;
                Rectangle union = Rectangle.Empty;
                foreach (var it in _items)
                {
                    Rectangle sr;
                    if (it.Hwnd != IntPtr.Zero)
                    {
                        if (!Win32Input.IsWindow(it.Hwnd) || Win32Input.IsIconic(it.Hwnd) || !Win32Input.GetWindowBounds(it.Hwnd, out var wr))
                            continue; // Target window closed or minimized — never render at (0,0) screen coords!
                        sr = new Rectangle(wr.Left + it.Rect.X, wr.Top + it.Rect.Y, Math.Max(16, it.Rect.Width), Math.Max(16, it.Rect.Height));
                    }
                    else
                    {
                        sr = new Rectangle(it.Rect.X, it.Rect.Y, Math.Max(16, it.Rect.Width), Math.Max(16, it.Rect.Height));
                    }
                    if (string.Equals(it.Shape, "spotlight", StringComparison.OrdinalIgnoreCase))
                    {
                        hasSpotlight = true;
                        if (spotlightHwnd == IntPtr.Zero && it.Hwnd != IntPtr.Zero) spotlightHwnd = it.Hwnd;
                    }
                    resolved.Add((it, sr));
                    union = union.IsEmpty ? sr : Rectangle.Union(union, sr);
                }

                if (resolved.Count == 0)
                {
                    if (Visible) ShowWindow(Handle, SW_HIDE);
                    return;
                }

                Rectangle canvas;
                if (hasSpotlight)
                {
                    var spotHwnd = spotlightHwnd != IntPtr.Zero ? spotlightHwnd : resolved[0].item.Hwnd;
                    if (spotHwnd != IntPtr.Zero && Win32Input.IsWindow(spotHwnd) && Win32Input.GetWindowBounds(spotHwnd, out var wr) && (wr.Right - wr.Left) > 40 && (wr.Bottom - wr.Top) > 40)
                        canvas = new Rectangle(wr.Left, wr.Top, wr.Right - wr.Left, wr.Bottom - wr.Top);
                    else
                        canvas = Screen.FromPoint(new Point(union.Left, union.Top)).Bounds;
                }
                else
                {
                    canvas = Rectangle.Inflate(union, 180, 110);
                    var vs = SystemInformation.VirtualScreen;
                    canvas = Rectangle.Intersect(canvas, vs);
                }
                if (canvas.Width < 32 || canvas.Height < 32)
                {
                    if (Visible) ShowWindow(Handle, SW_HIDE);
                    return;
                }

                using var bmp = new Bitmap(canvas.Width, canvas.Height, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.Clear(Color.Transparent);

                    float pulse = (float)(0.5 + 0.5 * Math.Sin((now % 1400) / 1400.0 * Math.PI * 2.0));

                    if (hasSpotlight)
                    {
                        using var maskPath = new GraphicsPath();
                        maskPath.AddRectangle(new Rectangle(0, 0, canvas.Width, canvas.Height));
                        foreach (var (it, sr) in resolved)
                        {
                            var local = new Rectangle(sr.X - canvas.X - 8, sr.Y - canvas.Y - 8, sr.Width + 16, sr.Height + 16);
                            using var hole = CreateRoundedPath(local, 12);
                            maskPath.AddPath(hole, false);
                        }
                        using var dimBrush = new SolidBrush(Color.FromArgb(128, 6, 10, 22));
                        g.FillPath(dimBrush, maskPath);
                    }

                    using var labelFont = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
                    using var badgeFont = new Font("Segoe UI", 9.5f, FontStyle.Bold);

                    foreach (var (it, sr) in resolved)
                    {
                        var lr = new Rectangle(sr.X - canvas.X, sr.Y - canvas.Y, sr.Width, sr.Height);
                        string shape = (it.Shape ?? "circle").Trim().ToLowerInvariant();
                        Color accent = it.AccentColor;
                        int glowAlpha = (int)(120 + 115 * pulse);

                        if (shape == "circle")
                        {
                            int pad = 8 + (int)(4 * pulse);
                            var er = Rectangle.Inflate(lr, pad, pad);
                            using var haloPen = new Pen(Color.FromArgb(70, accent), 8f);
                            using var mainPen = new Pen(Color.FromArgb(glowAlpha, accent), 3.2f);
                            g.DrawEllipse(haloPen, er);
                            g.DrawEllipse(mainPen, er);
                        }
                        else if (shape == "arrow")
                        {
                            var boxR = Rectangle.Inflate(lr, 4, 4);
                            using var boxPen = new Pen(Color.FromArgb(glowAlpha, accent), 2.6f);
                            using var rPath = CreateRoundedPath(boxR, 8);
                            g.DrawPath(boxPen, rPath);

                            // Draw pointer arrow from top-left toward control center
                            int ax1 = Math.Max(14, boxR.Left - 52);
                            int ay1 = Math.Max(14, boxR.Top - 38);
                            int ax2 = boxR.Left + 6;
                            int ay2 = boxR.Top + 6;
                            using var arrPen = new Pen(Color.FromArgb(245, accent), 4f) { StartCap = LineCap.Round, EndCap = LineCap.ArrowAnchor };
                            g.DrawLine(arrPen, ax1, ay1, ax2, ay2);
                        }
                        else
                        {
                            // "box" or "spotlight"
                            int pad = 6 + (int)(3 * pulse);
                            var br = Rectangle.Inflate(lr, pad, pad);
                            using var haloPen = new Pen(Color.FromArgb(75, accent), 7f);
                            using var mainPen = new Pen(Color.FromArgb(glowAlpha, accent), 3f);
                            using var rPath = CreateRoundedPath(br, 10);
                            g.DrawPath(haloPen, rPath);
                            g.DrawPath(mainPen, rPath);
                        }

                        // Step badge
                        if (!string.IsNullOrWhiteSpace(it.StepBadge))
                        {
                            var bRect = new Rectangle(Math.Max(2, lr.Left - 14), Math.Max(2, lr.Top - 14), 24, 24);
                            using var bBrush = new SolidBrush(accent);
                            g.FillEllipse(bBrush, bRect);
                            var bsz = g.MeasureString(it.StepBadge, badgeFont);
                            g.DrawString(it.StepBadge, badgeFont, Brushes.White, bRect.X + (24 - bsz.Width) / 2f, bRect.Y + (24 - bsz.Height) / 2f);
                        }

                        // Teaching callout bubble with customizable bgColor & textColor
                        if (!string.IsNullOrWhiteSpace(it.Label))
                        {
                            var sz = g.MeasureString(it.Label, labelFont);
                            int pw = (int)Math.Ceiling(sz.Width) + 20;
                            int ph = (int)Math.Ceiling(sz.Height) + 12;
                            int bx = Math.Clamp(lr.Left, 6, Math.Max(6, canvas.Width - pw - 6));
                            int by = lr.Top - ph - 14;
                            if (by < 6) by = Math.Min(canvas.Height - ph - 6, lr.Bottom + 14);

                            var pill = new Rectangle(bx, by, pw, ph);
                            using var pillPath = CreateRoundedPath(pill, 10);
                            using var pillBg = new SolidBrush(Color.FromArgb(238, it.BgColor));
                            using var pillBorder = new Pen(Color.FromArgb(220, accent), 1.8f);
                            using var txtBrush = new SolidBrush(it.TextColor);
                            g.FillPath(pillBg, pillPath);
                            g.DrawPath(pillBorder, pillPath);
                            g.DrawString(it.Label, labelFont, txtBrush, bx + 10, by + 6);
                        }
                    }
                }

                ApplyLayeredBitmap(Handle, bmp, canvas.X, canvas.Y);
            }
        }

        private static void ExcludeFromCapture(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try { SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE); } catch { }
        }

        private static float GetDpiScaleForPoint(int x, int y)
        {
            try
            {
                var hMon = MonitorFromPoint(new POINT { x = x, y = y }, MONITOR_DEFAULTTONEAREST);
                if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX >= 96)
                {
                    return Math.Clamp(dpiX / 96.0f, 1.0f, 2.5f);
                }
            }
            catch { }
            return 1.0f;
        }

        private static GraphicsPath CreateRoundedPath(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            int d = Math.Max(2, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static void ApplyLayeredBitmap(IntPtr hwnd, Bitmap bmp, int screenX, int screenY)
        {
            var screenDc = GetDC(IntPtr.Zero);
            var memDc = CreateCompatibleDC(screenDc);
            var hBitmap = IntPtr.Zero;
            var oldBitmap = IntPtr.Zero;
            try
            {
                hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
                oldBitmap = SelectObject(memDc, hBitmap);
                var size = new SIZE { cx = bmp.Width, cy = bmp.Height };
                var ptSrc = new POINT { x = 0, y = 0 };
                var ptDst = new POINT { x = screenX, y = screenY };
                var blend = new BLENDFUNCTION
                {
                    BlendOp = AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = AC_SRC_ALPHA
                };
                UpdateLayeredWindow(hwnd, screenDc, ref ptDst, ref size, memDc, ref ptSrc, 0, ref blend, ULW_ALPHA);
            }
            finally
            {
                if (oldBitmap != IntPtr.Zero) SelectObject(memDc, oldBitmap);
                if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_TOPMOST = 0x00000008;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WM_MOUSEACTIVATE = 0x0021;
        private const int MA_NOACTIVATE = 3;
        private const int WM_NCHITTEST = 0x0084;
        private const int HTTRANSPARENT = -1;
        private const int WM_HOTKEY = 0x0312;
        private const uint MOD_ALT = 0x0001;
        private const uint MOD_CONTROL = 0x0002;
        private const int SW_HIDE = 0;
        private const int SW_SHOWNOACTIVATE = 4;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const byte AC_SRC_OVER = 0x00;
        private const byte AC_SRC_ALPHA = 0x01;
        private const uint ULW_ALPHA = 0x02;
        private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const int MDT_EFFECTIVE_DPI = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int x; public int y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE { public int cx; public int cy; }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, uint dwFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
    }
}

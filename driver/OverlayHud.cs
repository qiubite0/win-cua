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
        Paused,
        Done,
        Stopped
    }

    public sealed class ActionTraceItem
    {
        public Rectangle ScreenRect { get; set; }
        public string Label { get; set; } = string.Empty;
        public long CreatedTick { get; set; }
        public int DurationMs { get; set; } = 800;
        public Color AccentColor { get; set; } = Color.FromArgb(56, 189, 248);
    }

    /// <summary>
    /// Native click-through glowing border, control action trace highlight, and non-activating floating status pill.
    /// Runs on its own dedicated STA UI thread so it never interferes with the MTA UIA worker thread.
    /// </summary>
    public sealed class OverlayHud : IDisposable
    {
        private readonly object _sync = new object();
        private readonly ManualResetEventSlim _ready = new ManualResetEventSlim(false);
        private Thread? _uiThread;
        private GlowOverlayForm? _glowForm;
        private StatusPillForm? _pillForm;
        private volatile bool _disposed;
        private volatile bool _enabled = true;

        public event Action? UserPauseRequested;
        public event Action? UserResumeRequested;
        public event Action? UserStopRequested;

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
                if (!value) HideAll();
            }
        }

        private void StartUiThread()
        {
            _uiThread = new Thread(() =>
            {
                try
                {
                    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                }
                catch { }

                try
                {
                    _glowForm = new GlowOverlayForm();
                    _pillForm = new StatusPillForm();
                    _pillForm.PauseClicked += () => UserPauseRequested?.Invoke();
                    _pillForm.ResumeClicked += () => UserResumeRequested?.Invoke();
                    _pillForm.StopClicked += () => UserStopRequested?.Invoke();

                    // Force handle creation hidden off-screen
                    var _ = _glowForm.Handle;
                    var __ = _pillForm.Handle;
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
                Name = "WinCuaOverlayHud"
            };
            _uiThread.SetApartmentState(ApartmentState.STA);
            _uiThread.Start();
            _ready.Wait(1500);
        }

        private void RunOnUi(Action action)
        {
            if (_disposed) return;
            var form = _pillForm;
            if (form == null || form.IsDisposed || !form.IsHandleCreated) return;
            try
            {
                form.BeginInvoke(action);
            }
            catch { }
        }

        public void ShowRunning(IntPtr targetHwnd, string windowTitle, string actionText)
        {
            if (!_enabled) return;
            RunOnUi(() =>
            {
                _glowForm?.SetTarget(targetHwnd, HudState.Running);
                _pillForm?.SetState(HudState.Running, targetHwnd, FormatTitle(windowTitle, actionText));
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
                    DurationMs = 850,
                    AccentColor = accent ?? Color.FromArgb(56, 189, 248)
                });
                _pillForm?.SetState(HudState.Running, targetHwnd, $"WinCUA · {label}");
            });
        }

        public void ShowPaused(IntPtr targetHwnd, string message, double? autoResumeRemainingSec)
        {
            if (!_enabled) return;
            var text = autoResumeRemainingSec.HasValue
                ? $"✋ {message} ({autoResumeRemainingSec.Value:0.0}s 后自动继续)"
                : $"⏸ {message}";
            RunOnUi(() =>
            {
                _glowForm?.SetTarget(targetHwnd, HudState.Paused);
                _pillForm?.SetState(HudState.Paused, targetHwnd, text);
            });
        }

        public void ShowFinished(IntPtr targetHwnd, bool success, string message, int lingerMs = 1400)
        {
            if (!_enabled) return;
            var state = success ? HudState.Done : HudState.Stopped;
            RunOnUi(() =>
            {
                _glowForm?.FadeOutAfter(lingerMs);
                _pillForm?.SetState(state, targetHwnd, message, autoHideMs: lingerMs);
            });
        }

        public void HideAll()
        {
            RunOnUi(() =>
            {
                _glowForm?.HideOverlay();
                _pillForm?.HidePill();
            });
        }

        private static string FormatTitle(string windowTitle, string actionText)
        {
            var shortTitle = string.IsNullOrWhiteSpace(windowTitle) ? "" :
                (windowTitle.Length > 18 ? windowTitle.Substring(0, 18) + "…" : windowTitle);
            if (string.IsNullOrEmpty(shortTitle)) return $"WinCUA · {actionText}";
            return $"WinCUA [{shortTitle}] · {actionText}";
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                var form = _pillForm;
                if (form != null && form.IsHandleCreated && !form.IsDisposed)
                {
                    form.BeginInvoke(new Action(() =>
                    {
                        _glowForm?.Close();
                        _pillForm?.Close();
                        Application.ExitThread();
                    }));
                }
            }
            catch { }
        }

        // --- Layered 32-bit Per-Pixel Alpha Click-Through Glow & Action Trace Overlay ---
        private sealed class GlowOverlayForm : Form
        {
            private const int PAD = 14;
            private readonly System.Windows.Forms.Timer _animTimer;
            private readonly List<ActionTraceItem> _traces = new List<ActionTraceItem>();
            private IntPtr _targetHwnd = IntPtr.Zero;
            private HudState _state = HudState.Hidden;
            private long _fadeStartTick;
            private int _fadeDurationMs;
            private float _pulsePhase;

            public GlowOverlayForm()
            {
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                TopMost = true;
                StartPosition = FormStartPosition.Manual;
                Bounds = new Rectangle(-32000, -32000, 1, 1);

                _animTimer = new System.Windows.Forms.Timer { Interval = 33 };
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
                if (!Visible)
                {
                    ShowWindow(Handle, SW_SHOWNOACTIVATE);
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

            public void FadeOutAfter(int ms)
            {
                if (_state == HudState.Hidden) return;
                _fadeStartTick = Environment.TickCount64 + Math.Max(200, ms - 350);
                _fadeDurationMs = 350;
            }

            public void HideOverlay()
            {
                _state = HudState.Hidden;
                _traces.Clear();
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
                float masterAlpha = 1.0f;
                if (_fadeStartTick > 0 && now >= _fadeStartTick)
                {
                    float t = (now - _fadeStartTick) / (float)Math.Max(1, _fadeDurationMs);
                    if (t >= 1.0f)
                    {
                        HideOverlay();
                        return;
                    }
                    masterAlpha = 1.0f - t;
                }

                if (!Win32Input.GetWindowBounds(_targetHwnd, out var wRect)) return;
                int w = Math.Max(40, wRect.Right - wRect.Left);
                int h = Math.Max(40, wRect.Bottom - wRect.Top);
                int left = wRect.Left - PAD;
                int top = wRect.Top - PAD;
                int bmpW = w + PAD * 2;
                int bmpH = h + PAD * 2;

                _pulsePhase = (_pulsePhase + 0.14f) % (float)(Math.PI * 2);
                float breath = 0.72f + 0.28f * (float)Math.Sin(_pulsePhase);

                Color baseGlow = _state == HudState.Paused
                    ? Color.FromArgb(245, 158, 11)   // Amber when soft-paused
                    : Color.FromArgb(56, 189, 248);  // Cyber cyan when active

                using var bmp = new Bitmap(bmpW, bmpH, PixelFormat.Format32bppPArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.Clear(Color.Transparent);

                    // 3-layer soft glowing border around target window
                    var borderRect = new Rectangle(PAD - 1, PAD - 1, w + 2, h + 2);
                    DrawGlowRoundedRect(g, borderRect, 10, baseGlow, breath * masterAlpha);

                    // Render active control highlight traces with smooth fade-out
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

                        // Pulsing fill + glowing outline on touched control
                        using (var fillBrush = new SolidBrush(Color.FromArgb((int)(55 * alpha), tr.AccentColor)))
                        using (var path = CreateRoundedPath(localRect, 6))
                        {
                            g.FillPath(fillBrush, path);
                        }
                        DrawGlowRoundedRect(g, localRect, 6, tr.AccentColor, alpha);

                        // Compact floating action badge near the highlighted control
                        if (!string.IsNullOrWhiteSpace(tr.Label))
                        {
                            using var font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold);
                            var textSize = g.MeasureString(tr.Label, font);
                            int bw = (int)Math.Ceiling(textSize.Width) + 14;
                            int bh = (int)Math.Ceiling(textSize.Height) + 6;
                            int bx = Math.Clamp(localRect.Left, 4, Math.Max(4, bmpW - bw - 4));
                            int by = localRect.Top - bh - 4;
                            if (by < 4) by = Math.Min(bmpH - bh - 4, localRect.Bottom + 4);

                            var badgeRect = new Rectangle(bx, by, bw, bh);
                            using var bgPath = CreateRoundedPath(badgeRect, 6);
                            using var bgBrush = new SolidBrush(Color.FromArgb((int)(225 * alpha), 15, 23, 42));
                            using var bdPen = new Pen(Color.FromArgb((int)(220 * alpha), tr.AccentColor), 1.2f);
                            using var txtBrush = new SolidBrush(Color.FromArgb((int)(250 * alpha), 241, 245, 249));
                            g.FillPath(bgBrush, bgPath);
                            g.DrawPath(bdPen, bgPath);
                            g.DrawString(tr.Label, font, txtBrush, bx + 7, by + 3);
                        }
                    }
                }

                ApplyLayeredBitmap(Handle, bmp, left, top);
            }

            private static void DrawGlowRoundedRect(Graphics g, Rectangle r, int radius, Color color, float intensity)
            {
                int aOuter = (int)Math.Clamp(50 * intensity, 0, 255);
                int aMid = (int)Math.Clamp(115 * intensity, 0, 255);
                int aCore = (int)Math.Clamp(235 * intensity, 0, 255);

                using var pathOuter = CreateRoundedPath(Rectangle.Inflate(r, 4, 4), radius + 3);
                using var penOuter = new Pen(Color.FromArgb(aOuter, color), 7f);
                g.DrawPath(penOuter, pathOuter);

                using var pathMid = CreateRoundedPath(Rectangle.Inflate(r, 1, 1), radius + 1);
                using var penMid = new Pen(Color.FromArgb(aMid, color), 3.5f);
                g.DrawPath(penMid, pathMid);

                using var pathCore = CreateRoundedPath(r, radius);
                using var penCore = new Pen(Color.FromArgb(aCore, color), 1.8f);
                g.DrawPath(penCore, pathCore);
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
        }

        // --- Non-Activating Interactive Floating Status Pill (Pause / Resume / Stop) ---
        private sealed class StatusPillForm : Form
        {
            private readonly Label _dotLabel;
            private readonly Label _textLabel;
            private readonly Button _btnPause;
            private readonly Button _btnResume;
            private readonly Button _btnStop;
            private readonly System.Windows.Forms.Timer _autoHideTimer;
            private Color _borderColor = Color.FromArgb(56, 189, 248);

            public event Action? PauseClicked;
            public event Action? ResumeClicked;
            public event Action? StopClicked;

            public StatusPillForm()
            {
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                TopMost = true;
                StartPosition = FormStartPosition.Manual;
                BackColor = Color.FromArgb(15, 23, 42);
                ForeColor = Color.FromArgb(241, 245, 249);
                Opacity = 0.94;
                Height = 36;
                Width = 360;
                DoubleBuffered = true;

                _dotLabel = new Label
                {
                    Text = "●",
                    Font = new Font("Segoe UI", 10f, FontStyle.Bold),
                    ForeColor = Color.FromArgb(56, 189, 248),
                    AutoSize = true,
                    Location = new Point(12, 8)
                };

                _textLabel = new Label
                {
                    Text = "WinCUA 就绪",
                    Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold),
                    ForeColor = Color.FromArgb(241, 245, 249),
                    AutoSize = true,
                    MaximumSize = new Size(420, 22),
                    Location = new Point(30, 9)
                };

                _btnPause = MakeMiniButton("⏸ 暂停", Color.FromArgb(51, 65, 85), Color.FromArgb(226, 232, 240));
                _btnPause.Click += (_, _) => PauseClicked?.Invoke();

                _btnResume = MakeMiniButton("▶ 继续", Color.FromArgb(16, 185, 129), Color.White);
                _btnResume.Click += (_, _) => ResumeClicked?.Invoke();

                _btnStop = MakeMiniButton("⏹ 停止", Color.FromArgb(220, 38, 38), Color.White);
                _btnStop.Click += (_, _) => StopClicked?.Invoke();

                Controls.AddRange(new Control[] { _dotLabel, _textLabel, _btnPause, _btnResume, _btnStop });

                _autoHideTimer = new System.Windows.Forms.Timer();
                _autoHideTimer.Tick += (_, _) =>
                {
                    _autoHideTimer.Stop();
                    HidePill();
                };
            }

            private static Button MakeMiniButton(string text, Color bg, Color fg)
            {
                var b = new Button
                {
                    Text = text,
                    FlatStyle = FlatStyle.Flat,
                    BackColor = bg,
                    ForeColor = fg,
                    Font = new Font("Microsoft YaHei UI", 8.2f, FontStyle.Bold),
                    Size = new Size(62, 24),
                    TabStop = false,
                    Cursor = Cursors.Hand
                };
                b.FlatAppearance.BorderSize = 0;
                return b;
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

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using var pen = new Pen(_borderColor, 1.8f);
                e.Graphics.DrawRectangle(pen, 1, 1, Width - 3, Height - 3);
            }

            public void SetState(HudState state, IntPtr targetHwnd, string message, int autoHideMs = 0)
            {
                _autoHideTimer.Stop();

                _textLabel.Text = message;
                switch (state)
                {
                    case HudState.Running:
                        _borderColor = Color.FromArgb(56, 189, 248);
                        _dotLabel.ForeColor = Color.FromArgb(56, 189, 248);
                        _btnPause.Visible = true;
                        _btnResume.Visible = false;
                        _btnStop.Visible = true;
                        break;
                    case HudState.Paused:
                        _borderColor = Color.FromArgb(245, 158, 11);
                        _dotLabel.ForeColor = Color.FromArgb(245, 158, 11);
                        _btnPause.Visible = false;
                        _btnResume.Visible = true;
                        _btnStop.Visible = true;
                        break;
                    case HudState.Done:
                        _borderColor = Color.FromArgb(16, 185, 129);
                        _dotLabel.ForeColor = Color.FromArgb(16, 185, 129);
                        _btnPause.Visible = false;
                        _btnResume.Visible = false;
                        _btnStop.Visible = false;
                        break;
                    default:
                        _borderColor = Color.FromArgb(239, 68, 68);
                        _dotLabel.ForeColor = Color.FromArgb(239, 68, 68);
                        _btnPause.Visible = false;
                        _btnResume.Visible = false;
                        _btnStop.Visible = false;
                        break;
                }

                // Dynamic compact layout
                int x = _textLabel.Right + 12;
                if (_btnPause.Visible) { _btnPause.Location = new Point(x, 6); x += _btnPause.Width + 6; }
                if (_btnResume.Visible) { _btnResume.Location = new Point(x, 6); x += _btnResume.Width + 6; }
                if (_btnStop.Visible) { _btnStop.Location = new Point(x, 6); x += _btnStop.Width + 6; }
                Width = Math.Max(220, x + 8);

                PositionNearTarget(targetHwnd);
                Invalidate();

                if (!Visible)
                {
                    ShowWindow(Handle, SW_SHOWNOACTIVATE);
                }
                if (autoHideMs > 0)
                {
                    _autoHideTimer.Interval = autoHideMs;
                    _autoHideTimer.Start();
                }
            }

            private void PositionNearTarget(IntPtr targetHwnd)
            {
                var screen = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
                int px = screen.Left + (screen.Width - Width) / 2;
                int py = screen.Top + 12;

                if (targetHwnd != IntPtr.Zero && Win32Input.IsWindow(targetHwnd) && !Win32Input.IsIconic(targetHwnd) &&
                    Win32Input.GetWindowBounds(targetHwnd, out var wRect))
                {
                    var tgtScreen = Screen.FromRectangle(new Rectangle(wRect.Left, wRect.Top, Math.Max(1, wRect.Right - wRect.Left), Math.Max(1, wRect.Bottom - wRect.Top))).WorkingArea;
                    int centerX = wRect.Left + (wRect.Right - wRect.Left) / 2;
                    px = Math.Clamp(centerX - Width / 2, tgtScreen.Left + 8, Math.Max(tgtScreen.Left + 8, tgtScreen.Right - Width - 8));
                    int aboveY = wRect.Top - Height - 8;
                    py = aboveY >= tgtScreen.Top + 6 ? aboveY : tgtScreen.Top + 10;
                }

                SetWindowPos(Handle, HWND_TOPMOST, px, py, Width, Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            }

            public void HidePill()
            {
                _autoHideTimer.Stop();
                if (Visible) ShowWindow(Handle, SW_HIDE);
            }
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
        private const int SW_HIDE = 0;
        private const int SW_SHOWNOACTIVATE = 4;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const byte AC_SRC_OVER = 0x00;
        private const byte AC_SRC_ALPHA = 0x01;
        private const uint ULW_ALPHA = 0x02;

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
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, uint dwFlags);
    }
}

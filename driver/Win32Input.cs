using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace WinCuaDriver
{
    public static class Win32Input
    {
        public static void EnableDpiAwareness()
        {
            try
            {
                SetProcessDpiAwarenessContext(new IntPtr(-4)); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
            }
            catch
            {
                try { SetProcessDPIAware(); } catch { }
            }
        }

        public static bool GetWindowBounds(IntPtr hwnd, out RECT rect)
        {
            return GetWindowRect(hwnd, out rect);
        }

        public static bool IsWindowCloaked(IntPtr hwnd)
        {
            try
            {
                int cloaked = 0;
                int hr = DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out cloaked, sizeof(int));
                return hr == 0 && cloaked != 0;
            }
            catch { return false; }
        }

        /// <summary>
        /// Filters out offscreen-parked MFC/Revit ghost windows (e.g. Revit "族" parked at x=10000,y=10000).
        /// </summary>
        public static bool IsRectOnVirtualScreen(RECT r)
        {
            int w = r.Right - r.Left;
            int h = r.Bottom - r.Top;
            if (w <= 0 || h <= 0) return false;
            var vs = System.Windows.Forms.SystemInformation.VirtualScreen;
            int pad = 80;
            return r.Right > vs.Left - pad && r.Left < vs.Right + pad &&
                   r.Bottom > vs.Top - pad && r.Top < vs.Bottom + pad;
        }

        public static bool IsWindowOnVirtualScreen(IntPtr hwnd, out RECT rect)
        {
            if (!GetWindowRect(hwnd, out rect)) return false;
            return IsRectOnVirtualScreen(rect);
        }

        /// <summary>
        /// O(1) Win32 kernel lookup for the active modal/owned popup blocking a top-level window (0.01ms).
        /// </summary>
        public static IntPtr GetActivePopupWindow(IntPtr ownerHwnd)
        {
            if (ownerHwnd == IntPtr.Zero || !IsWindow(ownerHwnd)) return IntPtr.Zero;
            var popup = GetLastActivePopup(ownerHwnd);
            if (popup == IntPtr.Zero || popup == ownerHwnd) return IntPtr.Zero;
            if (!IsWindowVisible(popup) || IsIconic(popup) || IsWindowCloaked(popup)) return IntPtr.Zero;
            if (!IsWindowOnVirtualScreen(popup, out var rect)) return IntPtr.Zero;
            if (rect.Right - rect.Left < 40 || rect.Bottom - rect.Top < 25) return IntPtr.Zero;
            return popup;
        }

        public static string GetWindowTextTimeout(IntPtr hwnd, uint timeoutMs = 40)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return string.Empty;
            if (SendMessageTimeout(hwnd, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG | SMTO_ERRORONEXIT, timeoutMs, out var lenPtr) == IntPtr.Zero)
                return string.Empty;
            int len = (int)lenPtr.ToInt64();
            if (len <= 0 || len > 500000) return string.Empty;
            var sb = new StringBuilder(len + 2);
            if (SendMessageTimeoutStrOut(hwnd, WM_GETTEXT, (IntPtr)sb.Capacity, sb, SMTO_ABORTIFHUNG | SMTO_ERRORONEXIT, timeoutMs, out _) == IntPtr.Zero)
                return string.Empty;
            return sb.ToString();
        }

        public static string GetWindowTitleFast(IntPtr hwnd)
        {
            int len = GetWindowTextLengthW(hwnd);
            if (len <= 0) return string.Empty;
            var sb = new StringBuilder(len + 2);
            GetWindowTextW(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        public static string GetWindowClassFast(IntPtr hwnd)
        {
            var sb = new StringBuilder(256);
            GetClassNameW(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        public sealed class Win32DialogControl
        {
            public long NativeHwnd { get; set; }
            public int CtrlId { get; set; }
            public string Role { get; set; } = string.Empty;
            public string Name { get; set; } = string.Empty;
            public string RawText { get; set; } = string.Empty;
            public string ClassName { get; set; } = string.Empty;
            public bool IsEnabled { get; set; }
            public bool IsDefault { get; set; }
            public string? ToggleState { get; set; }
            public NodeRect Rect { get; set; } = new NodeRect();
        }

        public sealed class Win32DialogInspection
        {
            public long Hwnd { get; set; }
            public long OwnerHwnd { get; set; }
            public string ProcessName { get; set; } = string.Empty;
            public string Title { get; set; } = string.Empty;
            public string ClassName { get; set; } = string.Empty;
            public bool IsModalBlocking { get; set; }
            public bool HasDirectUiHost { get; set; }
            public bool HasWpfOrWebHost { get; set; }
            public List<string> Texts { get; } = new List<string>();
            public List<Win32DialogControl> Controls { get; } = new List<Win32DialogControl>();
            public RECT WindowRect { get; set; }
        }

        private static string CleanMnemonic(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;
            var s = raw.Replace("&&", "\u0001").Replace("&", "").Replace("\u0001", "&");
            return s.Trim();
        }

        /// <summary>
        /// Sub-millisecond pure Win32 dialog inspector (zero UIA, zero COM IPC).
        /// Extracts title, message text, buttons, checkboxes, edits & ctrlIds for #32770 / MFC / WinForms dialogs.
        /// </summary>
        public static Win32DialogInspection InspectWin32DialogFast(IntPtr dialogHwnd, int maxChildren = 128)
        {
            GetWindowRect(dialogHwnd, out var wRect);
            var owner = GetWindow(dialogHwnd, GW_OWNER);
            var cls = GetWindowClassFast(dialogHwnd);
            var info = new Win32DialogInspection
            {
                Hwnd = dialogHwnd.ToInt64(),
                OwnerHwnd = owner.ToInt64(),
                ProcessName = SafetyGuard.GetProcessNameForWindow(dialogHwnd),
                Title = GetWindowTitleFast(dialogHwnd),
                ClassName = cls,
                IsModalBlocking = owner != IntPtr.Zero && !IsWindowEnabled(owner),
                HasWpfOrWebHost = cls.StartsWith("HwndWrapper[", StringComparison.OrdinalIgnoreCase) ||
                                  cls.StartsWith("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase) ||
                                  cls.StartsWith("Qt5", StringComparison.OrdinalIgnoreCase),
                WindowRect = wRect
            };

            var seenText = new HashSet<string>(StringComparer.Ordinal);
            int visited = 0;

            EnumChildWindows(dialogHwnd, (child, _) =>
            {
                if (++visited > maxChildren) return false;
                if (!IsWindowVisible(child)) return true;

                var cCls = GetWindowClassFast(child);
                if (string.Equals(cCls, "DirectUIHWND", StringComparison.OrdinalIgnoreCase))
                {
                    info.HasDirectUiHost = true;
                    return true;
                }
                if (cCls.StartsWith("HwndWrapper[", StringComparison.OrdinalIgnoreCase) ||
                    cCls.StartsWith("Chrome_RenderWidgetHost", StringComparison.OrdinalIgnoreCase))
                {
                    info.HasWpfOrWebHost = true;
                }

                GetWindowRect(child, out var cr);
                int cw = Math.Max(0, cr.Right - cr.Left);
                int ch = Math.Max(0, cr.Bottom - cr.Top);
                if (cw == 0 || ch == 0) return true;

                int style = GetWindowLongW(child, GWL_STYLE);
                int ctrlId = GetDlgCtrlID(child);
                bool enabled = IsWindowEnabled(child);
                string rawText = GetWindowTextFast(child);
                if (string.IsNullOrEmpty(rawText) && (cCls.Contains("Edit", StringComparison.OrdinalIgnoreCase) || cCls.Contains("RichEdit", StringComparison.OrdinalIgnoreCase)))
                {
                    rawText = GetWindowTextTimeout(child, 25);
                }

                var rect = new NodeRect
                {
                    X = cr.Left - wRect.Left,
                    Y = cr.Top - wRect.Top,
                    Width = cw,
                    Height = ch
                };

                string lowerCls = cCls.ToLowerInvariant();
                if (lowerCls == "button" || lowerCls.Contains(".button."))
                {
                    int btnType = style & BS_TYPEMASK;
                    string role = "Button";
                    string? tog = null;
                    bool isDefault = btnType == BS_DEFPUSHBUTTON || btnType == BS_DEFSPLITBUTTON || btnType == BS_DEFCOMMANDLINK;
                    if (btnType == BS_GROUPBOX)
                    {
                        var gt = CleanMnemonic(rawText);
                        if (!string.IsNullOrEmpty(gt) && seenText.Add(gt)) info.Texts.Add(gt);
                        return true;
                    }
                    if (btnType == BS_CHECKBOX || btnType == BS_AUTOCHECKBOX || btnType == BS_3STATE || btnType == BS_AUTO3STATE)
                    {
                        role = "CheckBox";
                        if (SendMessageTimeout(child, BM_GETCHECK, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 25, out var chk) != IntPtr.Zero)
                        {
                            int cv = (int)chk.ToInt64();
                            tog = cv == 1 ? "On" : cv == 2 ? "Indeterminate" : "Off";
                        }
                    }
                    else if (btnType == BS_RADIOBUTTON || btnType == BS_AUTORADIOBUTTON)
                    {
                        role = "RadioButton";
                        if (SendMessageTimeout(child, BM_GETCHECK, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 25, out var chk) != IntPtr.Zero)
                        {
                            tog = ((int)chk.ToInt64()) == 1 ? "On" : "Off";
                        }
                    }

                    info.Controls.Add(new Win32DialogControl
                    {
                        NativeHwnd = child.ToInt64(),
                        CtrlId = ctrlId,
                        Role = role,
                        Name = CleanMnemonic(rawText),
                        RawText = rawText,
                        ClassName = cCls,
                        IsEnabled = enabled,
                        IsDefault = isDefault,
                        ToggleState = tog,
                        Rect = rect
                    });
                }
                else if (lowerCls == "static" || lowerCls.Contains(".static.") || lowerCls == "syslink")
                {
                    var txt = rawText.Trim();
                    if (!string.IsNullOrEmpty(txt) && seenText.Add(txt))
                    {
                        info.Texts.Add(txt);
                    }
                }
                else if (lowerCls == "edit" || lowerCls.Contains(".edit.") || lowerCls.StartsWith("richedit"))
                {
                    bool readOnly = (style & ES_READONLY) != 0;
                    if (readOnly && !string.IsNullOrWhiteSpace(rawText))
                    {
                        var txt = rawText.Trim();
                        if (seenText.Add(txt)) info.Texts.Add(txt);
                    }
                    info.Controls.Add(new Win32DialogControl
                    {
                        NativeHwnd = child.ToInt64(),
                        CtrlId = ctrlId,
                        Role = "Edit",
                        Name = readOnly ? "" : rawText,
                        RawText = rawText,
                        ClassName = cCls,
                        IsEnabled = enabled,
                        Rect = rect
                    });
                }
                else if (lowerCls == "combobox" || lowerCls.Contains(".combobox."))
                {
                    info.Controls.Add(new Win32DialogControl
                    {
                        NativeHwnd = child.ToInt64(),
                        CtrlId = ctrlId,
                        Role = "ComboBox",
                        Name = rawText.Trim(),
                        RawText = rawText,
                        ClassName = cCls,
                        IsEnabled = enabled,
                        Rect = rect
                    });
                }
                return true;
            }, IntPtr.Zero);

            return info;
        }

        private static string GetWindowTextFast(IntPtr hwnd)
        {
            // GetWindowText works across processes for top-level titles; for child controls use quick timeout WM_GETTEXT
            var parent = GetParent(hwnd);
            if (parent == IntPtr.Zero) return GetWindowTitleFast(hwnd);
            return GetWindowTextTimeout(hwnd, 25);
        }

        public static IntPtr ResolveChildAtWindowRelativePoint(IntPtr rootHwnd, int relX, int relY, out int childClientX, out int childClientY)
        {
            GetWindowRect(rootHwnd, out var wRect);
            var screenPt = new POINT { X = wRect.Left + relX, Y = wRect.Top + relY };

            var current = rootHwnd;
            for (int depth = 0; depth < 12; depth++)
            {
                var clientPt = screenPt;
                ScreenToClient(current, ref clientPt);
                var child = ChildWindowFromPointEx(current, clientPt, CWP_SKIPINVISIBLE | CWP_SKIPDISABLED | CWP_SKIPTRANSPARENT);
                if (child == IntPtr.Zero || child == current)
                {
                    child = ChildWindowFromPointEx(current, clientPt, CWP_SKIPINVISIBLE | CWP_SKIPDISABLED);
                }
                if (child == IntPtr.Zero || child == current)
                {
                    childClientX = clientPt.X;
                    childClientY = clientPt.Y;
                    return current;
                }
                current = child;
            }

            var finalPt = screenPt;
            ScreenToClient(current, ref finalPt);
            childClientX = finalPt.X;
            childClientY = finalPt.Y;
            return current;
        }

        /// <summary>
        /// Zero-block, zero-activation background button click (<0.1ms).
        /// Uses PostMessage(WM_COMMAND, BN_CLICKED) for standard dialog/MFC controls so modal Revit regeneration never stalls 500ms.
        /// </summary>
        public static bool BackgroundButtonClick(IntPtr controlHwnd)
        {
            if (controlHwnd == IntPtr.Zero || !IsWindow(controlHwnd)) return false;
            var parent = GetParent(controlHwnd);
            int ctrlId = GetDlgCtrlID(controlHwnd);
            if (parent != IntPtr.Zero && ctrlId > 0)
            {
                var wParam = new IntPtr(((BN_CLICKED << 16) & unchecked((int)0xFFFF0000)) | (ctrlId & 0xFFFF));
                if (PostMessage(parent, WM_COMMAND, wParam, controlHwnd))
                {
                    return true;
                }
            }
            return PostMessage(controlHwnd, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
        }

        public static bool PostDialogCommand(IntPtr dialogHwnd, int commandId)
        {
            if (dialogHwnd == IntPtr.Zero || !IsWindow(dialogHwnd) || commandId <= 0) return false;
            return PostMessage(dialogHwnd, WM_COMMAND, new IntPtr(commandId & 0xFFFF), IntPtr.Zero);
        }

        public static bool BackgroundListBoxSelectByText(IntPtr listHwnd, string itemText)
        {
            if (listHwnd == IntPtr.Zero || !IsWindow(listHwnd) || string.IsNullOrEmpty(itemText)) return false;
            if (SendMessageTimeoutStr(listHwnd, LB_FINDSTRINGEXACT, new IntPtr(-1), itemText, SMTO_ABORTIFHUNG, 500, out var idxPtr) == IntPtr.Zero)
                return false;
            int idx = (int)idxPtr.ToInt64();
            if (idx < 0) return false;
            if (SendMessageTimeout(listHwnd, LB_SETCURSEL, new IntPtr(idx), IntPtr.Zero, SMTO_ABORTIFHUNG, 500, out _) == IntPtr.Zero)
                return false;
            var parent = GetParent(listHwnd);
            if (parent != IntPtr.Zero)
            {
                int ctrlId = GetDlgCtrlID(listHwnd);
                var wParam = new IntPtr((LBN_SELCHANGE << 16) | (ctrlId & 0xFFFF));
                PostMessage(parent, WM_COMMAND, wParam, listHwnd);
            }
            return true;
        }

        public static bool IsPasswordEditControl(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;
            try
            {
                const int GWL_STYLE = -16;
                const int ES_PASSWORD = 0x0020;
                int style = GetWindowLongW(hwnd, GWL_STYLE);
                return (style & ES_PASSWORD) != 0;
            }
            catch { return false; }
        }

        /// <summary>
        /// Zero-disk in-memory PrintWindow fallback returning a GpuFrame-compatible BGRA buffer
        /// for headless/RDP/sandbox/legacy Win10 environments where DWM WGC is unavailable.
        /// </summary>
        public static GpuFrame? CaptureWindowToBgraFrame(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || IsIconic(hwnd)) return null;
            if (!GetWindowRect(hwnd, out var r)) return null;
            int w = r.Right - r.Left;
            int h = r.Bottom - r.Top;
            if (w <= 0 || h <= 0 || w > 12000 || h > 12000) return null;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    var hdc = g.GetHdc();
                    try
                    {
                        if (!PrintWindow(hwnd, hdc, 2))
                            PrintWindow(hwnd, hdc, 0);
                    }
                    finally { g.ReleaseHdc(hdc); }
                }

                var bgra = new byte[w * h * 4];
                var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int rowBytes = w * 4;
                    if (bd.Stride == rowBytes)
                        Marshal.Copy(bd.Scan0, bgra, 0, bgra.Length);
                    else
                    {
                        for (int y = 0; y < h; y++)
                            Marshal.Copy(IntPtr.Add(bd.Scan0, y * bd.Stride), bgra, y * rowBytes, rowBytes);
                    }
                }
                finally { bmp.UnlockBits(bd); }

                return new GpuFrame
                {
                    Width = w,
                    Height = h,
                    Bgra = bgra,
                    FrameSeq = Environment.TickCount64,
                    CapturedAtTick = Environment.TickCount64,
                    IsFreshGpuFrame = true,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    Engine = "Win32.PrintWindowRAM"
                };
            }
            catch { return null; }
        }

        public static IntPtr GetCurrentForegroundWindow() => GetForegroundWindow();

        public static void BackgroundClick(IntPtr rootHwnd, int relX, int relY, string button = "left", int clicks = 1)
        {
            var target = ResolveChildAtWindowRelativePoint(rootHwnd, relX, relY, out var cx, out var cy);
            BackgroundClickControl(target, cx, cy, button, clicks);
        }

        public static void BackgroundClickControl(IntPtr target, int cx, int cy, string button = "left", int clicks = 1)
        {
            if (target == IntPtr.Zero || !IsWindow(target)) return;
            var lParam = MakeLParam(Math.Max(1, cx), Math.Max(1, cy));
            GetWindowRect(target, out var tRect);
            var screenLParam = MakeLParam(tRect.Left + Math.Max(1, cx), tRect.Top + Math.Max(1, cy));

            uint downMsg, upMsg, dblMsg, wParam;
            if (string.Equals(button, "right", StringComparison.OrdinalIgnoreCase))
            {
                downMsg = WM_RBUTTONDOWN;
                upMsg = WM_RBUTTONUP;
                dblMsg = WM_RBUTTONDBLCLK;
                wParam = MK_RBUTTON;
            }
            else if (string.Equals(button, "middle", StringComparison.OrdinalIgnoreCase))
            {
                downMsg = WM_MBUTTONDOWN;
                upMsg = WM_MBUTTONUP;
                dblMsg = WM_MBUTTONDBLCLK;
                wParam = MK_MBUTTON;
            }
            else
            {
                downMsg = WM_LBUTTONDOWN;
                upMsg = WM_LBUTTONUP;
                dblMsg = WM_LBUTTONDBLCLK;
                wParam = MK_LBUTTON;
            }

            // Full synthetic leaf-HWND hover + hit-test + cursor + press sequence (improves Electron/Chromium/DirectUI/Qt/WinForms background reliability)
            const uint WM_NCHITTEST_MSG = 0x0084;
            const uint WM_SETCURSOR_MSG = 0x0020;
            const int HTCLIENT_VAL = 1;
            SendMessageTimeout(target, WM_NCHITTEST_MSG, IntPtr.Zero, screenLParam, SMTO_ABORTIFHUNG, 30, out _);
            PostMessage(target, WM_SETCURSOR_MSG, target, MakeLParam(HTCLIENT_VAL, (int)WM_MOUSEMOVE));
            PostMessage(target, WM_MOUSEMOVE, IntPtr.Zero, lParam);
            Thread.Sleep(2);
            for (int i = 0; i < Math.Max(1, clicks); i++)
            {
                PostMessage(target, WM_SETCURSOR_MSG, target, MakeLParam(HTCLIENT_VAL, (int)(i == 1 ? dblMsg : downMsg)));
                if (i == 1)
                {
                    PostMessage(target, dblMsg, (IntPtr)wParam, lParam);
                }
                else
                {
                    PostMessage(target, downMsg, (IntPtr)wParam, lParam);
                }
                Thread.Sleep(4);
                PostMessage(target, upMsg, IntPtr.Zero, lParam);
                if (i + 1 < clicks) Thread.Sleep(10);
            }
        }

        public static void BackgroundScroll(IntPtr rootHwnd, int relX, int relY, int deltaSteps)
        {
            var target = ResolveChildAtWindowRelativePoint(rootHwnd, relX, relY, out _, out _);
            GetWindowRect(rootHwnd, out var wRect);
            var screenX = wRect.Left + relX;
            var screenY = wRect.Top + relY;
            var lParam = MakeLParam(screenX, screenY);
            short wheelDelta = (short)(deltaSteps * 120);
            var wParam = (IntPtr)((wheelDelta << 16) & unchecked((int)0xFFFF0000));
            PostMessage(target, WM_MOUSEWHEEL, wParam, lParam);
        }

        public static void MoveEditCaretToEnd(IntPtr targetHwnd, int textLen)
        {
            if (targetHwnd == IntPtr.Zero) return;
            int pos = Math.Max(0, textLen);
            SendMessageTimeout(targetHwnd, EM_SETSEL, (IntPtr)pos, (IntPtr)pos, SMTO_ABORTIFHUNG, 400, out _);
        }

        public static bool BackgroundSetText(IntPtr targetHwnd, string text)
        {
            if (targetHwnd == IntPtr.Zero) return false;
            string value = text ?? string.Empty;
            var res = SendMessageTimeoutStr(targetHwnd, WM_SETTEXT, IntPtr.Zero, value, SMTO_ABORTIFHUNG, 1200, out _);
            if (res != IntPtr.Zero)
            {
                MoveEditCaretToEnd(targetHwnd, value.Length);
                return true;
            }
            return false;
        }

        public static void BackgroundTypeText(IntPtr targetHwnd, string text, bool clearFirst)
        {
            if (targetHwnd == IntPtr.Zero) return;
            if (clearFirst)
            {
                if (BackgroundSetText(targetHwnd, text))
                {
                    return;
                }
            }

            foreach (var ch in text)
            {
                if (ch == '\r') continue;
                if (ch == '\n')
                {
                    PostMessage(targetHwnd, WM_KEYDOWN, (IntPtr)VK_RETURN, IntPtr.Zero);
                    PostMessage(targetHwnd, WM_CHAR, (IntPtr)'\r', IntPtr.Zero);
                    PostMessage(targetHwnd, WM_KEYUP, (IntPtr)VK_RETURN, IntPtr.Zero);
                }
                else
                {
                    PostMessage(targetHwnd, WM_CHAR, (IntPtr)ch, IntPtr.Zero);
                }
            }
        }

        public static string BackgroundOrPhysicalSendKeys(IntPtr rootHwnd, IntPtr targetHwnd, string keySpec, bool allowPhysical, SafetyGuard guard)
        {
            var parts = keySpec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0) return "NoOp";

            var modifiers = new List<ushort>();
            ushort mainVk = 0;
            foreach (var part in parts)
            {
                var vk = ParseVirtualKey(part);
                if (vk == VK_CONTROL || vk == VK_SHIFT || vk == VK_MENU || vk == VK_LWIN)
                {
                    modifiers.Add(vk);
                }
                else
                {
                    mainVk = vk;
                }
            }

            if (mainVk == 0 && modifiers.Count > 0)
            {
                mainVk = modifiers[^1];
                modifiers.RemoveAt(modifiers.Count - 1);
            }
            if (mainVk == 0)
            {
                throw new CuaException("INVALID_KEY", $"Unsupported key specification: '{keySpec}'.");
            }

            // Hotkeys with modifiers (Ctrl+S, Ctrl+A, etc.) require real keyboard state on modern UWP/WPF/Electron apps
            if (modifiers.Count > 0 && allowPhysical)
            {
                guard.WaitForTypingGapBeforePhysical();
                var prevFg = GetForegroundWindow();
                try
                {
                    SetForegroundWindow(rootHwnd);
                    Thread.Sleep(25);
                    SendInputHotkey(modifiers, mainVk);
                    Thread.Sleep(15);
                    guard.RefreshInputBaseline();
                }
                finally
                {
                    if (prevFg != IntPtr.Zero && prevFg != rootHwnd && IsWindow(prevFg))
                    {
                        SetForegroundWindow(prevFg);
                    }
                }
                return "Win32.SendInputHotkey(FocusRestored)";
            }

            foreach (var mod in modifiers)
            {
                PostMessage(targetHwnd, WM_KEYDOWN, (IntPtr)mod, IntPtr.Zero);
            }
            PostMessage(targetHwnd, WM_KEYDOWN, (IntPtr)mainVk, IntPtr.Zero);
            Thread.Sleep(3);
            PostMessage(targetHwnd, WM_KEYUP, (IntPtr)mainVk, IntPtr.Zero);
            for (int i = modifiers.Count - 1; i >= 0; i--)
            {
                PostMessage(targetHwnd, WM_KEYUP, (IntPtr)modifiers[i], IntPtr.Zero);
            }
            return "Win32.PostMessageKeys";
        }

        private static void SendInputHotkey(List<ushort> modifiers, ushort mainVk)
        {
            var inputs = new List<INPUT>();
            foreach (var mod in modifiers) inputs.Add(MakeKeyInput(mod, 0));
            inputs.Add(MakeKeyInput(mainVk, 0));
            inputs.Add(MakeKeyInput(mainVk, KEYEVENTF_KEYUP));
            for (int i = modifiers.Count - 1; i >= 0; i--) inputs.Add(MakeKeyInput(modifiers[i], KEYEVENTF_KEYUP));
            var arr = inputs.ToArray();
            SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
        }

        public static void PhysicalTypeUnicodeRestoringFocus(IntPtr rootHwnd, int relX, int relY, string text, bool clearFirst, SafetyGuard guard)
        {
            guard.WaitForTypingGapBeforePhysical();
            var prevFg = GetForegroundWindow();
            GetCursorPos(out var origPos);
            try
            {
                SetForegroundWindow(rootHwnd);
                Thread.Sleep(25);
                if (relX >= 0 && relY >= 0 && GetWindowRect(rootHwnd, out var wRect))
                {
                    SetCursorPos(wRect.Left + relX, wRect.Top + relY);
                    mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                    mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                    SetCursorPos(origPos.X, origPos.Y);
                    Thread.Sleep(15);
                }

                if (clearFirst)
                {
                    SendInputHotkey(new List<ushort> { VK_CONTROL }, (ushort)'A');
                    Thread.Sleep(10);
                    SendInputHotkey(new List<ushort>(), 0x08); // Backspace
                    Thread.Sleep(10);
                }

                var inputs = new List<INPUT>(text.Length * 2);
                foreach (var ch in text)
                {
                    if (ch == '\r') continue;
                    if (ch == '\n')
                    {
                        inputs.Add(MakeKeyInput(VK_RETURN, 0));
                        inputs.Add(MakeKeyInput(VK_RETURN, KEYEVENTF_KEYUP));
                    }
                    else
                    {
                        inputs.Add(MakeUnicodeInput(ch, 0));
                        inputs.Add(MakeUnicodeInput(ch, KEYEVENTF_KEYUP));
                    }
                }
                if (inputs.Count > 0)
                {
                    var arr = inputs.ToArray();
                    SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
                }
                Thread.Sleep(15);
                guard.RefreshInputBaseline();
            }
            finally
            {
                SetCursorPos(origPos.X, origPos.Y);
                if (prevFg != IntPtr.Zero && prevFg != rootHwnd && IsWindow(prevFg))
                {
                    SetForegroundWindow(prevFg);
                }
            }
        }

        public static void PhysicalClickRestoringCursor(IntPtr rootHwnd, int relX, int relY, string button, int clicks, SafetyGuard guard)
        {
            guard.WaitForTypingGapBeforePhysical();
            GetWindowRect(rootHwnd, out var wRect);
            var targetX = wRect.Left + relX;
            var targetY = wRect.Top + relY;

            var prevFg = GetForegroundWindow();
            GetCursorPos(out var origPos);
            WithUltimateInputGuard(guard, () =>
            {
                try
                {
                    ForceForegroundWindow(rootHwnd);
                    Thread.Sleep(25);
                    SetCursorPos(targetX, targetY);
                    Thread.Sleep(5);

                    uint downFlag = MOUSEEVENTF_LEFTDOWN;
                    uint upFlag = MOUSEEVENTF_LEFTUP;
                    if (string.Equals(button, "right", StringComparison.OrdinalIgnoreCase))
                    {
                        downFlag = MOUSEEVENTF_RIGHTDOWN;
                        upFlag = MOUSEEVENTF_RIGHTUP;
                    }
                    else if (string.Equals(button, "middle", StringComparison.OrdinalIgnoreCase))
                    {
                        downFlag = MOUSEEVENTF_MIDDLEDOWN;
                        upFlag = MOUSEEVENTF_MIDDLEUP;
                    }

                    for (int i = 0; i < Math.Max(1, clicks); i++)
                    {
                        mouse_event(downFlag, 0, 0, 0, UIntPtr.Zero);
                        Thread.Sleep(5);
                        mouse_event(upFlag, 0, 0, 0, UIntPtr.Zero);
                        if (i + 1 < clicks) Thread.Sleep(20);
                    }
                    guard.RefreshInputBaseline();
                }
                finally
                {
                    SetCursorPos(origPos.X, origPos.Y);
                    if (prevFg != IntPtr.Zero && prevFg != rootHwnd && IsWindow(prevFg))
                    {
                        ForceForegroundWindow(prevFg);
                    }
                }
            });
        }

        public static void BackgroundDrag(IntPtr rootHwnd, int fromX, int fromY, int toX, int toY, int steps = 12)
        {
            steps = Math.Clamp(steps, 2, 40);
            var startTarget = ResolveChildAtWindowRelativePoint(rootHwnd, fromX, fromY, out var sx, out var sy);
            var endTarget = ResolveChildAtWindowRelativePoint(rootHwnd, toX, toY, out var ex, out var ey);
            var target = startTarget != IntPtr.Zero ? startTarget : rootHwnd;

            PostMessage(target, WM_LBUTTONDOWN, (IntPtr)MK_LBUTTON, MakeLParam(sx, sy));
            Thread.Sleep(15);
            for (int i = 1; i <= steps; i++)
            {
                double t = i / (double)steps;
                int ix = (int)Math.Round(sx + (ex - sx) * t);
                int iy = (int)Math.Round(sy + (ey - sy) * t);
                PostMessage(target, WM_MOUSEMOVE, (IntPtr)MK_LBUTTON, MakeLParam(ix, iy));
                Thread.Sleep(12);
            }
            var upTarget = endTarget == target ? target : target;
            PostMessage(upTarget, WM_LBUTTONUP, IntPtr.Zero, MakeLParam(ex, ey));
        }

        public static void PhysicalDragRestoringCursor(IntPtr rootHwnd, int fromX, int fromY, int toX, int toY, int steps, SafetyGuard guard)
        {
            steps = Math.Clamp(steps, 2, 40);
            guard.WaitForTypingGapBeforePhysical();
            GetWindowRect(rootHwnd, out var wRect);
            int sx = wRect.Left + fromX;
            int sy = wRect.Top + fromY;
            int ex = wRect.Left + toX;
            int ey = wRect.Top + toY;

            var prevFg = GetForegroundWindow();
            GetCursorPos(out var origPos);
            try
            {
                SetForegroundWindow(rootHwnd);
                Thread.Sleep(25);
                SetCursorPos(sx, sy);
                Thread.Sleep(15);
                mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                Thread.Sleep(20);
                for (int i = 1; i <= steps; i++)
                {
                    double t = i / (double)steps;
                    int ix = (int)Math.Round(sx + (ex - sx) * t);
                    int iy = (int)Math.Round(sy + (ey - sy) * t);
                    SetCursorPos(ix, iy);
                    Thread.Sleep(12);
                }
                mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                Thread.Sleep(15);
                guard.RefreshInputBaseline();
            }
            finally
            {
                SetCursorPos(origPos.X, origPos.Y);
                if (prevFg != IntPtr.Zero && prevFg != rootHwnd && IsWindow(prevFg))
                {
                    SetForegroundWindow(prevFg);
                }
            }
        }

        private sealed class ClipboardBackup
        {
            public bool HasText { get; set; }
            public string? Text { get; set; }
            public bool HasFiles { get; set; }
            public string[]? Files { get; set; }
        }

        private static T RunOnSta<T>(Func<T> action)
        {
            T? result = default;
            Exception? error = null;
            var th = new Thread(() =>
            {
                try { result = action(); }
                catch (Exception ex) { error = ex; }
            });
            th.SetApartmentState(ApartmentState.STA);
            th.IsBackground = true;
            th.Start();
            if (!th.Join(5000))
            {
                throw new CuaException("CLIPBOARD_TIMEOUT", "STA clipboard operation timed out.");
            }
            if (error != null)
            {
                throw new CuaException("CLIPBOARD_ERROR", error.Message);
            }
            return result!;
        }

        public static string ClipboardGetText()
        {
            for (int i = 0; i < 15; i++)
            {
                if (!OpenClipboard(IntPtr.Zero))
                {
                    Thread.Sleep(15);
                    continue;
                }
                try
                {
                    if (!IsClipboardFormatAvailable(CF_UNICODETEXT))
                        return string.Empty;
                    IntPtr hData = GetClipboardData(CF_UNICODETEXT);
                    if (hData == IntPtr.Zero)
                        return string.Empty;
                    IntPtr ptr = GlobalLock(hData);
                    if (ptr == IntPtr.Zero)
                        return string.Empty;
                    try
                    {
                        return Marshal.PtrToStringUni(ptr) ?? string.Empty;
                    }
                    finally
                    {
                        GlobalUnlock(hData);
                    }
                }
                finally
                {
                    CloseClipboard();
                }
            }
            return string.Empty;
        }

        public static void ClipboardSetText(string text)
        {
            RunOnSta(() =>
            {
                Exception? last = null;
                for (int i = 0; i < 6; i++)
                {
                    try
                    {
                        if (string.IsNullOrEmpty(text))
                            System.Windows.Forms.Clipboard.Clear();
                        else
                        {
                            var data = new System.Windows.Forms.DataObject();
                            data.SetText(text, System.Windows.Forms.TextDataFormat.UnicodeText);
                            // copy: true invokes OleFlushClipboard so data survives STA thread exit!
                            System.Windows.Forms.Clipboard.SetDataObject(data, true, 6, 25);
                        }
                        return true;
                    }
                    catch (Exception ex) { last = ex; Thread.Sleep(25); }
                }
                throw last ?? new InvalidOperationException("ClipboardSetText failed.");
            });
        }

        public static void ClipboardSetFiles(string[] filePaths)
        {
            if (filePaths == null || filePaths.Length == 0)
            {
                throw new CuaException("INVALID_ARGUMENT", "At least one file path is required.");
            }
            var normalized = new System.Collections.Specialized.StringCollection();
            foreach (var raw in filePaths)
            {
                var full = Path.GetFullPath(raw);
                if (!File.Exists(full) && !Directory.Exists(full))
                {
                    throw new CuaException("FILE_NOT_FOUND", $"File or directory does not exist: {full}");
                }
                normalized.Add(full);
            }
            RunOnSta(() =>
            {
                Exception? last = null;
                for (int i = 0; i < 6; i++)
                {
                    try
                    {
                        var data = new System.Windows.Forms.DataObject();
                        data.SetFileDropList(normalized);
                        // copy: true flushes CF_HDROP into OS global memory before STA thread exits!
                        System.Windows.Forms.Clipboard.SetDataObject(data, true, 6, 25);
                        return true;
                    }
                    catch (Exception ex) { last = ex; Thread.Sleep(25); }
                }
                throw last ?? new InvalidOperationException("ClipboardSetFiles failed.");
            });
        }

        private static ClipboardBackup CaptureClipboardBackup()
        {
            var bak = new ClipboardBackup();
            // First check text reliably via native OpenClipboard (immune to WinForms silent CLIPBRD_E_CANT_OPEN)
            var existingText = ClipboardGetText();
            if (!string.IsNullOrEmpty(existingText))
            {
                bak.HasText = true;
                bak.Text = existingText;
                return bak;
            }
            return RunOnSta(() =>
            {
                for (int i = 0; i < 4; i++)
                {
                    try
                    {
                        if (System.Windows.Forms.Clipboard.ContainsFileDropList())
                        {
                            var col = System.Windows.Forms.Clipboard.GetFileDropList();
                            var arr = new string[col.Count];
                            col.CopyTo(arr, 0);
                            bak.HasFiles = true;
                            bak.Files = arr;
                        }
                        return bak;
                    }
                    catch { Thread.Sleep(20); }
                }
                return bak;
            });
        }

        private static void RestoreClipboardBackup(ClipboardBackup? bak)
        {
            if (bak == null) return;
            try
            {
                if (bak.HasFiles && bak.Files != null && bak.Files.Length > 0)
                {
                    ClipboardSetFiles(bak.Files);
                }
                else if (bak.HasText)
                {
                    ClipboardSetText(bak.Text ?? string.Empty);
                }
            }
            catch { }
        }

        public static void WithUltimateInputGuard(SafetyGuard guard, Action action)
        {
            bool blocked = false;
            if (guard.IsUltimateMode && SafetyGuard.IsElevated)
            {
                try { blocked = BlockInput(true); } catch { blocked = false; }
            }
            try
            {
                action();
            }
            finally
            {
                if (blocked)
                {
                    try { BlockInput(false); } catch { }
                }
            }
        }

        public static List<object> ListMonitors()
        {
            var screens = System.Windows.Forms.Screen.AllScreens;
            var list = new List<object>(screens.Length);
            for (int i = 0; i < screens.Length; i++)
            {
                var s = screens[i];
                list.Add(new
                {
                    index = i,
                    deviceName = s.DeviceName,
                    isPrimary = s.Primary,
                    bounds = new { x = s.Bounds.X, y = s.Bounds.Y, width = s.Bounds.Width, height = s.Bounds.Height },
                    workingArea = new { x = s.WorkingArea.X, y = s.WorkingArea.Y, width = s.WorkingArea.Width, height = s.WorkingArea.Height }
                });
            }
            return list;
        }

        public static object MoveResizeWindow(IntPtr hwnd, int x, int y, int width, int height)
        {
            if (!IsWindow(hwnd)) throw new CuaException("WINDOW_NOT_FOUND", $"Window {hwnd.ToInt64()} does not exist.");
            if (IsIconic(hwnd)) ShowWindowAsync(hwnd, SW_RESTORE);
            width = Math.Max(120, width);
            height = Math.Max(80, height);
            SetWindowPos(hwnd, IntPtr.Zero, x, y, width, height, SWP_NOZORDER | SWP_NOACTIVATE);
            GetWindowRect(hwnd, out var r);
            return new { ok = true, hwnd = hwnd.ToInt64(), rect = new { x = r.Left, y = r.Top, width = r.Right - r.Left, height = r.Bottom - r.Top } };
        }

        public static object MoveWindowToMonitor(IntPtr hwnd, int monitorIndex, string? snap = null)
        {
            if (!IsWindow(hwnd)) throw new CuaException("WINDOW_NOT_FOUND", $"Window {hwnd.ToInt64()} does not exist.");
            var screens = System.Windows.Forms.Screen.AllScreens;
            if (screens.Length == 0) throw new CuaException("NO_MONITORS", "No screens detected.");
            int idx = Math.Clamp(monitorIndex, 0, screens.Length - 1);
            var wa = screens[idx].WorkingArea;
            if (IsIconic(hwnd)) ShowWindowAsync(hwnd, SW_RESTORE);
            GetWindowRect(hwnd, out var cur);
            int curW = Math.Clamp(cur.Right - cur.Left, 320, wa.Width);
            int curH = Math.Clamp(cur.Bottom - cur.Top, 240, wa.Height);

            int nx, ny, nw, nh;
            switch ((snap ?? "center").Trim().ToLowerInvariant())
            {
                case "left":
                    nx = wa.Left; ny = wa.Top; nw = wa.Width / 2; nh = wa.Height; break;
                case "right":
                    nx = wa.Left + wa.Width / 2; ny = wa.Top; nw = wa.Width / 2; nh = wa.Height; break;
                case "maximize":
                case "max":
                case "full":
                    nx = wa.Left; ny = wa.Top; nw = wa.Width; nh = wa.Height; break;
                case "keep":
                    nx = wa.Left + Math.Max(0, (wa.Width - curW) / 2);
                    ny = wa.Top + Math.Max(0, (wa.Height - curH) / 2);
                    nw = curW; nh = curH; break;
                default: // center
                    nx = wa.Left + (wa.Width - curW) / 2;
                    ny = wa.Top + (wa.Height - curH) / 2;
                    nw = curW; nh = curH; break;
            }
            SetWindowPos(hwnd, IntPtr.Zero, nx, ny, nw, nh, SWP_NOZORDER | SWP_NOACTIVATE);
            GetWindowRect(hwnd, out var after);
            return new
            {
                ok = true,
                hwnd = hwnd.ToInt64(),
                monitorIndex = idx,
                snap = snap ?? "center",
                rect = new { x = after.Left, y = after.Top, width = after.Right - after.Left, height = after.Bottom - after.Top }
            };
        }

        public static object LaunchProcess(string fileName, string? arguments, string? workingDir, bool stripElectronRunAsNode = true, bool enableAccessibility = false, SafetyGuard? guard = null)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                throw new CuaException("INVALID_ARGUMENT", "fileName is required.");
            guard?.EnsureLaunchAllowed(fileName.Trim());
            var finalArgs = arguments ?? string.Empty;
            if (enableAccessibility && !finalArgs.Contains("--force-renderer-accessibility", StringComparison.OrdinalIgnoreCase))
            {
                finalArgs = string.IsNullOrWhiteSpace(finalArgs)
                    ? "--force-renderer-accessibility"
                    : finalArgs + " --force-renderer-accessibility";
            }
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = fileName.Trim(),
                Arguments = finalArgs,
                WorkingDirectory = string.IsNullOrWhiteSpace(workingDir) ? Environment.CurrentDirectory : workingDir.Trim(),
                UseShellExecute = !stripElectronRunAsNode
            };
            if (stripElectronRunAsNode)
            {
                psi.Environment.Remove("ELECTRON_RUN_AS_NODE");
            }
            var proc = System.Diagnostics.Process.Start(psi);
            if (proc == null)
                throw new CuaException("LAUNCH_FAILED", $"Failed to launch '{fileName}'.");
            return new { ok = true, pid = proc.Id, processName = SafetyGuard.NormalizeProcessName(proc.ProcessName), fileName, enableAccessibility };
        }

        // --- Single-Screen Zero-VM Invisible Parallel Workspace (Ghost Mode) ---

        private sealed class GhostWindowBackup
        {
            public long Hwnd { get; init; }
            public int OriginalExStyle { get; init; }
            public string Title { get; init; } = string.Empty;
            public string ProcessName { get; init; } = string.Empty;
            public long EnteredAtTick { get; init; }
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, GhostWindowBackup> _ghostWindows = new();

        /// <summary>
        /// Zero-VM single-screen invisible parallel workspace:
        /// Applies WS_EX_LAYERED (alpha=1, 0.4% opacity = invisible) + WS_EX_TRANSPARENT (mouse click-through) + WS_EX_NOACTIVATE
        /// while DWM keeps compositing at 60 FPS so WGC GPU capture & UIA3/Win32 background automation keep working!
        /// </summary>
        public static object EnterGhostMode(IntPtr hwnd, byte alpha = 1, bool clickThrough = true)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
                throw new CuaException("WINDOW_NOT_FOUND", $"Window {hwnd.ToInt64()} does not exist.");
            if (IsIconic(hwnd)) ShowWindowAsync(hwnd, SW_RESTORE);

            long key = hwnd.ToInt64();
            int origEx = GetWindowLongW(hwnd, GWL_EXSTYLE);
            _ghostWindows.TryAdd(key, new GhostWindowBackup
            {
                Hwnd = key,
                OriginalExStyle = origEx,
                Title = GetWindowTitleFast(hwnd),
                ProcessName = SafetyGuard.GetProcessNameForWindow(hwnd),
                EnteredAtTick = Environment.TickCount64
            });

            int newEx = origEx | WS_EX_LAYERED | WS_EX_NOACTIVATE | (clickThrough ? WS_EX_TRANSPARENT : 0);
            SetWindowLongW(hwnd, GWL_EXSTYLE, newEx);
            byte clampedAlpha = Math.Clamp(alpha, (byte)1, (byte)255);
            SetLayeredWindowAttributes(hwnd, 0, clampedAlpha, LWA_ALPHA);
            SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);

            return new
            {
                ok = true,
                hwnd = key,
                ghostMode = true,
                alpha = clampedAlpha,
                clickThrough,
                title = GetWindowTitleFast(hwnd),
                activeGhostCount = _ghostWindows.Count
            };
        }

        public static object ExitGhostMode(IntPtr hwnd)
        {
            long key = hwnd.ToInt64();
            if (!_ghostWindows.TryRemove(key, out var bak))
            {
                return new { ok = true, hwnd = key, restored = false, reason = "not_in_ghost_mode" };
            }
            if (IsWindow(hwnd))
            {
                SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA);
                SetWindowLongW(hwnd, GWL_EXSTYLE, bak.OriginalExStyle);
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }
            return new { ok = true, hwnd = key, restored = true, title = bak.Title, activeGhostCount = _ghostWindows.Count };
        }

        public static int RestoreAllGhostWindows()
        {
            int count = 0;
            foreach (var key in _ghostWindows.Keys.ToArray())
            {
                if (_ghostWindows.TryRemove(key, out var bak))
                {
                    var h = new IntPtr(key);
                    if (IsWindow(h))
                    {
                        try
                        {
                            SetLayeredWindowAttributes(h, 0, 255, LWA_ALPHA);
                            SetWindowLongW(h, GWL_EXSTYLE, bak.OriginalExStyle);
                            SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                            count++;
                        }
                        catch { }
                    }
                }
            }
            return count;
        }

        public static List<object> ListGhostWindows()
        {
            var list = new List<object>();
            foreach (var kv in _ghostWindows)
            {
                var h = new IntPtr(kv.Key);
                if (!IsWindow(h)) { _ghostWindows.TryRemove(kv.Key, out _); continue; }
                list.Add(new { hwnd = kv.Key, title = kv.Value.Title, processName = kv.Value.ProcessName });
            }
            return list;
        }

        /// <summary>
        /// Wakes Chromium / Electron / WebView2 lazy Accessibility Tree by sending WM_GETOBJECT(OBJID_CLIENT)
        /// to Chrome_RenderWidgetHostHWND children. Solves empty UIA trees on Chrome, Edge, VS Code, Feishu, DingTalk, Notion.
        /// </summary>
        public static bool WakeChromiumAccessibility(IntPtr rootHwnd)
        {
            if (rootHwnd == IntPtr.Zero || !IsWindow(rootHwnd)) return false;
            var cls = GetWindowClassFast(rootHwnd);
            bool looksChromium = cls.StartsWith("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase) ||
                                 cls.Contains("WebView", StringComparison.OrdinalIgnoreCase);
            bool woke = false;
            EnumChildWindows(rootHwnd, (child, _) =>
            {
                var cCls = GetWindowClassFast(child);
                if (cCls.StartsWith("Chrome_RenderWidgetHost", StringComparison.OrdinalIgnoreCase) ||
                    cCls.Contains("WebView", StringComparison.OrdinalIgnoreCase))
                {
                    SendMessageTimeout(child, WM_GETOBJECT, IntPtr.Zero, new IntPtr(OBJID_CLIENT), SMTO_ABORTIFHUNG | SMTO_ERRORONEXIT, 120, out _);
                    woke = true;
                }
                return true;
            }, IntPtr.Zero);
            if (!woke && looksChromium)
            {
                SendMessageTimeout(rootHwnd, WM_GETOBJECT, IntPtr.Zero, new IntPtr(OBJID_CLIENT), SMTO_ABORTIFHUNG | SMTO_ERRORONEXIT, 120, out _);
                woke = true;
            }
            return woke;
        }

        public static IntPtr GetRootWindowAtPoint(int x, int y)
        {
            var under = WindowFromPoint(new POINT { X = x, Y = y });
            return under != IntPtr.Zero ? SafetyGuard.GetRootWindow(under) : IntPtr.Zero;
        }

        public static (int x, int y, IntPtr rootHwnd) GetCursorScreenAndWindow()
        {
            if (!GetCursorPos(out var pt)) return (0, 0, IntPtr.Zero);
            var under = WindowFromPoint(pt);
            var root = under != IntPtr.Zero ? SafetyGuard.GetRootWindow(under) : IntPtr.Zero;
            return (pt.X, pt.Y, root);
        }

        public static List<object> ListProcesses(string? filter)
        {
            var q = (filter ?? string.Empty).Trim().ToLowerInvariant();
            var list = new List<object>();
            foreach (var p in System.Diagnostics.Process.GetProcesses())
            {
                try
                {
                    var name = SafetyGuard.NormalizeProcessName(p.ProcessName);
                    if (!string.IsNullOrEmpty(q) && !name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                        !(p.MainWindowTitle ?? "").Contains(q, StringComparison.OrdinalIgnoreCase))
                        continue;
                    list.Add(new
                    {
                        pid = p.Id,
                        processName = name,
                        mainWindowHwnd = p.MainWindowHandle.ToInt64(),
                        mainWindowTitle = p.MainWindowTitle ?? string.Empty
                    });
                }
                catch { }
                finally { p.Dispose(); }
            }
            return list.OrderBy(x => ((dynamic)x).processName).ToList();
        }

        public static object KillProcess(int? pid, string? processName, SafetyGuard guard)
        {
            int killed = 0;
            if (pid.HasValue && pid.Value > 0)
            {
                using var p = System.Diagnostics.Process.GetProcessById(pid.Value);
                var norm = SafetyGuard.NormalizeProcessName(p.ProcessName);
                string? exePath = null;
                try { exePath = p.MainModule?.FileName; } catch { }
                guard.EnsureKillAllowed(norm, exePath);
                p.Kill(entireProcessTree: false);
                killed = 1;
            }
            else if (!string.IsNullOrWhiteSpace(processName))
            {
                var norm = SafetyGuard.NormalizeProcessName(processName);
                guard.EnsureKillAllowed(norm, null);
                var shortName = Path.GetFileNameWithoutExtension(norm);
                foreach (var p in System.Diagnostics.Process.GetProcessesByName(shortName))
                {
                    try
                    {
                        string? exePath = null;
                        try { exePath = p.MainModule?.FileName; } catch { }
                        guard.EnsureKillAllowed(norm, exePath);
                        p.Kill(entireProcessTree: false);
                        killed++;
                    }
                    catch (CuaException) { throw; }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            else
            {
                throw new CuaException("INVALID_ARGUMENT", "Either pid or processName is required.");
            }
            return new { ok = true, killed };
        }

        public static void ForceForegroundWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;
            if (GetForegroundWindow() == hwnd) return;
            if (IsIconic(hwnd)) ShowWindowAsync(hwnd, SW_RESTORE);

            var fg = GetForegroundWindow();
            uint curTid = GetCurrentThreadId();
            uint fgTid = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
            uint targetTid = GetWindowThreadProcessId(hwnd, out _);

            bool attachedFg = false;
            bool attachedTarget = false;
            try
            {
                if (fgTid != 0 && fgTid != curTid)
                    attachedFg = AttachThreadInput(curTid, fgTid, true);
                if (targetTid != 0 && targetTid != curTid && targetTid != fgTid)
                    attachedTarget = AttachThreadInput(curTid, targetTid, true);

                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attachedTarget) AttachThreadInput(curTid, targetTid, false);
                if (attachedFg) AttachThreadInput(curTid, fgTid, false);
            }
        }

        public static bool BackgroundPasteToEdit(IntPtr controlHwnd, bool clearFirst)
        {
            if (controlHwnd == IntPtr.Zero || !IsWindow(controlHwnd)) return false;
            if (clearFirst)
            {
                SendMessageTimeout(controlHwnd, EM_SETSEL, IntPtr.Zero, new IntPtr(-1), SMTO_ABORTIFHUNG, 300, out _);
            }
            var res = SendMessageTimeout(controlHwnd, WM_PASTE, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 500, out _);
            return res != IntPtr.Zero;
        }

        public static void PasteViaClipboardRestoringFocus(
            IntPtr rootHwnd,
            IntPtr nativeControlHwnd,
            int relX,
            int relY,
            string? text,
            string[]? files,
            bool clearFirst,
            bool restoreClipboard,
            SafetyGuard guard)
        {
            guard.WaitForTypingGapBeforePhysical();
            ClipboardBackup? backup = restoreClipboard ? CaptureClipboardBackup() : null;

            if (files != null && files.Length > 0)
                ClipboardSetFiles(files);
            else
                ClipboardSetText(text ?? string.Empty);

            // Fast-path: pure background WM_PASTE on native Win32/WinForms Edit when pasting text
            if (files == null && nativeControlHwnd != IntPtr.Zero && nativeControlHwnd != rootHwnd && IsWindow(nativeControlHwnd))
            {
                try
                {
                    if (BackgroundPasteToEdit(nativeControlHwnd, clearFirst))
                    {
                        if (restoreClipboard && backup != null)
                        {
                            Thread.Sleep(40);
                            RestoreClipboardBackup(backup);
                        }
                        return;
                    }
                }
                catch { }
            }

            var prevFg = GetForegroundWindow();
            GetCursorPos(out var origPos);
            try
            {
                ForceForegroundWindow(rootHwnd);
                Thread.Sleep(35);
                if (relX >= 0 && relY >= 0 && GetWindowRect(rootHwnd, out var wRect))
                {
                    SetCursorPos(wRect.Left + relX, wRect.Top + relY);
                    mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                    mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                    SetCursorPos(origPos.X, origPos.Y);
                    Thread.Sleep(25);
                }

                if (clearFirst)
                {
                    SendInputHotkey(new List<ushort> { VK_CONTROL }, (ushort)'A');
                    Thread.Sleep(15);
                    SendInputHotkey(new List<ushort>(), 0x08);
                    Thread.Sleep(15);
                }

                SendInputHotkey(new List<ushort> { VK_CONTROL }, (ushort)'V');
                Thread.Sleep(90);
                guard.RefreshInputBaseline();
            }
            finally
            {
                SetCursorPos(origPos.X, origPos.Y);
                if (prevFg != IntPtr.Zero && prevFg != rootHwnd && IsWindow(prevFg))
                {
                    ForceForegroundWindow(prevFg);
                }
                if (restoreClipboard && backup != null)
                {
                    Thread.Sleep(60);
                    RestoreClipboardBackup(backup);
                }
            }
        }

        public static void PerformWindowAction(IntPtr hwnd, string action)
        {
            switch (action.ToLowerInvariant())
            {
                case "minimize":
                    ShowWindowAsync(hwnd, SW_MINIMIZE);
                    break;
                case "maximize":
                    ShowWindowAsync(hwnd, SW_MAXIMIZE);
                    break;
                case "restore":
                    ShowWindowAsync(hwnd, SW_RESTORE);
                    break;
                case "close":
                    PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    break;
                case "focus":
                    SetForegroundWindow(hwnd);
                    break;
                default:
                    throw new CuaException("INVALID_ARGUMENT", $"Unsupported window action '{action}'. Use minimize, maximize, restore, focus, or close.");
            }
        }

        public static object CaptureWindowOnly(
            IntPtr hwnd,
            string captureDir,
            int? regionX,
            int? regionY,
            int? regionW,
            int? regionH,
            int maxWidth,
            bool includeBase64,
            List<NodeSnapshot>? annotateNodes = null)
        {
            if (!IsWindow(hwnd))
            {
                throw new CuaException("WINDOW_NOT_FOUND", $"Window handle {hwnd.ToInt64()} does not exist.");
            }

            if (IsIconic(hwnd))
            {
                throw new CuaException("WINDOW_MINIMIZED", "Cannot capture a minimized window. Call win.windowAction('restore') first.");
            }

            if (!GetWindowRect(hwnd, out var rect))
            {
                throw new CuaException("CAPTURE_FAILED", "GetWindowRect failed.");
            }

            int fullW = Math.Max(1, rect.Right - rect.Left);
            int fullH = Math.Max(1, rect.Bottom - rect.Top);

            using var fullBmp = new Bitmap(fullW, fullH, PixelFormat.Format32bppArgb);
            string method = "PrintWindow(PW_RENDERFULLCONTENT)";
            bool ok = false;

            using (var g = Graphics.FromImage(fullBmp))
            {
                var hdc = g.GetHdc();
                try
                {
                    ok = PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT);
                }
                finally
                {
                    g.ReleaseHdc(hdc);
                }
            }

            if (!ok || IsMostlyEmptyFast(fullBmp))
            {
                method = "PrintWindow(default)";
                using (var g = Graphics.FromImage(fullBmp))
                {
                    var hdc = g.GetHdc();
                    try
                    {
                        ok = PrintWindow(hwnd, hdc, 0);
                    }
                    finally
                    {
                        g.ReleaseHdc(hdc);
                    }
                }
            }

            if (!ok || IsMostlyEmptyFast(fullBmp))
            {
                method = "WindowRectCopy";
                using var g = Graphics.FromImage(fullBmp);
                g.CopyFromScreen(rect.Left, rect.Top, 0, 0, new Size(fullW, fullH), CopyPixelOperation.SourceCopy);
            }

            int cropX = Math.Clamp(regionX ?? 0, 0, fullW - 1);
            int cropY = Math.Clamp(regionY ?? 0, 0, fullH - 1);
            int cropW = Math.Clamp(regionW ?? (fullW - cropX), 1, fullW - cropX);
            int cropH = Math.Clamp(regionH ?? (fullH - cropY), 1, fullH - cropY);

            Bitmap workingBmp = fullBmp;
            bool ownsWorking = false;
            if (cropX != 0 || cropY != 0 || cropW != fullW || cropH != fullH)
            {
                workingBmp = fullBmp.Clone(new Rectangle(cropX, cropY, cropW, cropH), PixelFormat.Format32bppArgb);
                ownsWorking = true;
            }

            Bitmap finalBmp = workingBmp;
            bool ownsFinal = false;
            try
            {
                double scale = 1.0;
                if (maxWidth > 0 && workingBmp.Width > maxWidth)
                {
                    int targetW = maxWidth;
                    int targetH = Math.Max(1, (int)Math.Round(workingBmp.Height * (targetW / (double)workingBmp.Width)));
                    scale = targetW / (double)workingBmp.Width;
                    finalBmp = new Bitmap(targetW, targetH, PixelFormat.Format32bppArgb);
                    ownsFinal = true;
                    using var g = Graphics.FromImage(finalBmp);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(workingBmp, 0, 0, targetW, targetH);
                }

                // Set-of-Mark (SoM) auto-annotation overlay when requested
                var annotatedList = new List<object>();
                if (annotateNodes != null && annotateNodes.Count > 0)
                {
                    if (!ownsFinal)
                    {
                        finalBmp = new Bitmap(workingBmp);
                        ownsFinal = true;
                    }
                    using var g = Graphics.FromImage(finalBmp);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    using var font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
                    var palette = new[]
                    {
                        Color.FromArgb(235, 14, 165, 233),
                        Color.FromArgb(235, 16, 185, 129),
                        Color.FromArgb(235, 168, 85, 247),
                        Color.FromArgb(235, 249, 115, 22),
                        Color.FromArgb(235, 236, 72, 153)
                    };
                    int idx = 0;
                    foreach (var n in annotateNodes)
                    {
                        if (n.IsOffscreen || n.Rect.Width < 8 || n.Rect.Height < 8) continue;
                        int nx = (int)Math.Round((n.Rect.X - cropX) * scale);
                        int ny = (int)Math.Round((n.Rect.Y - cropY) * scale);
                        int nw = (int)Math.Round(n.Rect.Width * scale);
                        int nh = (int)Math.Round(n.Rect.Height * scale);
                        if (nx + nw < 0 || ny + nh < 0 || nx > finalBmp.Width || ny > finalBmp.Height) continue;

                        var col = palette[idx++ % palette.Length];
                        using var pen = new Pen(col, 1.8f);
                        g.DrawRectangle(pen, nx, ny, nw, nh);

                        string tag = $"#{n.Id}";
                        var sz = g.MeasureString(tag, font);
                        int tw = (int)Math.Ceiling(sz.Width) + 6;
                        int th = (int)Math.Ceiling(sz.Height) + 2;
                        int tx = Math.Clamp(nx, 0, Math.Max(0, finalBmp.Width - tw));
                        int ty = Math.Clamp(ny - th, 0, Math.Max(0, finalBmp.Height - th));
                        using var bg = new SolidBrush(col);
                        using var fg = new SolidBrush(Color.White);
                        g.FillRectangle(bg, tx, ty, tw, th);
                        g.DrawString(tag, font, fg, tx + 3, ty + 1);

                        annotatedList.Add(new { id = n.Id, role = n.Role, name = n.Name, automationId = n.AutomationId });
                        if (annotatedList.Count >= 60) break;
                    }
                }

                Directory.CreateDirectory(captureDir);
                PruneOldCaptures(captureDir, 20);

                var fileName = $"win_{hwnd.ToInt64()}_{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}.png";
                var filePath = Path.Combine(captureDir, fileName);

                using var ms = new MemoryStream();
                finalBmp.Save(ms, ImageFormat.Png);
                var bytes = ms.ToArray();
                File.WriteAllBytes(filePath, bytes);

                return new
                {
                    path = filePath,
                    width = finalBmp.Width,
                    height = finalBmp.Height,
                    windowWidth = fullW,
                    windowHeight = fullH,
                    crop = new { x = cropX, y = cropY, width = cropW, height = cropH },
                    method,
                    annotated = annotateNodes != null,
                    annotatedNodes = annotateNodes != null ? annotatedList : null,
                    bytes = bytes.Length,
                    base64 = includeBase64 ? Convert.ToBase64String(bytes) : null
                };
            }
            finally
            {
                if (ownsFinal) finalBmp.Dispose();
                if (ownsWorking) workingBmp.Dispose();
            }
        }

        private static bool IsMostlyEmptyFast(Bitmap bmp)
        {
            var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int stride = Math.Abs(data.Stride);
                int stepY = Math.Max(1, bmp.Height / 10);
                int stepX = Math.Max(1, bmp.Width / 10);
                byte[] row = new byte[stride];
                int nonZero = 0;
                for (int y = 0; y < bmp.Height; y += stepY)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, stride);
                    for (int x = 0; x < bmp.Width; x += stepX)
                    {
                        int idx = x * 4;
                        if (idx + 3 < row.Length && row[idx + 3] > 0 && (row[idx] > 4 || row[idx + 1] > 4 || row[idx + 2] > 4))
                        {
                            nonZero++;
                            if (nonZero >= 3) return false;
                        }
                    }
                }
                return true;
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }

        public static (int deleted, int remaining, long remainingBytes) PruneOldCaptures(string dir, int keep = 80, long maxBytes = 30L * 1024 * 1024)
        {
            int deleted = 0;
            int remaining = 0;
            long remainingBytes = 0;
            try
            {
                if (!Directory.Exists(dir)) return (0, 0, 0);
                var di = new DirectoryInfo(dir);
                var files = di.GetFiles("win_*.*")
                    .Where(f => f.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                                f.Extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                f.Extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .ToList();

                long accBytes = 0;
                int kept = 0;
                foreach (var f in files)
                {
                    long len = 0;
                    try { len = f.Length; } catch { }
                    bool overCount = kept >= Math.Max(1, keep);
                    bool overBytes = maxBytes > 0 && kept > 0 && (accBytes + len) > maxBytes;
                    if (overCount || overBytes)
                    {
                        try { f.Delete(); deleted++; } catch { }
                    }
                    else
                    {
                        kept++;
                        accBytes += len;
                    }
                }
                remaining = kept;
                remainingBytes = accBytes;
            }
            catch { }
            return (deleted, remaining, remainingBytes);
        }

        public static (int count, long totalBytes) GetCaptureStats(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return (0, 0);
                var di = new DirectoryInfo(dir);
                var files = di.GetFiles("win_*.*");
                long total = 0;
                foreach (var f in files)
                {
                    try { total += f.Length; } catch { }
                }
                return (files.Length, total);
            }
            catch { return (0, 0); }
        }

        private static INPUT MakeKeyInput(ushort vk, uint flags)
        {
            return new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new InputUnion
                {
                    ki = new KEYBDINPUT { wVk = vk, wScan = 0, dwFlags = flags, time = 0, dwExtraInfo = IntPtr.Zero }
                }
            };
        }

        private static INPUT MakeUnicodeInput(char ch, uint flags)
        {
            return new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new InputUnion
                {
                    ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE | flags, time = 0, dwExtraInfo = IntPtr.Zero }
                }
            };
        }

        private static ushort ParseVirtualKey(string key)
        {
            var upper = key.Trim().ToUpperInvariant();
            return upper switch
            {
                "CTRL" or "CONTROL" => VK_CONTROL,
                "SHIFT" => VK_SHIFT,
                "ALT" or "MENU" => VK_MENU,
                "WIN" or "META" or "SUPER" => VK_LWIN,
                "ENTER" or "RETURN" => VK_RETURN,
                "TAB" => 0x09,
                "ESC" or "ESCAPE" => 0x1B,
                "SPACE" => 0x20,
                "BACKSPACE" or "BS" => 0x08,
                "DELETE" or "DEL" => 0x2E,
                "HOME" => 0x24,
                "END" => 0x23,
                "PAGEUP" or "PGUP" => 0x21,
                "PAGEDOWN" or "PGDN" => 0x22,
                "LEFT" => 0x25,
                "UP" => 0x26,
                "RIGHT" => 0x27,
                "DOWN" => 0x28,
                "F1" => 0x70,
                "F2" => 0x71,
                "F3" => 0x72,
                "F4" => 0x73,
                "F5" => 0x74,
                "F6" => 0x75,
                "F7" => 0x76,
                "F8" => 0x77,
                "F9" => 0x78,
                "F10" => 0x79,
                "F11" => 0x7A,
                "F12" => 0x7B,
                _ when upper.Length == 1 && upper[0] >= 'A' && upper[0] <= 'Z' => (ushort)upper[0],
                _ when upper.Length == 1 && upper[0] >= '0' && upper[0] <= '9' => (ushort)upper[0],
                _ => 0
            };
        }

        private static IntPtr MakeLParam(int low, int high)
        {
            return (IntPtr)((high << 16) | (low & 0xFFFF));
        }

        private const uint CWP_SKIPINVISIBLE = 0x0001;
        private const uint CWP_SKIPDISABLED = 0x0002;
        private const uint CWP_SKIPTRANSPARENT = 0x0004;
        private const uint PW_RENDERFULLCONTENT = 0x00000002;
        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private const uint SMTO_ERRORONEXIT = 0x0020;
        private const int DWMWA_CLOAKED = 14;
        private const uint GW_OWNER = 4;
        private const int GWL_STYLE = -16;
        private const int BN_CLICKED = 0;

        private const uint WM_GETTEXT = 0x000D;
        private const uint WM_GETTEXTLENGTH = 0x000E;
        private const uint BM_GETCHECK = 0x00F0;
        private const uint BM_CLICK = 0x00F5;
        private const int BS_TYPEMASK = 0x000F;
        private const int BS_DEFPUSHBUTTON = 0x0001;
        private const int BS_CHECKBOX = 0x0002;
        private const int BS_AUTOCHECKBOX = 0x0003;
        private const int BS_RADIOBUTTON = 0x0004;
        private const int BS_3STATE = 0x0005;
        private const int BS_AUTO3STATE = 0x0006;
        private const int BS_GROUPBOX = 0x0007;
        private const int BS_AUTORADIOBUTTON = 0x0009;
        private const int BS_DEFSPLITBUTTON = 0x000D;
        private const int BS_DEFCOMMANDLINK = 0x000F;
        private const int ES_READONLY = 0x0800;
        private const uint LB_SETCURSEL = 0x0186;
        private const uint LB_FINDSTRINGEXACT = 0x01A2;
        private const int LBN_SELCHANGE = 1;
        private const uint WM_COMMAND = 0x0111;
        private const uint WM_CLOSE = 0x0010;
        private const uint WM_SETTEXT = 0x000C;
        private const uint WM_PASTE = 0x0302;
        private const uint EM_SETSEL = 0x00B1;
        private const uint CF_UNICODETEXT = 13;
        private const uint WM_KEYDOWN = 0x0100;
        private const uint WM_KEYUP = 0x0101;
        private const uint WM_CHAR = 0x0102;
        private const uint WM_MOUSEMOVE = 0x0200;
        private const uint WM_LBUTTONDOWN = 0x0201;
        private const uint WM_LBUTTONUP = 0x0202;
        private const uint WM_LBUTTONDBLCLK = 0x0203;
        private const uint WM_RBUTTONDOWN = 0x0204;
        private const uint WM_RBUTTONUP = 0x0205;
        private const uint WM_RBUTTONDBLCLK = 0x0206;
        private const uint WM_MBUTTONDOWN = 0x0207;
        private const uint WM_MBUTTONUP = 0x0208;
        private const uint WM_MBUTTONDBLCLK = 0x0209;
        private const uint WM_MOUSEWHEEL = 0x020A;

        private const uint MK_LBUTTON = 0x0001;
        private const uint MK_RBUTTON = 0x0002;
        private const uint MK_MBUTTON = 0x0010;

        private const ushort VK_RETURN = 0x0D;
        private const ushort VK_SHIFT = 0x10;
        private const ushort VK_CONTROL = 0x11;
        private const ushort VK_MENU = 0x12;
        private const ushort VK_LWIN = 0x5B;

        private const int SW_MAXIMIZE = 3;
        private const int SW_MINIMIZE = 6;
        private const int SW_RESTORE = 9;

        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint KEYEVENTF_UNICODE = 0x0004;

        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
        private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public InputUnion u;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int GetDlgCtrlID(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr ChildWindowFromPointEx(IntPtr hWndParent, POINT pt, uint uFlags);

        [DllImport("user32.dll", EntryPoint = "PostMessageW", CharSet = CharSet.Unicode)]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeoutStr(IntPtr hWnd, uint Msg, IntPtr wParam, string lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeoutStrOut(IntPtr hWnd, uint Msg, IntPtr wParam, StringBuilder lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

        private delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        [DllImport("user32.dll")]
        private static extern IntPtr GetLastActivePopup(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowEnabled(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowLongW(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLengthW(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

        [DllImport("user32.dll")]
        private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int X, int Y);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll")]
        private static extern bool IsClipboardFormatAvailable(uint format);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetClipboardData(uint uFormat);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("user32.dll")]
        private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_FRAMECHANGED = 0x0020;
        private static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_LAYERED = 0x00080000;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const uint LWA_ALPHA = 0x00000002;
        private const uint WM_GETOBJECT = 0x003D;
        private const int OBJID_CLIENT = -4;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowLongW(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(POINT point);

        [DllImport("user32.dll")]
        private static extern bool BlockInput(bool fBlockIt);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        // =========================================================================
        // WinCUA v6.0 Continuous Physical Gestures + Per-Monitor DPI Zero-Drift
        // =========================================================================

        public static double GetWindowDpiScale(IntPtr hwnd)
        {
            try
            {
                uint dpi = hwnd != IntPtr.Zero ? GetDpiForWindow(hwnd) : 96;
                if (dpi >= 96) return Math.Round(dpi / 96.0, 3);
            }
            catch { }
            return 1.0;
        }

        private static (int ax, int ay) ToAbsoluteScreenCoords(int screenX, int screenY)
        {
            var vs = System.Windows.Forms.SystemInformation.VirtualScreen;
            int vw = Math.Max(1, vs.Width - 1);
            int vh = Math.Max(1, vs.Height - 1);
            int ax = (int)Math.Round(((screenX - vs.Left) * 65535.0) / vw);
            int ay = (int)Math.Round(((screenY - vs.Top) * 65535.0) / vh);
            return (Math.Clamp(ax, 0, 65535), Math.Clamp(ay, 0, 65535));
        }

        private static void SendMouseMoveAbsolute(int screenX, int screenY)
        {
            var (ax, ay) = ToAbsoluteScreenCoords(screenX, screenY);
            var inp = new INPUT[]
            {
                new INPUT
                {
                    type = INPUT_MOUSE,
                    u = new InputUnion
                    {
                        mi = new MOUSEINPUT
                        {
                            dx = ax,
                            dy = ay,
                            dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
                        }
                    }
                }
            };
            SendInput(1, inp, Marshal.SizeOf<INPUT>());
        }

        private static uint ButtonFlags(string button, bool down)
        {
            var b = (button ?? "left").Trim().ToLowerInvariant();
            return b switch
            {
                "right" => down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP,
                "middle" => down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP,
                _ => down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP
            };
        }

        public static object HoverScreen(int screenX, int screenY, int durationMs = 0, CancellationToken ct = default)
        {
            SendMouseMoveAbsolute(screenX, screenY);
            SetCursorPos(screenX, screenY);
            if (durationMs > 0)
            {
                int rem = Math.Clamp(durationMs, 1, 15000);
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < rem && !ct.IsCancellationRequested)
                    Thread.Sleep(Math.Min(15, rem - (int)sw.ElapsedMilliseconds));
            }
            return new { ok = true, x = screenX, y = screenY, durationMs };
        }

        public static object MouseDownScreen(int screenX, int screenY, string button = "left")
        {
            SendMouseMoveAbsolute(screenX, screenY);
            SetCursorPos(screenX, screenY);
            var inp = new INPUT[]
            {
                new INPUT
                {
                    type = INPUT_MOUSE,
                    u = new InputUnion { mi = new MOUSEINPUT { dwFlags = ButtonFlags(button, down: true) } }
                }
            };
            SendInput(1, inp, Marshal.SizeOf<INPUT>());
            return new { ok = true, x = screenX, y = screenY, button, state = "down" };
        }

        public static object MouseUpScreen(int screenX, int screenY, string button = "left")
        {
            SendMouseMoveAbsolute(screenX, screenY);
            SetCursorPos(screenX, screenY);
            var inp = new INPUT[]
            {
                new INPUT
                {
                    type = INPUT_MOUSE,
                    u = new InputUnion { mi = new MOUSEINPUT { dwFlags = ButtonFlags(button, down: false) } }
                }
            };
            SendInput(1, inp, Marshal.SizeOf<INPUT>());
            return new { ok = true, x = screenX, y = screenY, button, state = "up" };
        }

        public static object DragPathScreen(
            List<(int x, int y)> points,
            string button = "left",
            int stepsPerSegment = 14,
            int durationMs = 240,
            CancellationToken ct = default)
        {
            if (points == null || points.Count < 2)
                throw new CuaException("INVALID_ARGUMENT", "drag_path requires at least 2 points.");

            int segSteps = Math.Clamp(stepsPerSegment, 2, 120);
            int totalSteps = (points.Count - 1) * segSteps;
            double delayPerStep = durationMs > 0 ? Math.Max(0.0, (double)durationMs / Math.Max(1, totalSteps)) : 0.0;

            var start = points[0];
            MouseDownScreen(start.x, start.y, button);
            bool released = false;
            try
            {
                if (delayPerStep >= 1.0) Thread.Sleep(Math.Min(25, (int)Math.Ceiling(delayPerStep)));
                for (int s = 0; s < points.Count - 1; s++)
                {
                    var p0 = points[s];
                    var p1 = points[s + 1];
                    for (int k = 1; k <= segSteps; k++)
                    {
                        if (ct.IsCancellationRequested) break;
                        double t = (double)k / segSteps;
                        // Smoothstep easing for natural UI/canvas drag
                        double ease = t * t * (3.0 - 2.0 * t);
                        int cx = (int)Math.Round(p0.x + (p1.x - p0.x) * ease);
                        int cy = (int)Math.Round(p0.y + (p1.y - p0.y) * ease);
                        SendMouseMoveAbsolute(cx, cy);
                        if (delayPerStep >= 1.0) Thread.Sleep((int)Math.Round(delayPerStep));
                    }
                    if (ct.IsCancellationRequested) break;
                }
                var end = points[^1];
                MouseUpScreen(end.x, end.y, button);
                released = true;
                return new
                {
                    ok = true,
                    button,
                    pointCount = points.Count,
                    from = new { x = start.x, y = start.y },
                    to = new { x = end.x, y = end.y },
                    totalSteps
                };
            }
            finally
            {
                if (!released)
                {
                    try { var end = points[^1]; MouseUpScreen(end.x, end.y, button); } catch { }
                }
            }
        }

        public static ushort ResolveVirtualKey(string keyName)
        {
            var k = (keyName ?? "").Trim().ToLowerInvariant();
            return k switch
            {
                "ctrl" or "control" => 0x11,
                "shift" => 0x10,
                "alt" or "menu" => 0x12,
                "win" or "lwin" or "meta" => 0x5B,
                "space" or "spacebar" => 0x20,
                "enter" or "return" => 0x0D,
                "esc" or "escape" => 0x1B,
                "tab" => 0x09,
                "backspace" or "back" => 0x08,
                "delete" or "del" => 0x2E,
                "up" => 0x26,
                "down" => 0x28,
                "left" => 0x25,
                "right" => 0x27,
                "home" => 0x24,
                "end" => 0x23,
                "pageup" or "pgup" => 0x21,
                "pagedown" or "pgdn" => 0x22,
                "f1" => 0x70, "f2" => 0x71, "f3" => 0x72, "f4" => 0x73,
                "f5" => 0x74, "f6" => 0x75, "f7" => 0x76, "f8" => 0x77,
                "f9" => 0x78, "f10" => 0x79, "f11" => 0x7A, "f12" => 0x7B,
                _ => k.Length == 1 && char.IsLetterOrDigit(k[0]) ? (ushort)char.ToUpperInvariant(k[0]) : (ushort)0
            };
        }

        public static object KeyStateAction(string keyName, bool down)
        {
            ushort vk = ResolveVirtualKey(keyName);
            if (vk == 0) throw new CuaException("INVALID_ARGUMENT", $"Unsupported key name: '{keyName}'");
            var inp = new INPUT[]
            {
                new INPUT
                {
                    type = INPUT_KEYBOARD,
                    u = new InputUnion
                    {
                        ki = new KEYBDINPUT
                        {
                            wVk = vk,
                            dwFlags = down ? 0u : KEYEVENTF_KEYUP
                        }
                    }
                }
            };
            SendInput(1, inp, Marshal.SizeOf<INPUT>());
            return new { ok = true, key = keyName, vk, state = down ? "down" : "up" };
        }

        public static object HoldKeyAction(string keyName, int durationMs = 300, CancellationToken ct = default)
        {
            KeyStateAction(keyName, down: true);
            try
            {
                int ms = Math.Clamp(durationMs, 10, 15000);
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < ms && !ct.IsCancellationRequested)
                    Thread.Sleep(Math.Min(15, ms - (int)sw.ElapsedMilliseconds));
            }
            finally
            {
                try { KeyStateAction(keyName, down: false); } catch { }
            }
            return new { ok = true, key = keyName, durationMs };
        }

        public static object ZoomAtScreen(int screenX, int screenY, int deltaSteps = 2)
        {
            SendMouseMoveAbsolute(screenX, screenY);
            SetCursorPos(screenX, screenY);
            KeyStateAction("ctrl", down: true);
            try
            {
                int wheel = Math.Clamp(deltaSteps, -20, 20) * 120;
                var inp = new INPUT[]
                {
                    new INPUT
                    {
                        type = INPUT_MOUSE,
                        u = new InputUnion
                        {
                            mi = new MOUSEINPUT
                            {
                                mouseData = unchecked((uint)wheel),
                                dwFlags = MOUSEEVENTF_WHEEL
                            }
                        }
                    }
                };
                SendInput(1, inp, Marshal.SizeOf<INPUT>());
            }
            finally
            {
                try { KeyStateAction("ctrl", down: false); } catch { }
            }
            return new { ok = true, x = screenX, y = screenY, deltaSteps };
        }

        private const uint INPUT_MOUSE = 0;
        private const uint MOUSEEVENTF_MOVE = 0x0001;
        private const uint MOUSEEVENTF_WHEEL = 0x0800;
        private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
        private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    }
}

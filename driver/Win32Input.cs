using System;
using System.Collections.Generic;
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

        public static bool BackgroundButtonClick(IntPtr controlHwnd)
        {
            if (controlHwnd == IntPtr.Zero || !IsWindow(controlHwnd)) return false;
            var res = SendMessageTimeout(controlHwnd, BM_CLICK, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 500, out _);
            return res != IntPtr.Zero;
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

        public static void BackgroundClick(IntPtr rootHwnd, int relX, int relY, string button = "left", int clicks = 1)
        {
            var target = ResolveChildAtWindowRelativePoint(rootHwnd, relX, relY, out var cx, out var cy);
            var lParam = MakeLParam(cx, cy);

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

            PostMessage(target, WM_MOUSEMOVE, IntPtr.Zero, lParam);
            for (int i = 0; i < Math.Max(1, clicks); i++)
            {
                if (i == 1)
                {
                    PostMessage(target, dblMsg, (IntPtr)wParam, lParam);
                }
                else
                {
                    PostMessage(target, downMsg, (IntPtr)wParam, lParam);
                }
                Thread.Sleep(2);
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

        public static bool BackgroundSetText(IntPtr targetHwnd, string text)
        {
            if (targetHwnd == IntPtr.Zero) return false;
            var res = SendMessageTimeoutStr(targetHwnd, WM_SETTEXT, IntPtr.Zero, text ?? string.Empty, SMTO_ABORTIFHUNG, 1200, out _);
            return res != IntPtr.Zero;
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
            try
            {
                SetForegroundWindow(rootHwnd);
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
                    SetForegroundWindow(prevFg);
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

        private static void PruneOldCaptures(string dir, int keep)
        {
            try
            {
                var files = new DirectoryInfo(dir).GetFiles("win_*.png")
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Skip(keep)
                    .ToList();
                foreach (var f in files)
                {
                    try { f.Delete(); } catch { }
                }
            }
            catch { }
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

        private const uint BM_CLICK = 0x00F5;
        private const uint LB_SETCURSEL = 0x0186;
        private const uint LB_FINDSTRINGEXACT = 0x01A2;
        private const int LBN_SELCHANGE = 1;
        private const uint WM_COMMAND = 0x0111;
        private const uint WM_CLOSE = 0x0010;
        private const uint WM_SETTEXT = 0x000C;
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

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeoutStr(IntPtr hWnd, uint Msg, IntPtr wParam, string lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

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
        private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    }
}

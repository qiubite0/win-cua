using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace WinCuaDriver
{
    public sealed class OcrWordItem
    {
        public string Text { get; init; } = string.Empty;
        public int X { get; init; }
        public int Y { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public int CenterX => X + Width / 2;
        public int CenterY => Y + Height / 2;
    }

    public sealed class OcrLineItem
    {
        public string Text { get; init; } = string.Empty;
        public int X { get; init; }
        public int Y { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public int CenterX => X + Width / 2;
        public int CenterY => Y + Height / 2;
        public List<OcrWordItem> Words { get; init; } = new();
    }

    public sealed class NativeOcrResult
    {
        public bool Ok { get; init; }
        public string Engine { get; init; } = "WinRT.NativeOcr";
        public string Language { get; init; } = "user-profile";
        public string Text { get; init; } = string.Empty;
        public List<OcrLineItem> Lines { get; init; } = new();
        public long ElapsedMs { get; init; }
        public string? Error { get; init; }
    }

    /// <summary>
    /// WinCUA v6.0 Zero-Dependency In-Process WinRT OCR Engine (Windows.Media.Ocr via raw COM ABI).
    /// - Zero NuGet packages, zero PowerShell spawn, zero disk PNG files.
    /// - Operates directly over warm in-memory BGRA frames from StreamEngine / GpuCaptureEngine / PrintWindow (~20-45ms).
    /// - Powers instant click_text / wait_text / act Tier-4 text grounding on zero-UIA apps (WeChat 4.0 Qt, CAD, Canvas, RDP).
    /// </summary>
    public sealed unsafe class NativeOcrEngine : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct WinRtRect
        {
            public float X;
            public float Y;
            public float Width;
            public float Height;
        }

        private static readonly Guid IID_IBufferFactory = new("71af914d-c10f-484b-bc50-14bc623b3a27");
        private static readonly Guid IID_IBuffer = new("905a0fe0-bc53-11df-8c49-001e4fc686da");
        private static readonly Guid IID_IBufferByteAccess = new("905a0fef-bc53-11df-8c49-001e4fc686da");
        private static readonly Guid IID_ISoftwareBitmapStatics = new("df0385db-672f-4a9d-806e-c2442f343e86");
        private static readonly Guid IID_IOcrEngineStatics = new("5bffa85a-3384-3540-9940-699120d428a8");
        private static readonly Guid IID_ILanguageFactory = new("9b0252ac-0c27-44f8-b792-9793fb66c63e");
        private static readonly Guid IID_IAsyncInfo = new("00000036-0000-0000-c000-000000000046");
        private static readonly Guid IID_IClosable = new("30d5a829-7fa4-4026-83bb-d75bae4ea99e");

        private const int BitmapPixelFormat_Bgra8 = 87;
        private const int BitmapAlphaMode_Ignore = 2;

        [DllImport("combase.dll", ExactSpelling = true)]
        private static extern int RoInitialize(int initType);

        [DllImport("combase.dll", ExactSpelling = true)]
        private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string sourceString, uint length, out IntPtr hstring);

        [DllImport("combase.dll", ExactSpelling = true)]
        private static extern int WindowsDeleteString(IntPtr hstring);

        [DllImport("combase.dll", ExactSpelling = true)]
        private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

        [DllImport("combase.dll", ExactSpelling = true)]
        private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

        private readonly object _lock = new();
        private IntPtr _bufferFactory;
        private IntPtr _bmpStatics;
        private IntPtr _ocrStatics;
        private IntPtr _langFactory;
        private readonly Dictionary<string, IntPtr> _engines = new(StringComparer.OrdinalIgnoreCase);
        private volatile bool _initAttempted;
        private volatile bool _available;
        private string _initError = string.Empty;
        private volatile bool _disposed;
        private int _inFlightCalls;

        public bool IsAvailable
        {
            get
            {
                EnsureInitialized();
                return _available;
            }
        }

        private void EnsureInitialized()
        {
            if (_disposed || _initAttempted) return;
            lock (_lock)
            {
                if (_disposed || _initAttempted) return;
                try
                {
                    RoInitialize(1); // RO_INIT_MULTITHREADED (ignore RPC_E_CHANGED_MODE)
                    _bufferFactory = GetActivationFactory("Windows.Storage.Streams.Buffer", IID_IBufferFactory);
                    _bmpStatics = GetActivationFactory("Windows.Graphics.Imaging.SoftwareBitmap", IID_ISoftwareBitmapStatics);
                    _ocrStatics = GetActivationFactory("Windows.Media.Ocr.OcrEngine", IID_IOcrEngineStatics);
                    try { _langFactory = GetActivationFactory("Windows.Globalization.Language", IID_ILanguageFactory); } catch { _langFactory = IntPtr.Zero; }
                    _available = _bufferFactory != IntPtr.Zero && _bmpStatics != IntPtr.Zero && _ocrStatics != IntPtr.Zero;
                }
                catch (Exception ex)
                {
                    _available = false;
                    _initError = ex.Message;
                }
                finally
                {
                    _initAttempted = true;
                }
            }
        }

        public NativeOcrResult RecognizeBgra(byte[] bgra, int width, int height, Rectangle? crop = null, string? langTag = null)
        {
            var sw = Stopwatch.StartNew();
            if (_disposed) return new NativeOcrResult { Ok = false, Error = "NativeOcrEngine disposed.", ElapsedMs = 0 };
            Interlocked.Increment(ref _inFlightCalls);
            try
            {
                if (_disposed) return new NativeOcrResult { Ok = false, Error = "NativeOcrEngine disposed.", ElapsedMs = 0 };
                return RecognizeBgraCore(bgra, width, height, crop, langTag, sw);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlightCalls);
            }
        }

        private NativeOcrResult RecognizeBgraCore(byte[] bgra, int width, int height, Rectangle? crop, string? langTag, Stopwatch sw)
        {
            EnsureInitialized();
            if (!_available)
            {
                return new NativeOcrResult { Ok = false, Error = string.IsNullOrEmpty(_initError) ? "WinRT OCR unavailable." : _initError, ElapsedMs = sw.ElapsedMilliseconds };
            }
            if (bgra == null || width <= 0 || height <= 0 || bgra.Length < width * height * 4)
            {
                return new NativeOcrResult { Ok = false, Error = "Invalid BGRA frame buffer.", ElapsedMs = sw.ElapsedMilliseconds };
            }

            int srcX = 0, srcY = 0, srcW = width, srcH = height;
            if (crop.HasValue)
            {
                var r = Rectangle.Intersect(new Rectangle(0, 0, width, height), crop.Value);
                if (r.Width >= 8 && r.Height >= 8)
                {
                    srcX = r.X; srcY = r.Y; srcW = r.Width; srcH = r.Height;
                }
            }

            byte[] workBuf;
            if (srcX == 0 && srcY == 0 && srcW == width && srcH == height)
            {
                workBuf = bgra;
            }
            else
            {
                workBuf = new byte[srcW * srcH * 4];
                int fullStride = width * 4;
                int cropStride = srcW * 4;
                for (int row = 0; row < srcH; row++)
                {
                    Buffer.BlockCopy(bgra, (srcY + row) * fullStride + srcX * 4, workBuf, row * cropStride, cropStride);
                }
            }

            // Downscale if exceeding OcrEngine max dimension (typically 4096)
            double scale = 1.0;
            if (srcW > 3840 || srcH > 3840)
            {
                scale = Math.Min(3840.0 / srcW, 3840.0 / srcH);
                int nw = Math.Max(8, (int)Math.Round(srcW * scale));
                int nh = Math.Max(8, (int)Math.Round(srcH * scale));
                workBuf = ResizeBgraNearest(workBuf, srcW, srcH, nw, nh);
                srcW = nw;
                srcH = nh;
            }

            IntPtr ibuf = IntPtr.Zero;
            IntPtr byteAccess = IntPtr.Zero;
            IntPtr softBmp = IntPtr.Zero;
            IntPtr asyncOp = IntPtr.Zero;
            IntPtr asyncInfo = IntPtr.Zero;
            IntPtr ocrResult = IntPtr.Zero;
            IntPtr linesVec = IntPtr.Zero;

            try
            {
                string resolvedLang;
                IntPtr engine = GetOrCreateEngine(langTag, out resolvedLang);
                if (engine == IntPtr.Zero)
                    return new NativeOcrResult { Ok = false, Error = "Failed to instantiate Windows.Media.Ocr.OcrEngine (no OCR language pack installed).", ElapsedMs = sw.ElapsedMilliseconds };

                uint cap = (uint)workBuf.Length;
                var createBufFn = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)GetVtblSlot(_bufferFactory, 6);
                CheckHr(createBufFn(_bufferFactory, cap, out ibuf), "IBufferFactory.Create");

                var putLenFn = (delegate* unmanaged[Stdcall]<IntPtr, uint, int>)GetVtblSlot(ibuf, 8);
                CheckHr(putLenFn(ibuf, cap), "IBuffer.put_Length");

                byteAccess = ComQueryInterface(ibuf, IID_IBufferByteAccess);
                var getBufPtrFn = (delegate* unmanaged[Stdcall]<IntPtr, out byte*, int>)GetVtblSlot(byteAccess, 3);
                CheckHr(getBufPtrFn(byteAccess, out byte* dstPtr), "IBufferByteAccess.Buffer");
                Marshal.Copy(workBuf, 0, (IntPtr)dstPtr, workBuf.Length);

                // ISoftwareBitmapStatics slot 10: CreateCopyFromBuffer(IBuffer, format, width, height, alphaMode, out bmp)
                var createBmpFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, int, int, int, out IntPtr, int>)GetVtblSlot(_bmpStatics, 10);
                CheckHr(createBmpFn(_bmpStatics, ibuf, BitmapPixelFormat_Bgra8, srcW, srcH, BitmapAlphaMode_Ignore, out softBmp), "SoftwareBitmap.CreateCopyFromBuffer");

                // IOcrEngine slot 6: RecognizeAsync(SoftwareBitmap, out IAsyncOperation<OcrResult>)
                var recFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)GetVtblSlot(engine, 6);
                CheckHr(recFn(engine, softBmp, out asyncOp), "IOcrEngine.RecognizeAsync");

                asyncInfo = ComQueryInterface(asyncOp, IID_IAsyncInfo);
                var getStatusFn = (delegate* unmanaged[Stdcall]<IntPtr, out int, int>)GetVtblSlot(asyncInfo, 7);
                var deadline = Stopwatch.StartNew();
                int status = 0;
                while (deadline.ElapsedMilliseconds < 6000)
                {
                    CheckHr(getStatusFn(asyncInfo, out status), "IAsyncInfo.get_Status");
                    if (status != 0) break; // 0 = Started
                    Thread.Sleep(2);
                }
                if (status != 1) // 1 = Completed
                {
                    if (status == 0)
                    {
                        try
                        {
                            var cancelFn = (delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtblSlot(asyncInfo, 9);
                            cancelFn(asyncInfo);
                            var closeFn = (delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtblSlot(asyncInfo, 10);
                            closeFn(asyncInfo);
                        }
                        catch { }
                    }
                    return new NativeOcrResult { Ok = false, Error = $"WinRT OCR async did not complete (status={status}).", ElapsedMs = sw.ElapsedMilliseconds };
                }

                // IAsyncOperation<OcrResult> slot 8: GetResults(out IOcrResult)
                var getResFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtblSlot(asyncOp, 8);
                CheckHr(getResFn(asyncOp, out ocrResult), "IAsyncOperation<OcrResult>.GetResults");

                // IOcrResult slot 8: get_Text(out HSTRING), slot 6: get_Lines(out IVectorView<OcrLine>)
                var getFullTextFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtblSlot(ocrResult, 8);
                CheckHr(getFullTextFn(ocrResult, out IntPtr fullTextHs), "IOcrResult.get_Text");
                string fullText = ReadAndDeleteHString(fullTextHs);

                var getLinesFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtblSlot(ocrResult, 6);
                CheckHr(getLinesFn(ocrResult, out linesVec), "IOcrResult.get_Lines");

                var getSizeFn = (delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)GetVtblSlot(linesVec, 7);
                var getAtFn = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)GetVtblSlot(linesVec, 6);
                CheckHr(getSizeFn(linesVec, out uint lineCount), "IVectorView<OcrLine>.get_Size");

                double invScale = scale > 0 ? (1.0 / scale) : 1.0;
                var lines = new List<OcrLineItem>((int)lineCount);
                for (uint i = 0; i < lineCount; i++)
                {
                    IntPtr linePtr = IntPtr.Zero;
                    IntPtr wordsVec = IntPtr.Zero;
                    try
                    {
                        CheckHr(getAtFn(linesVec, i, out linePtr), "Lines.GetAt");
                        var getLineTextFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtblSlot(linePtr, 7);
                        CheckHr(getLineTextFn(linePtr, out IntPtr lineHs), "IOcrLine.get_Text");
                        string lineText = ReadAndDeleteHString(lineHs);

                        var getWordsFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtblSlot(linePtr, 6);
                        CheckHr(getWordsFn(linePtr, out wordsVec), "IOcrLine.get_Words");

                        var getWordCountFn = (delegate* unmanaged[Stdcall]<IntPtr, out uint, int>)GetVtblSlot(wordsVec, 7);
                        var getWordAtFn = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)GetVtblSlot(wordsVec, 6);
                        CheckHr(getWordCountFn(wordsVec, out uint wordCount), "Words.get_Size");

                        var words = new List<OcrWordItem>((int)wordCount);
                        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
                        for (uint j = 0; j < wordCount; j++)
                        {
                            IntPtr wordPtr = IntPtr.Zero;
                            try
                            {
                                CheckHr(getWordAtFn(wordsVec, j, out wordPtr), "Words.GetAt");
                                var getRectFn = (delegate* unmanaged[Stdcall]<IntPtr, out WinRtRect, int>)GetVtblSlot(wordPtr, 6);
                                var getWordTextFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtblSlot(wordPtr, 7);
                                CheckHr(getRectFn(wordPtr, out WinRtRect wr), "IOcrWord.get_BoundingRect");
                                CheckHr(getWordTextFn(wordPtr, out IntPtr whs), "IOcrWord.get_Text");
                                string wt = ReadAndDeleteHString(whs);

                                int wx = srcX + (int)Math.Round(wr.X * invScale);
                                int wy = srcY + (int)Math.Round(wr.Y * invScale);
                                int ww = Math.Max(1, (int)Math.Round(wr.Width * invScale));
                                int wh = Math.Max(1, (int)Math.Round(wr.Height * invScale));
                                if (wx < minX) minX = wx;
                                if (wy < minY) minY = wy;
                                if (wx + ww > maxX) maxX = wx + ww;
                                if (wy + wh > maxY) maxY = wy + wh;

                                words.Add(new OcrWordItem { Text = wt, X = wx, Y = wy, Width = ww, Height = wh });
                            }
                            finally
                            {
                                if (wordPtr != IntPtr.Zero) ComRelease(wordPtr);
                            }
                        }

                        if (minX == int.MaxValue) { minX = srcX; minY = srcY; maxX = srcX + 1; maxY = srcY + 1; }
                        lines.Add(new OcrLineItem
                        {
                            Text = lineText,
                            X = minX,
                            Y = minY,
                            Width = Math.Max(1, maxX - minX),
                            Height = Math.Max(1, maxY - minY),
                            Words = words
                        });
                    }
                    finally
                    {
                        if (wordsVec != IntPtr.Zero) ComRelease(wordsVec);
                        if (linePtr != IntPtr.Zero) ComRelease(linePtr);
                    }
                }

                return new NativeOcrResult
                {
                    Ok = true,
                    Language = resolvedLang,
                    Text = fullText,
                    Lines = lines,
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }
            catch (Exception ex)
            {
                return new NativeOcrResult { Ok = false, Error = ex.Message, ElapsedMs = sw.ElapsedMilliseconds };
            }
            finally
            {
                if (linesVec != IntPtr.Zero) ComRelease(linesVec);
                if (ocrResult != IntPtr.Zero) ComRelease(ocrResult);
                if (asyncInfo != IntPtr.Zero) ComRelease(asyncInfo);
                if (asyncOp != IntPtr.Zero) ComRelease(asyncOp);
                if (softBmp != IntPtr.Zero)
                {
                    try
                    {
                        IntPtr closable = ComQueryInterfaceNoThrow(softBmp, IID_IClosable);
                        if (closable != IntPtr.Zero)
                        {
                            var closeFn = (delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtblSlot(closable, 6);
                            closeFn(closable);
                            ComRelease(closable);
                        }
                    }
                    catch { }
                    ComRelease(softBmp);
                }
                if (byteAccess != IntPtr.Zero) ComRelease(byteAccess);
                if (ibuf != IntPtr.Zero) ComRelease(ibuf);
            }
        }

        public static List<OcrLineItem> MatchLines(NativeOcrResult ocr, string query, bool isRegex = false)
        {
            var hits = new List<OcrLineItem>();
            if (!ocr.Ok || string.IsNullOrWhiteSpace(query)) return hits;

            string qTrim = query.Trim();
            string qCompact = Regex.Replace(qTrim, @"[\s_\-]+", "");
            Regex? rx = null;
            if (isRegex)
            {
                try { rx = new Regex(query, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)); }
                catch (ArgumentException ex) { throw new CuaException("INVALID_REGEX", $"Invalid regex pattern '{query}': {ex.Message}"); }
            }

            foreach (var line in ocr.Lines)
            {
                string lt = line.Text ?? string.Empty;
                string ltCompact = Regex.Replace(lt, @"[\s_\-]+", "");
                bool matched;
                try
                {
                    matched = rx != null
                        ? (rx.IsMatch(lt) || rx.IsMatch(ltCompact))
                        : (lt.IndexOf(qTrim, StringComparison.OrdinalIgnoreCase) >= 0
                           || (qCompact.Length > 0 && ltCompact.IndexOf(qCompact, StringComparison.OrdinalIgnoreCase) >= 0));
                }
                catch (RegexMatchTimeoutException)
                {
                    matched = false;
                }

                if (matched)
                {
                    OcrWordItem? tightWord = null;
                    foreach (var w in line.Words)
                    {
                        bool wordHit;
                        try { wordHit = rx != null ? rx.IsMatch(w.Text) : w.Text.IndexOf(qTrim, StringComparison.OrdinalIgnoreCase) >= 0; }
                        catch (RegexMatchTimeoutException) { wordHit = false; }
                        if (wordHit)
                        {
                            tightWord = w;
                            break;
                        }
                    }
                    if (tightWord != null)
                    {
                        hits.Add(new OcrLineItem
                        {
                            Text = tightWord.Text,
                            X = tightWord.X,
                            Y = tightWord.Y,
                            Width = tightWord.Width,
                            Height = tightWord.Height,
                            Words = new List<OcrWordItem> { tightWord }
                        });
                    }
                    else
                    {
                        hits.Add(line);
                    }
                }
            }
            return hits;
        }

        private IntPtr GetOrCreateEngine(string? langTag, out string resolvedLang)
        {
            string key = string.IsNullOrWhiteSpace(langTag) || langTag.Equals("auto", StringComparison.OrdinalIgnoreCase)
                ? "user-profile"
                : langTag.Trim();
            resolvedLang = key;
            lock (_lock)
            {
                if (_engines.TryGetValue(key, out var cached) && cached != IntPtr.Zero)
                    return cached;

                IntPtr eng = IntPtr.Zero;
                if (key != "user-profile" && _langFactory != IntPtr.Zero)
                {
                    eng = TryCreateEngineForTag(key);
                    if (eng != IntPtr.Zero)
                    {
                        _engines[key] = eng;
                        return eng;
                    }
                }
                if (_engines.TryGetValue("user-profile", out var fallbackCached) && fallbackCached != IntPtr.Zero)
                {
                    resolvedLang = "user-profile";
                    return fallbackCached;
                }
                var fromUserFn = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtblSlot(_ocrStatics, 10);
                if (fromUserFn(_ocrStatics, out eng) != 0) eng = IntPtr.Zero;
                if (eng == IntPtr.Zero) { eng = TryCreateEngineForTag("zh-Hans-CN"); if (eng != IntPtr.Zero) resolvedLang = "zh-Hans-CN"; }
                if (eng == IntPtr.Zero) { eng = TryCreateEngineForTag("en-US"); if (eng != IntPtr.Zero) resolvedLang = "en-US"; }
                if (eng != IntPtr.Zero) _engines["user-profile"] = eng;
                return eng;
            }
        }

        private IntPtr TryCreateEngineForTag(string tag)
        {
            if (_langFactory == IntPtr.Zero || _ocrStatics == IntPtr.Zero) return IntPtr.Zero;
            IntPtr hstr = IntPtr.Zero;
            IntPtr langObj = IntPtr.Zero;
            try
            {
                if (WindowsCreateString(tag, (uint)tag.Length, out hstr) != 0) return IntPtr.Zero;
                var createLangFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)GetVtblSlot(_langFactory, 6);
                if (createLangFn(_langFactory, hstr, out langObj) != 0 || langObj == IntPtr.Zero) return IntPtr.Zero;
                var createEngFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)GetVtblSlot(_ocrStatics, 9);
                if (createEngFn(_ocrStatics, langObj, out IntPtr eng) == 0 && eng != IntPtr.Zero)
                    return eng;
                return IntPtr.Zero;
            }
            catch { return IntPtr.Zero; }
            finally
            {
                if (langObj != IntPtr.Zero) ComRelease(langObj);
                if (hstr != IntPtr.Zero) WindowsDeleteString(hstr);
            }
        }

        private static byte[] ResizeBgraNearest(byte[] src, int sw, int sh, int dw, int dh)
        {
            byte[] dst = new byte[dw * dh * 4];
            for (int y = 0; y < dh; y++)
            {
                int sy = Math.Min(sh - 1, (int)((long)y * sh / dh));
                int sRow = sy * sw * 4;
                int dRow = y * dw * 4;
                for (int x = 0; x < dw; x++)
                {
                    int sx = Math.Min(sw - 1, (int)((long)x * sw / dw));
                    int si = sRow + sx * 4;
                    int di = dRow + x * 4;
                    dst[di] = src[si];
                    dst[di + 1] = src[si + 1];
                    dst[di + 2] = src[si + 2];
                    dst[di + 3] = src[si + 3];
                }
            }
            return dst;
        }

        private static IntPtr GetActivationFactory(string className, Guid iid)
        {
            CheckHr(WindowsCreateString(className, (uint)className.Length, out IntPtr hs), "WindowsCreateString");
            try
            {
                Guid g = iid;
                CheckHr(RoGetActivationFactory(hs, ref g, out IntPtr factory), $"RoGetActivationFactory({className})");
                return factory;
            }
            finally
            {
                WindowsDeleteString(hs);
            }
        }

        private static string ReadAndDeleteHString(IntPtr hstring)
        {
            if (hstring == IntPtr.Zero) return string.Empty;
            try
            {
                IntPtr raw = WindowsGetStringRawBuffer(hstring, out uint len);
                if (raw == IntPtr.Zero || len == 0) return string.Empty;
                return Marshal.PtrToStringUni(raw, (int)len) ?? string.Empty;
            }
            finally
            {
                WindowsDeleteString(hstring);
            }
        }

        private static void* GetVtblSlot(IntPtr comPtr, int slot)
        {
            IntPtr vtbl = *(IntPtr*)comPtr;
            return ((void**)vtbl)[slot];
        }

        private static IntPtr ComQueryInterface(IntPtr comPtr, Guid iid)
        {
            Guid g = iid;
            var qi = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, out IntPtr, int>)GetVtblSlot(comPtr, 0);
            CheckHr(qi(comPtr, &g, out IntPtr res), $"QI({iid})");
            return res;
        }

        private static IntPtr ComQueryInterfaceNoThrow(IntPtr comPtr, Guid iid)
        {
            Guid g = iid;
            var qi = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, out IntPtr, int>)GetVtblSlot(comPtr, 0);
            return qi(comPtr, &g, out IntPtr res) == 0 ? res : IntPtr.Zero;
        }

        private static void ComRelease(IntPtr comPtr)
        {
            if (comPtr == IntPtr.Zero) return;
            var rel = (delegate* unmanaged[Stdcall]<IntPtr, uint>)GetVtblSlot(comPtr, 2);
            rel(comPtr);
        }

        private static void CheckHr(int hr, string op)
        {
            if (hr < 0) throw new COMException($"{op} failed with HRESULT 0x{hr:X8}", hr);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _available = false;
            var sw = Stopwatch.StartNew();
            while (Volatile.Read(ref _inFlightCalls) > 0 && sw.ElapsedMilliseconds < 1500)
                Thread.Sleep(5);
            lock (_lock)
            {
                foreach (var eng in _engines.Values)
                    if (eng != IntPtr.Zero) ComRelease(eng);
                _engines.Clear();
                if (_langFactory != IntPtr.Zero) { ComRelease(_langFactory); _langFactory = IntPtr.Zero; }
                if (_ocrStatics != IntPtr.Zero) { ComRelease(_ocrStatics); _ocrStatics = IntPtr.Zero; }
                if (_bmpStatics != IntPtr.Zero) { ComRelease(_bmpStatics); _bmpStatics = IntPtr.Zero; }
                if (_bufferFactory != IntPtr.Zero) { ComRelease(_bufferFactory); _bufferFactory = IntPtr.Zero; }
            }
        }
    }
}

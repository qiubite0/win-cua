using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace WinCuaDriver
{
    public sealed class GpuFrame
    {
        public int Width { get; init; }
        public int Height { get; init; }
        public byte[] Bgra { get; init; } = Array.Empty<byte>();
        public long FrameSeq { get; init; }
        public long CapturedAtTick { get; init; }
        public bool IsFreshGpuFrame { get; init; }
        public long ElapsedMs { get; init; }
        public string Engine { get; init; } = "WGC.D3D11";
    }

    /// <summary>
    /// Zero-dependency native Windows Graphics Capture (WGC) + Direct3D 11 per-HWND GPU capture engine.
    /// - Captures single HWND straight from DWM GPU composition texture even when 100% covered/occluded or Ghost-layered!
    /// - Runs at 60-120 FPS (~1-4ms GPU CopyResource) with zero target UI redraw stall, zero yellow border (Win11), zero cursor.
    /// - Keeps warm per-HWND sessions alive for 8s and auto-disposes on idle or window destroy.
    /// </summary>
    public sealed unsafe class GpuCaptureEngine : IDisposable
    {
        private readonly object _d3dLock = new();
        private IntPtr _d3dDevice;
        private IntPtr _d3dContext;
        private IntPtr _winrtDevice;
        private IntPtr _itemInterop;
        private IntPtr _poolStatics2;
        private bool _initAttempted;
        private bool _available;
        private string _unavailableReason = string.Empty;
        private volatile bool _disposed;

        private readonly ConcurrentDictionary<long, WgcSession> _sessions = new();
        private readonly Timer _gcTimer;

        public bool IsAvailable
        {
            get
            {
                EnsureInitialized();
                return _available;
            }
        }

        public string StatusSummary
        {
            get
            {
                EnsureInitialized();
                return _available ? "WGC.D3D11(Active)" : $"Fallback.PrintWindow({_unavailableReason})";
            }
        }

        public GpuCaptureEngine()
        {
            _gcTimer = new Timer(_ => SweepIdleSessions(), null, 3000, 3000);
        }

        private void EnsureInitialized()
        {
            if (_initAttempted) return;
            lock (_d3dLock)
            {
                if (_initAttempted) return;
                _initAttempted = true;
                try
                {
                    InitCore();
                    _available = true;
                }
                catch (Exception ex)
                {
                    _available = false;
                    _unavailableReason = ex.Message;
                }
            }
        }

        private void InitCore()
        {
            // 1. Create hardware D3D11 device (BGRA support required for WGC)
            uint flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;
            int hr = D3D11CreateDevice(
                IntPtr.Zero, D3D_DRIVER_TYPE_HARDWARE, IntPtr.Zero, flags,
                IntPtr.Zero, 0, D3D11_SDK_VERSION,
                out _d3dDevice, out _, out _d3dContext);
            if (hr < 0 || _d3dDevice == IntPtr.Zero)
            {
                // Fallback to WARP software D3D11 (still works inside headless/RDP VMs!)
                hr = D3D11CreateDevice(
                    IntPtr.Zero, D3D_DRIVER_TYPE_WARP, IntPtr.Zero, flags,
                    IntPtr.Zero, 0, D3D11_SDK_VERSION,
                    out _d3dDevice, out _, out _d3dContext);
                if (hr < 0 || _d3dDevice == IntPtr.Zero)
                    throw new InvalidOperationException($"D3D11CreateDevice failed: 0x{hr:X8}");
            }

            // 2. QI IDXGIDevice and wrap into WinRT IDirect3DDevice
            Guid iidDxgiDev = IID_IDXGIDevice;
            hr = ComQueryInterface(_d3dDevice, ref iidDxgiDev, out IntPtr dxgiDev);
            if (hr < 0 || dxgiDev == IntPtr.Zero)
                throw new InvalidOperationException($"QI IDXGIDevice failed: 0x{hr:X8}");
            try
            {
                hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDev, out _winrtDevice);
                if (hr < 0 || _winrtDevice == IntPtr.Zero)
                    throw new InvalidOperationException($"CreateDirect3D11DeviceFromDXGIDevice failed: 0x{hr:X8}");
            }
            finally
            {
                ComRelease(dxgiDev);
            }

            // 3. Get IGraphicsCaptureItemInterop activation factory
            _itemInterop = GetActivationFactory("Windows.Graphics.Capture.GraphicsCaptureItem", IID_IGraphicsCaptureItemInterop);
            // 4. Get IDirect3D11CaptureFramePoolStatics2 activation factory (CreateFreeThreaded!)
            _poolStatics2 = GetActivationFactory("Windows.Graphics.Capture.Direct3D11CaptureFramePool", IID_IDirect3D11CaptureFramePoolStatics2);
        }

        private static IntPtr GetActivationFactory(string className, Guid iid)
        {
            int hr = WindowsCreateString(className, (uint)className.Length, out IntPtr hstr);
            if (hr < 0) throw new InvalidOperationException($"WindowsCreateString({className}) failed: 0x{hr:X8}");
            try
            {
                Guid g = iid;
                hr = RoGetActivationFactory(hstr, ref g, out IntPtr factory);
                if (hr < 0 || factory == IntPtr.Zero)
                    throw new InvalidOperationException($"RoGetActivationFactory({className}) failed: 0x{hr:X8}");
                return factory;
            }
            finally
            {
                WindowsDeleteString(hstr);
            }
        }

        /// <summary>
        /// Grab the latest GPU frame of a single HWND (even when occluded or in Ghost Mode).
        /// Returns null if WGC is unavailable or target rejects WGC (caller falls back to PrintWindow).
        /// </summary>
        public GpuFrame? TryCaptureWindow(IntPtr hwnd, int waitNewFrameMs = 24)
        {
            if (_disposed || hwnd == IntPtr.Zero || !Win32Input.IsWindow(hwnd) || Win32Input.IsIconic(hwnd))
                return null;
            EnsureInitialized();
            if (!_available) return null;

            long key = hwnd.ToInt64();
            WgcSession? session;
            if (!_sessions.TryGetValue(key, out session) || session.IsBroken)
            {
                if (session != null)
                {
                    _sessions.TryRemove(key, out _);
                    session.Dispose();
                }
                session = CreateSessionForWindow(hwnd);
                if (session == null) return null;
                _sessions[key] = session;
            }

            var frame = session.AcquireLatestFrame(waitNewFrameMs);
            if (frame == null && session.IsBroken)
            {
                if (_sessions.TryRemove(key, out var dead)) dead.Dispose();
            }
            return frame;
        }

        /// <summary>
        /// Capture a full monitor at GPU speed using WGC CreateForMonitor (replaces dxcam with zero Python deps).
        /// </summary>
        public GpuFrame? TryCaptureMonitor(int monitorIndex = 0, int waitNewFrameMs = 60)
        {
            if (_disposed) return null;
            EnsureInitialized();
            if (!_available) return null;

            var screens = System.Windows.Forms.Screen.AllScreens;
            if (screens.Length == 0) return null;
            int idx = Math.Clamp(monitorIndex, 0, screens.Length - 1);
            var b = screens[idx].Bounds;
            var pt = new Win32Input.POINT { X = b.X + b.Width / 2, Y = b.Y + b.Height / 2 };
            IntPtr hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
            if (hMon == IntPtr.Zero) return null;

            long key = -1000L - idx; // negative keys reserved for monitors
            if (!_sessions.TryGetValue(key, out var session) || session.IsBroken)
            {
                if (session != null) { _sessions.TryRemove(key, out _); session.Dispose(); }
                session = CreateSessionForMonitor(hMon);
                if (session == null) return null;
                _sessions[key] = session;
            }
            return session.AcquireLatestFrame(waitNewFrameMs);
        }

        public void CloseSession(IntPtr hwnd)
        {
            if (_sessions.TryRemove(hwnd.ToInt64(), out var s)) s.Dispose();
        }

        private WgcSession? CreateSessionForWindow(IntPtr hwnd)
        {
            try
            {
                Guid itemIid = IID_IGraphicsCaptureItem;
                // IGraphicsCaptureItemInterop::CreateForWindow is vtable slot [3]
                var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)GetVtblSlot(_itemInterop, 3);
                IntPtr item = IntPtr.Zero;
                int hr = fn(_itemInterop, hwnd, &itemIid, &item);
                if (hr < 0 || item == IntPtr.Zero) return null;
                return StartSessionFromItem(item);
            }
            catch { return null; }
        }

        private WgcSession? CreateSessionForMonitor(IntPtr hMonitor)
        {
            try
            {
                Guid itemIid = IID_IGraphicsCaptureItem;
                // IGraphicsCaptureItemInterop::CreateForMonitor is vtable slot [4]
                var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)GetVtblSlot(_itemInterop, 4);
                IntPtr item = IntPtr.Zero;
                int hr = fn(_itemInterop, hMonitor, &itemIid, &item);
                if (hr < 0 || item == IntPtr.Zero) return null;
                return StartSessionFromItem(item);
            }
            catch { return null; }
        }

        private WgcSession? StartSessionFromItem(IntPtr item)
        {
            IntPtr pool = IntPtr.Zero;
            IntPtr session = IntPtr.Zero;
            try
            {
                // IGraphicsCaptureItem::get_Size is slot [7]
                var getSize = (delegate* unmanaged[Stdcall]<IntPtr, SizeInt32*, int>)GetVtblSlot(item, 7);
                SizeInt32 size;
                int hr = getSize(item, &size);
                if (hr < 0 || size.Width <= 0 || size.Height <= 0)
                {
                    ComRelease(item);
                    return null;
                }

                // IDirect3D11CaptureFramePoolStatics2::CreateFreeThreaded is slot [6]
                var createPool = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, int, SizeInt32, IntPtr*, int>)GetVtblSlot(_poolStatics2, 6);
                hr = createPool(_poolStatics2, _winrtDevice, DXGI_FORMAT_B8G8R8A8_UNORM, 2, size, &pool);
                if (hr < 0 || pool == IntPtr.Zero)
                {
                    ComRelease(item);
                    return null;
                }

                // IDirect3D11CaptureFramePool::CreateCaptureSession is slot [10]
                var createSess = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)GetVtblSlot(pool, 10);
                hr = createSess(pool, item, &session);
                if (hr < 0 || session == IntPtr.Zero)
                {
                    CloseAndRelease(pool);
                    ComRelease(item);
                    return null;
                }

                // Disable cursor capture (IGraphicsCaptureSession2::put_IsCursorCaptureEnabled = slot [7])
                Guid iidS2 = IID_IGraphicsCaptureSession2;
                if (ComQueryInterface(session, ref iidS2, out IntPtr s2) == 0 && s2 != IntPtr.Zero)
                {
                    try
                    {
                        var putCur = (delegate* unmanaged[Stdcall]<IntPtr, byte, int>)GetVtblSlot(s2, 7);
                        putCur(s2, 0);
                    }
                    finally { ComRelease(s2); }
                }

                // Disable yellow capture border on Win11 21H2+ (IGraphicsCaptureSession3::put_IsBorderRequired = slot [7])
                Guid iidS3 = IID_IGraphicsCaptureSession3;
                if (ComQueryInterface(session, ref iidS3, out IntPtr s3) == 0 && s3 != IntPtr.Zero)
                {
                    try
                    {
                        var putBorder = (delegate* unmanaged[Stdcall]<IntPtr, byte, int>)GetVtblSlot(s3, 7);
                        putBorder(s3, 0);
                    }
                    finally { ComRelease(s3); }
                }

                // IGraphicsCaptureSession::StartCapture is slot [6]
                var startFn = (delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtblSlot(session, 6);
                hr = startFn(session);
                if (hr < 0)
                {
                    CloseAndRelease(session);
                    CloseAndRelease(pool);
                    ComRelease(item);
                    return null;
                }

                return new WgcSession(this, item, pool, session, size);
            }
            catch
            {
                if (session != IntPtr.Zero) CloseAndRelease(session);
                if (pool != IntPtr.Zero) CloseAndRelease(pool);
                if (item != IntPtr.Zero) ComRelease(item);
                return null;
            }
        }

        private void SweepIdleSessions()
        {
            if (_disposed) return;
            long now = Environment.TickCount64;
            int disposedCount = 0;
            foreach (var kv in _sessions)
            {
                if (kv.Value.IsBroken || now - kv.Value.LastUsedTick > 5000)
                {
                    if (_sessions.TryRemove(kv.Key, out var s))
                    {
                        try { s.Dispose(); disposedCount++; } catch { }
                    }
                }
            }
            if (disposedCount > 0 && _sessions.IsEmpty)
            {
                try { GC.Collect(2, GCCollectionMode.Optimized, false); } catch { }
            }
        }

        public void ReleaseIdleSessionsNow()
        {
            if (_disposed) return;
            foreach (var kv in _sessions)
            {
                if (_sessions.TryRemove(kv.Key, out var s))
                {
                    try { s.Dispose(); } catch { }
                }
            }
        }

        public static Bitmap CreateBitmapFromFrame(GpuFrame frame, Rectangle? crop = null, int maxWidth = 0)
        {
            int srcW = frame.Width;
            int srcH = frame.Height;
            int cx = crop.HasValue ? Math.Clamp(crop.Value.X, 0, Math.Max(0, srcW - 1)) : 0;
            int cy = crop.HasValue ? Math.Clamp(crop.Value.Y, 0, Math.Max(0, srcH - 1)) : 0;
            int cw = crop.HasValue ? Math.Clamp(crop.Value.Width, 1, Math.Max(1, srcW - cx)) : srcW;
            int ch = crop.HasValue ? Math.Clamp(crop.Value.Height, 1, Math.Max(1, srcH - cy)) : srcH;

            var bmp = new Bitmap(cw, ch, PixelFormat.Format32bppArgb);
            var bd = bmp.LockBits(new Rectangle(0, 0, cw, ch), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                int srcStride = srcW * 4;
                int dstStride = bd.Stride;
                int copyBytes = cw * 4;
                for (int row = 0; row < ch; row++)
                {
                    Marshal.Copy(frame.Bgra, (cy + row) * srcStride + cx * 4, IntPtr.Add(bd.Scan0, row * dstStride), copyBytes);
                }
            }
            finally
            {
                bmp.UnlockBits(bd);
            }

            if (maxWidth > 0 && bmp.Width > maxWidth)
            {
                int targetW = maxWidth;
                int targetH = Math.Max(1, (int)Math.Round(bmp.Height * (targetW / (double)bmp.Width)));
                var scaled = new Bitmap(targetW, targetH, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(scaled))
                {
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.DrawImage(bmp, 0, 0, targetW, targetH);
                }
                bmp.Dispose();
                return scaled;
            }
            return bmp;
        }

        private static readonly ImageCodecInfo? JpegCodec = ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

        public static byte[] EncodeJpegBytes(Bitmap bmp, int quality = 80)
        {
            using var ms = new MemoryStream(65536);
            if (JpegCodec != null)
            {
                using var ep = new EncoderParameters(1);
                ep.Param[0] = new EncoderParameter(Encoder.Quality, Math.Clamp(quality, 30, 98));
                bmp.Save(ms, JpegCodec, ep);
            }
            else
            {
                bmp.Save(ms, ImageFormat.Jpeg);
            }
            return ms.ToArray();
        }

        public static byte[] EncodeFrameToJpeg(GpuFrame frame, int maxWidth = 1280, int quality = 78, Rectangle? crop = null)
        {
            using var bmp = CreateBitmapFromFrame(frame, crop, maxWidth);
            return EncodeJpegBytes(bmp, quality);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _gcTimer.Dispose(); } catch { }
            foreach (var kv in _sessions)
            {
                try { kv.Value.Dispose(); } catch { }
            }
            _sessions.Clear();
            lock (_d3dLock)
            {
                if (_poolStatics2 != IntPtr.Zero) { ComRelease(_poolStatics2); _poolStatics2 = IntPtr.Zero; }
                if (_itemInterop != IntPtr.Zero) { ComRelease(_itemInterop); _itemInterop = IntPtr.Zero; }
                if (_winrtDevice != IntPtr.Zero) { CloseAndRelease(_winrtDevice); _winrtDevice = IntPtr.Zero; }
                if (_d3dContext != IntPtr.Zero) { ComRelease(_d3dContext); _d3dContext = IntPtr.Zero; }
                if (_d3dDevice != IntPtr.Zero) { ComRelease(_d3dDevice); _d3dDevice = IntPtr.Zero; }
            }
        }

        // --- Per-target WGC warm session ---

        private sealed class WgcSession : IDisposable
        {
            private readonly GpuCaptureEngine _owner;
            private readonly object _lock = new();
            private IntPtr _item;
            private IntPtr _pool;
            private IntPtr _session;
            private IntPtr _stagingTex;
            private SizeInt32 _poolSize;
            private int _stagingW;
            private int _stagingH;
            private GpuFrame? _lastFrame;
            private long _seq;
            private volatile bool _disposed;

            public volatile bool IsBroken;
            public long LastUsedTick;

            public WgcSession(GpuCaptureEngine owner, IntPtr item, IntPtr pool, IntPtr session, SizeInt32 initialSize)
            {
                _owner = owner;
                _item = item;
                _pool = pool;
                _session = session;
                _poolSize = initialSize;
                LastUsedTick = Environment.TickCount64;
            }

            public GpuFrame? AcquireLatestFrame(int waitMs)
            {
                lock (_lock)
                {
                    if (_disposed || IsBroken) return null;
                    LastUsedTick = Environment.TickCount64;
                    var sw = Stopwatch.StartNew();

                    // First frame after StartCapture may take 15-160ms; subsequent frames arrive immediately if updated
                    int effectiveWait = _lastFrame == null ? Math.Max(waitMs, 240) : Math.Clamp(waitMs, 0, 120);
                    IntPtr latestFrame = TryPopLatestFrame();

                    long deadline = Environment.TickCount64 + effectiveWait;
                    while (latestFrame == IntPtr.Zero && Environment.TickCount64 < deadline)
                    {
                        Thread.Sleep(2);
                        latestFrame = TryPopLatestFrame();
                    }

                    if (latestFrame == IntPtr.Zero)
                    {
                        if (_lastFrame != null)
                        {
                            return new GpuFrame
                            {
                                Width = _lastFrame.Width,
                                Height = _lastFrame.Height,
                                Bgra = _lastFrame.Bgra,
                                FrameSeq = _lastFrame.FrameSeq,
                                CapturedAtTick = Environment.TickCount64,
                                IsFreshGpuFrame = false,
                                ElapsedMs = sw.ElapsedMilliseconds,
                                Engine = "WGC.D3D11(CachedLatest)"
                            };
                        }
                        return null;
                    }

                    try
                    {
                        var extracted = CopyFrameToCpu(latestFrame, sw);
                        if (extracted != null)
                        {
                            _lastFrame = extracted;
                        }
                        return extracted ?? _lastFrame;
                    }
                    finally
                    {
                        CloseAndRelease(latestFrame);
                    }
                }
            }

            private IntPtr TryPopLatestFrame()
            {
                // IDirect3D11CaptureFramePool::TryGetNextFrame is slot [7]
                var tryNext = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)GetVtblSlot(_pool, 7);
                IntPtr latest = IntPtr.Zero;
                for (int i = 0; i < 4; i++)
                {
                    IntPtr next = IntPtr.Zero;
                    int hr = tryNext(_pool, &next);
                    if (hr < 0)
                    {
                        if (latest != IntPtr.Zero) CloseAndRelease(latest);
                        IsBroken = true;
                        return IntPtr.Zero;
                    }
                    if (next == IntPtr.Zero) break;
                    if (latest != IntPtr.Zero) CloseAndRelease(latest);
                    latest = next;
                }
                return latest;
            }

            private GpuFrame? CopyFrameToCpu(IntPtr captureFrame, Stopwatch sw)
            {
                // get_ContentSize is slot [8], get_Surface is slot [6]
                var getContentSize = (delegate* unmanaged[Stdcall]<IntPtr, SizeInt32*, int>)GetVtblSlot(captureFrame, 8);
                SizeInt32 contentSize;
                if (getContentSize(captureFrame, &contentSize) < 0 || contentSize.Width <= 0 || contentSize.Height <= 0)
                    return null;

                // Recreate frame pool if target window was resized
                if (contentSize.Width != _poolSize.Width || contentSize.Height != _poolSize.Height)
                {
                    _poolSize = contentSize;
                    var recreate = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, int, SizeInt32, int>)GetVtblSlot(_pool, 6);
                    recreate(_pool, _owner._winrtDevice, DXGI_FORMAT_B8G8R8A8_UNORM, 2, contentSize);
                }

                var getSurface = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)GetVtblSlot(captureFrame, 6);
                IntPtr surface = IntPtr.Zero;
                if (getSurface(captureFrame, &surface) < 0 || surface == IntPtr.Zero)
                    return null;

                IntPtr access = IntPtr.Zero;
                IntPtr srcTex = IntPtr.Zero;
                try
                {
                    Guid iidAccess = IID_IDirect3DDxgiInterfaceAccess;
                    if (ComQueryInterface(surface, ref iidAccess, out access) < 0 || access == IntPtr.Zero)
                        return null;

                    Guid iidTex2d = IID_ID3D11Texture2D;
                    // IDirect3DDxgiInterfaceAccess::GetInterface is slot [3]
                    var getIface = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)GetVtblSlot(access, 3);
                    if (getIface(access, &iidTex2d, &srcTex) < 0 || srcTex == IntPtr.Zero)
                        return null;

                    // ID3D11Texture2D::GetDesc is slot [10]
                    D3D11_TEXTURE2D_DESC srcDesc;
                    var getDesc = (delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, void>)GetVtblSlot(srcTex, 10);
                    getDesc(srcTex, &srcDesc);

                    int texW = (int)srcDesc.Width;
                    int texH = (int)srcDesc.Height;
                    int copyW = Math.Clamp(contentSize.Width, 1, texW);
                    int copyH = Math.Clamp(contentSize.Height, 1, texH);

                    lock (_owner._d3dLock)
                    {
                        EnsureStagingTexture(texW, texH, srcDesc.Format);
                        if (_stagingTex == IntPtr.Zero) return null;

                        // ID3D11DeviceContext::CopyResource is slot [47]
                        var copyRes = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)GetVtblSlot(_owner._d3dContext, 47);
                        copyRes(_owner._d3dContext, _stagingTex, srcTex);

                        // ID3D11DeviceContext::Map is slot [14], Unmap is slot [15]
                        D3D11_MAPPED_SUBRESOURCE mapped;
                        var mapFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)GetVtblSlot(_owner._d3dContext, 14);
                        int hrMap = mapFn(_owner._d3dContext, _stagingTex, 0, D3D11_MAP_READ, 0, &mapped);
                        if (hrMap < 0 || mapped.pData == IntPtr.Zero) return null;

                        try
                        {
                            int dstStride = copyW * 4;
                            var buf = new byte[dstStride * copyH];
                            int srcPitch = (int)mapped.RowPitch;
                            fixed (byte* dstPtr = buf)
                            {
                                byte* srcPtr = (byte*)mapped.pData;
                                for (int y = 0; y < copyH; y++)
                                {
                                    Buffer.MemoryCopy(srcPtr + y * srcPitch, dstPtr + y * dstStride, dstStride, dstStride);
                                }
                            }
                            return new GpuFrame
                            {
                                Width = copyW,
                                Height = copyH,
                                Bgra = buf,
                                FrameSeq = ++_seq,
                                CapturedAtTick = Environment.TickCount64,
                                IsFreshGpuFrame = true,
                                ElapsedMs = sw.ElapsedMilliseconds,
                                Engine = "WGC.D3D11"
                            };
                        }
                        finally
                        {
                            var unmapFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)GetVtblSlot(_owner._d3dContext, 15);
                            unmapFn(_owner._d3dContext, _stagingTex, 0);
                        }
                    }
                }
                finally
                {
                    if (srcTex != IntPtr.Zero) ComRelease(srcTex);
                    if (access != IntPtr.Zero) ComRelease(access);
                    ComRelease(surface);
                }
            }

            private void EnsureStagingTexture(int w, int h, uint format)
            {
                if (_stagingTex != IntPtr.Zero && _stagingW == w && _stagingH == h) return;
                if (_stagingTex != IntPtr.Zero) { ComRelease(_stagingTex); _stagingTex = IntPtr.Zero; }

                var desc = new D3D11_TEXTURE2D_DESC
                {
                    Width = (uint)w,
                    Height = (uint)h,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = format,
                    SampleCount = 1,
                    SampleQuality = 0,
                    Usage = D3D11_USAGE_STAGING,
                    BindFlags = 0,
                    CPUAccessFlags = D3D11_CPU_ACCESS_READ,
                    MiscFlags = 0
                };
                // ID3D11Device::CreateTexture2D is slot [5]
                var createTex = (delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, IntPtr, IntPtr*, int>)GetVtblSlot(_owner._d3dDevice, 5);
                IntPtr tex = IntPtr.Zero;
                if (createTex(_owner._d3dDevice, &desc, IntPtr.Zero, &tex) == 0 && tex != IntPtr.Zero)
                {
                    _stagingTex = tex;
                    _stagingW = w;
                    _stagingH = h;
                }
            }

            public void Dispose()
            {
                lock (_lock)
                {
                    if (_disposed) return;
                    _disposed = true;
                    if (_stagingTex != IntPtr.Zero) { ComRelease(_stagingTex); _stagingTex = IntPtr.Zero; }
                    if (_session != IntPtr.Zero) { CloseAndRelease(_session); _session = IntPtr.Zero; }
                    if (_pool != IntPtr.Zero) { CloseAndRelease(_pool); _pool = IntPtr.Zero; }
                    if (_item != IntPtr.Zero) { ComRelease(_item); _item = IntPtr.Zero; }
                }
            }
        }

        // --- Low-level COM helpers ---

        private static IntPtr GetVtblSlot(IntPtr obj, int index)
        {
            IntPtr vtbl = *(IntPtr*)obj;
            return *(((IntPtr*)vtbl) + index);
        }

        private static int ComQueryInterface(IntPtr obj, ref Guid iid, out IntPtr result)
        {
            var qi = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)GetVtblSlot(obj, 0);
            Guid g = iid;
            IntPtr r = IntPtr.Zero;
            int hr = qi(obj, &g, &r);
            result = r;
            return hr;
        }

        private static void ComRelease(IntPtr obj)
        {
            if (obj == IntPtr.Zero) return;
            var rel = (delegate* unmanaged[Stdcall]<IntPtr, uint>)GetVtblSlot(obj, 2);
            rel(obj);
        }

        private static void CloseAndRelease(IntPtr obj)
        {
            if (obj == IntPtr.Zero) return;
            try
            {
                Guid iidClosable = IID_IClosable;
                if (ComQueryInterface(obj, ref iidClosable, out IntPtr closable) == 0 && closable != IntPtr.Zero)
                {
                    try
                    {
                        var closeFn = (delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtblSlot(closable, 6);
                        closeFn(closable);
                    }
                    finally { ComRelease(closable); }
                }
            }
            catch { }
            ComRelease(obj);
        }

        // --- Constants, GUIDs & Structs ---

        private const int D3D_DRIVER_TYPE_HARDWARE = 1;
        private const int D3D_DRIVER_TYPE_WARP = 5;
        private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
        private const uint D3D11_SDK_VERSION = 7;
        private const int DXGI_FORMAT_B8G8R8A8_UNORM = 87;
        private const uint D3D11_USAGE_STAGING = 3;
        private const uint D3D11_CPU_ACCESS_READ = 0x20000;
        private const uint D3D11_MAP_READ = 1;
        private const uint MONITOR_DEFAULTTONEAREST = 2;

        private static readonly Guid IID_IDXGIDevice = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
        private static readonly Guid IID_ID3D11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");
        private static readonly Guid IID_IClosable = new("30D5A829-7FA4-4026-83BB-D75BAE4EA99E");
        private static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
        private static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
        private static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        private static readonly Guid IID_IDirect3D11CaptureFramePoolStatics2 = new("589B103F-6BBC-5DF5-A991-02E28B3B66D5");
        private static readonly Guid IID_IGraphicsCaptureSession2 = new("2C39AE40-7D2E-5044-804E-8B6799D4CF9E");
        private static readonly Guid IID_IGraphicsCaptureSession3 = new("F2CDD966-22AE-5EA1-9596-3A289344C3BE");

        [StructLayout(LayoutKind.Sequential)]
        private struct SizeInt32
        {
            public int Width;
            public int Height;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_TEXTURE2D_DESC
        {
            public uint Width;
            public uint Height;
            public uint MipLevels;
            public uint ArraySize;
            public uint Format;
            public uint SampleCount;
            public uint SampleQuality;
            public uint Usage;
            public uint BindFlags;
            public uint CPUAccessFlags;
            public uint MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_MAPPED_SUBRESOURCE
        {
            public IntPtr pData;
            public uint RowPitch;
            public uint DepthPitch;
        }

        [DllImport("d3d11.dll")]
        private static extern int D3D11CreateDevice(
            IntPtr pAdapter, int driverType, IntPtr software, uint flags,
            IntPtr pFeatureLevels, uint featureLevels, uint sdkVersion,
            out IntPtr ppDevice, out int pFeatureLevel, out IntPtr ppImmediateContext);

        [DllImport("d3d11.dll")]
        private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

        [DllImport("combase.dll", PreserveSig = true)]
        private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string sourceString, uint length, out IntPtr hstring);

        [DllImport("combase.dll", PreserveSig = true)]
        private static extern int WindowsDeleteString(IntPtr hstring);

        [DllImport("combase.dll", PreserveSig = true)]
        private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(Win32Input.POINT pt, uint dwFlags);
    }
}

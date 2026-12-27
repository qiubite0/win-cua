using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;

namespace WinCuaDriver
{
    public sealed class StreamKeyframeEvent
    {
        public long Seq { get; init; }
        public long Hwnd { get; init; }
        public long TimestampMs { get; init; }
        public string Reason { get; init; } = "visual"; // "initial" | "visual" | "uia_dirty" | "manual"
        public double DiffScore { get; init; }
        public long DirtyGen { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public Rectangle? DirtyRect { get; init; }
        public string DeltaKind { get; init; } = "full"; // "full" | "atlas" | "tiles" | "single_roi" | "unchanged"
        public double TileAreaRatio { get; init; } = 1.0;
        public double SingleRoiAreaRatio { get; init; } = 1.0;
        public List<object>? DirtyTiles { get; init; }
        public string? JpegBase64 { get; init; }
        public int JpegBytes { get; init; }
    }

    public sealed class TemporalWindowSnapshot
    {
        public long Hwnd { get; init; }
        public long ElapsedSinceLastActionMs { get; init; }
        public string LastActionSummary { get; init; } = string.Empty;
        public long LastUiDirtyGen { get; init; }
        public long CurrentUiDirtyGen { get; init; }
        public long UiDeltaSinceLastAction { get; init; }
        public double LastDiffRatio { get; init; }
        public long MsSinceLastVisualChange { get; init; }
        public bool Settling { get; init; }
        public string HeaderLine { get; init; } = string.Empty;
    }

    public sealed class StreamTelemetrySnapshot
    {
        public int ActiveSessions { get; init; }
        public long TotalFramesCaptured { get; init; }
        public long TotalKeyframesEmitted { get; init; }
        public long WarmCacheHits { get; init; }
        public double AvgCaptureMs { get; init; }
        public int ActiveSubscribers { get; init; }
        public List<object> Sessions { get; init; } = new();
    }

    /// <summary>
    /// WinCUA v6.0 Always-Warm Zero-Copy Video Ring-Buffer & Event-Driven Delta Keyframe Engine.
    /// - Keeps the latest WGC/RAM frame + 32x32x3 chroma grid warm per active HWND (&lt;1ms read latency).
    /// - Only emits keyframes when chroma-grid delta or UIA DirtyGen actually moves (0 tokens/bytes on static screens).
    /// - Auto-idles capture threads to 0% CPU after configurable inactivity timeout (default 8s).
    /// </summary>
    public sealed class StreamEngine : IDisposable
    {
        private sealed class HwndStreamSession : IDisposable
        {
            public readonly IntPtr Hwnd;
            public readonly long HwndValue;
            public volatile int TargetFps;
            public volatile int IdleSleepMs;
            public double MinDiff;
            public volatile bool IncludeJpeg;
            public volatile int JpegQuality;
            public volatile int MaxWidth;
            public volatile string DeltaMode;
            public long LastTouchTick;
            public long FramesCaptured;
            public long KeyframesEmitted;

            public readonly object FrameLock = new();
            public GpuFrame? LatestFrame;
            public byte[]? LatestGrid;
            public long LatestDirtyGen;
            public byte[]? LatestJpegBytes;
            public long LatestSeq;
            public readonly ManualResetEventSlim ChangeSignal = new(false);

            public readonly CancellationTokenSource Cts = new();
            public Thread? Worker;
            private int _disposedFlag;
            public bool IsDisposed => Volatile.Read(ref _disposedFlag) != 0;

            public HwndStreamSession(IntPtr hwnd, int fps, int idleSleepMs, double minDiff, bool includeJpeg, int quality, int maxWidth, string deltaMode = "atlas")
            {
                Hwnd = hwnd;
                HwndValue = hwnd.ToInt64();
                TargetFps = Math.Clamp(fps, 1, 60);
                IdleSleepMs = Math.Clamp(idleSleepMs, 2000, 600000);
                MinDiff = Math.Clamp(minDiff, 0.0005, 0.5);
                IncludeJpeg = includeJpeg;
                JpegQuality = Math.Clamp(quality, 35, 95);
                MaxWidth = Math.Clamp(maxWidth, 320, 3840);
                DeltaMode = string.IsNullOrWhiteSpace(deltaMode) ? "atlas" : deltaMode.Trim().ToLowerInvariant();
                LastTouchTick = Environment.TickCount64;
            }

            public void Touch() => Volatile.Write(ref LastTouchTick, Environment.TickCount64);

            public void SignalChangeSafe()
            {
                if (IsDisposed) return;
                try { ChangeSignal.Set(); } catch (ObjectDisposedException) { }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;
                try { Cts.Cancel(); } catch { }
                try { ChangeSignal.Set(); } catch { }
                if (Worker != null && Worker != Thread.CurrentThread)
                {
                    try { Worker.Join(500); } catch { }
                }
                try { Cts.Dispose(); } catch { }
                try { ChangeSignal.Dispose(); } catch { }
            }
        }

        private sealed class TemporalTracker
        {
            public readonly object Lock = new();
            public long LastActionTick;
            public string LastActionSummary = string.Empty;
            public string LastActionSignature = string.Empty;
            public long ActionBaselineDirtyGen;
            public long LastVisualChangeTick;
            public double LastDiffRatio;
            public long ActionSeq;
        }

        private sealed class PrefetchSlot
        {
            public long Hwnd;
            public long ActionSeq;
            public long CapturedTick;
            public string DeltaMode = "atlas";
            public VisionEngine.MultiTileDeltaPayload? Delta;
            public byte[]? Grid32;
            public bool Ready;
            public double PrefetchMs;
        }

        private readonly Func<IntPtr, GpuFrame?> _frameProvider;
        private readonly Func<IntPtr, long> _dirtyGenProvider;
        private readonly ConcurrentDictionary<long, HwndStreamSession> _sessions = new();
        private readonly ConcurrentDictionary<Guid, Channel<StreamKeyframeEvent>> _subscribers = new();
        private readonly ConcurrentQueue<StreamKeyframeEvent> _recentEvents = new();
        private readonly ConcurrentDictionary<long, TemporalTracker> _temporal = new();
        private readonly ConcurrentDictionary<long, PrefetchSlot> _prefetchSlots = new();
        private readonly ConcurrentDictionary<long, byte[]> _pipelineBaselines = new();
        private const int MaxRecentEvents = 64;

        private long _globalSeq;
        private long _totalCaptured;
        private long _totalKeyframes;
        private long _warmHits;
        private long _prefetchHits;
        private long _prefetchTriggers;
        private long _totalCaptureMsAccum;
        private volatile bool _disposed;

        public StreamEngine(Func<IntPtr, GpuFrame?> frameProvider, Func<IntPtr, long> dirtyGenProvider)
        {
            _frameProvider = frameProvider ?? throw new ArgumentNullException(nameof(frameProvider));
            _dirtyGenProvider = dirtyGenProvider ?? (_ => 0L);
        }

        public object StartStream(
            IntPtr hwnd,
            int fps = 15,
            int idleTimeoutMs = 15000,
            double minDiff = 0.004,
            bool includeJpeg = true,
            int quality = 72,
            int maxWidth = 1280,
            string deltaMode = "atlas")
        {
            if (_disposed) throw new ObjectDisposedException(nameof(StreamEngine));
            if (hwnd == IntPtr.Zero || !Win32Input.IsWindow(hwnd))
                throw new CuaException("WINDOW_NOT_FOUND", $"Window 0x{hwnd.ToInt64():X} does not exist.");

            string normalizedMode = string.IsNullOrWhiteSpace(deltaMode) ? "atlas" : deltaMode.Trim().ToLowerInvariant();
            long key = hwnd.ToInt64();
            if (_sessions.TryGetValue(key, out var existing) && !existing.IsDisposed)
            {
                existing.TargetFps = Math.Clamp(fps, 1, 60);
                existing.IdleSleepMs = Math.Clamp(idleTimeoutMs, 2000, 600000);
                existing.MinDiff = Math.Clamp(minDiff, 0.0005, 0.5);
                if (includeJpeg) existing.IncludeJpeg = true;
                existing.JpegQuality = Math.Clamp(quality, 35, 95);
                existing.MaxWidth = Math.Clamp(maxWidth, 320, 3840);
                existing.DeltaMode = normalizedMode;
                existing.Touch();
                return new
                {
                    ok = true,
                    hwnd = key,
                    alreadyRunning = true,
                    fps = existing.TargetFps,
                    idleTimeoutMs = existing.IdleSleepMs,
                    deltaMode = existing.DeltaMode
                };
            }

            var session = new HwndStreamSession(hwnd, fps, idleTimeoutMs, minDiff, includeJpeg, quality, maxWidth, normalizedMode);
            CaptureTick(session, forceEmit: true, reasonOverride: "initial");

            if (!_sessions.TryAdd(key, session))
            {
                session.Dispose();
                return StartStream(hwnd, fps, idleTimeoutMs, minDiff, includeJpeg, quality, maxWidth);
            }

            if (_disposed || session.IsDisposed)
            {
                _sessions.TryRemove(KeyValuePair.Create(key, session));
                session.Dispose();
                return new { ok = false, hwnd = key };
            }

            session.Worker = new Thread(() => RunSessionLoop(session))
            {
                IsBackground = true,
                Name = $"WinCuaStream_{key:X}"
            };
            session.Worker.Start();

            return new
            {
                ok = true,
                hwnd = key,
                alreadyRunning = false,
                fps = session.TargetFps,
                idleTimeoutMs = session.IdleSleepMs,
                warmFrameReady = session.LatestFrame != null
            };
        }

        public object StopStream(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                int stopped = 0;
                foreach (var kv in _sessions.ToArray())
                {
                    if (_sessions.TryRemove(kv.Key, out var s))
                    {
                        s.Dispose();
                        stopped++;
                    }
                }
                return new { ok = true, stoppedAll = true, count = stopped };
            }

            long key = hwnd.ToInt64();
            if (_sessions.TryRemove(key, out var session))
            {
                session.Dispose();
                return new { ok = true, hwnd = key, stopped = true };
            }
            return new { ok = true, hwnd = key, stopped = false };
        }

        /// <summary>
        /// Sub-millisecond warm frame lookup used by UiaEngine / Causal verification / PiP / Native OCR.
        /// Returns null if no stream is running or cached frame is older than maxAgeMs.
        /// </summary>
        public GpuFrame? TryGetWarmFrame(IntPtr hwnd, int maxAgeMs = 120)
        {
            if (_disposed || hwnd == IntPtr.Zero) return null;
            if (!_sessions.TryGetValue(hwnd.ToInt64(), out var s)) return null;
            s.Touch();
            lock (s.FrameLock)
            {
                if (s.LatestFrame == null) return null;
                long age = Environment.TickCount64 - s.LatestFrame.CapturedAtTick;
                if (age > maxAgeMs) return null;
                Interlocked.Increment(ref _warmHits);
                return s.LatestFrame;
            }
        }

        public byte[]? TryGetLatestJpeg(IntPtr hwnd, int quality = 75, int maxWidth = 1280)
        {
            if (_disposed || hwnd == IntPtr.Zero) return null;
            GpuFrame? frame = TryGetWarmFrame(hwnd, maxAgeMs: 250) ?? _frameProvider(hwnd);
            if (frame == null) return null;
            return EncodeBgraToJpegBytes(frame, null, maxWidth, quality);
        }

        /// <summary>
        /// Event-driven zero-sleep settle wakeup: returns immediately as soon as either UIA DirtyGen
        /// advances or the warm stream detects a visual delta on the target HWND.
        /// </summary>
        public bool WaitForChangeEvent(IntPtr hwnd, long baselineDirtyGen, int maxWaitMs, CancellationToken ct)
        {
            if (maxWaitMs <= 0) return false;
            var sw = Stopwatch.StartNew();
            if (_dirtyGenProvider(hwnd) != baselineDirtyGen) return true;

            _sessions.TryGetValue(hwnd.ToInt64(), out var session);
            long baseSeq = session != null ? Volatile.Read(ref session.LatestSeq) : 0;

            while (sw.ElapsedMilliseconds < maxWaitMs && !ct.IsCancellationRequested)
            {
                if (_dirtyGenProvider(hwnd) != baselineDirtyGen) return true;
                if (session != null)
                {
                    session.Touch();
                    if (Volatile.Read(ref session.LatestSeq) != baseSeq) return true;
                }
                int rem = Math.Max(1, Math.Min(8, maxWaitMs - (int)sw.ElapsedMilliseconds));
                if (session != null && !session.IsDisposed)
                {
                    try { session.ChangeSignal.Wait(rem, ct); }
                    catch (OperationCanceledException) { return false; }
                    catch (ObjectDisposedException) { Thread.Sleep(rem); }
                }
                else
                {
                    Thread.Sleep(rem);
                }
            }
            return _dirtyGenProvider(hwnd) != baselineDirtyGen;
        }

        public (Guid SubId, ChannelReader<StreamKeyframeEvent> Reader) Subscribe()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(StreamEngine));
            var id = Guid.NewGuid();
            var ch = Channel.CreateBounded<StreamKeyframeEvent>(new BoundedChannelOptions(16)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });
            _subscribers[id] = ch;
            return (id, ch.Reader);
        }

        public void Unsubscribe(Guid subId)
        {
            if (_subscribers.TryRemove(subId, out var ch))
                ch.Writer.TryComplete();
        }

        public object PollEvents(long sinceSeq = 0, long hwndFilter = 0, int limit = 20)
        {
            var list = new List<object>();
            foreach (var ev in _recentEvents)
            {
                if (ev.Seq <= sinceSeq) continue;
                if (hwndFilter != 0 && ev.Hwnd != hwndFilter) continue;
                list.Add(new
                {
                    seq = ev.Seq,
                    hwnd = ev.Hwnd,
                    timestampMs = ev.TimestampMs,
                    reason = ev.Reason,
                    diffScore = Math.Round(ev.DiffScore, 4),
                    dirtyGen = ev.DirtyGen,
                    width = ev.Width,
                    height = ev.Height,
                    dirtyRect = ev.DirtyRect.HasValue
                        ? new { x = ev.DirtyRect.Value.X, y = ev.DirtyRect.Value.Y, width = ev.DirtyRect.Value.Width, height = ev.DirtyRect.Value.Height }
                        : null,
                    deltaKind = ev.DeltaKind,
                    tileAreaRatio = ev.TileAreaRatio,
                    singleRoiAreaRatio = ev.SingleRoiAreaRatio,
                    dirtyTiles = ev.DirtyTiles,
                    jpegBytes = ev.JpegBytes,
                    jpegBase64 = ev.JpegBase64
                });
                if (list.Count >= Math.Clamp(limit, 1, 64)) break;
            }
            return new
            {
                ok = true,
                latestSeq = Volatile.Read(ref _globalSeq),
                count = list.Count,
                events = list
            };
        }

        public StreamTelemetrySnapshot GetStatus()
        {
            long cap = Volatile.Read(ref _totalCaptured);
            long ms = Volatile.Read(ref _totalCaptureMsAccum);
            var list = new List<object>();
            foreach (var kv in _sessions)
            {
                var s = kv.Value;
                list.Add(new
                {
                    hwnd = s.HwndValue,
                    fps = s.TargetFps,
                    idleTimeoutMs = s.IdleSleepMs,
                    framesCaptured = Volatile.Read(ref s.FramesCaptured),
                    keyframesEmitted = Volatile.Read(ref s.KeyframesEmitted),
                    latestSeq = Volatile.Read(ref s.LatestSeq),
                    idleAgeMs = Math.Max(0, Environment.TickCount64 - Volatile.Read(ref s.LastTouchTick))
                });
            }
            return new StreamTelemetrySnapshot
            {
                ActiveSessions = _sessions.Count,
                TotalFramesCaptured = cap,
                TotalKeyframesEmitted = Volatile.Read(ref _totalKeyframes),
                WarmCacheHits = Volatile.Read(ref _warmHits),
                AvgCaptureMs = cap > 0 ? Math.Round((double)ms / cap, 2) : 0.0,
                ActiveSubscribers = _subscribers.Count,
                Sessions = list
            };
        }

        private void RunSessionLoop(HwndStreamSession s)
        {
            try
            {
                while (!s.Cts.IsCancellationRequested && !_disposed)
                {
                    if (!Win32Input.IsWindow(s.Hwnd)) break;

                    long idleAge = Environment.TickCount64 - Volatile.Read(ref s.LastTouchTick);
                    if (_subscribers.IsEmpty && idleAge > s.IdleSleepMs)
                        break;

                    var tickStart = Stopwatch.StartNew();
                    CaptureTick(s, forceEmit: false, reasonOverride: null);
                    int periodMs = Math.Max(16, 1000 / Math.Max(1, s.TargetFps));
                    int sleep = periodMs - (int)tickStart.ElapsedMilliseconds;
                    if (sleep > 2)
                    {
                        try { s.Cts.Token.WaitHandle.WaitOne(sleep); } catch { break; }
                    }
                }
            }
            catch { }
            finally
            {
                _sessions.TryRemove(KeyValuePair.Create(s.HwndValue, s));
                s.Dispose();
            }
        }

        private void CaptureTick(HwndStreamSession s, bool forceEmit, string? reasonOverride)
        {
            var sw = Stopwatch.StartNew();
            GpuFrame? frame = null;
            try { frame = _frameProvider(s.Hwnd); } catch { }
            sw.Stop();
            if (frame == null || frame.Width <= 0 || frame.Height <= 0) return;

            Interlocked.Increment(ref _totalCaptured);
            Interlocked.Increment(ref s.FramesCaptured);
            Interlocked.Add(ref _totalCaptureMsAccum, sw.ElapsedMilliseconds);

            var grid = VisionEngine.ComputeLumaGrid32(frame);
            long dirtyGen = 0;
            try { dirtyGen = _dirtyGenProvider(s.Hwnd); } catch { }

            double diff = 0.0;
            Rectangle? dirtyRect = null;
            byte[]? prevGridForDelta = null;
            bool dirtyChanged;
            lock (s.FrameLock)
            {
                dirtyChanged = s.LatestDirtyGen != dirtyGen;
                prevGridForDelta = s.LatestGrid;
                if (s.LatestGrid != null && grid.Length == s.LatestGrid.Length)
                {
                    var cmp = VisionEngine.CompareLumaGrid32(s.LatestGrid, grid);
                    diff = cmp.diffRatio;
                    if (diff >= s.MinDiff)
                    {
                        var roiRes = VisionEngine.ComputeDirtyRoiRect(s.LatestGrid, frame, padPx: 24, minLumaDelta: 14);
                        if (roiRes.changed) dirtyRect = roiRes.roiRect;
                    }
                }
                else
                {
                    diff = 1.0;
                }
                s.LatestFrame = frame;
                s.LatestGrid = grid;
                s.LatestDirtyGen = dirtyGen;
            }

            if (diff >= s.MinDiff)
                MarkVisualChange(s.Hwnd, diff);

            bool shouldEmit = forceEmit || diff >= s.MinDiff || dirtyChanged;
            if (!shouldEmit) return;

            byte[]? jpeg = null;
            string deltaKind = "full";
            double tileAreaRatio = 1.0;
            double singleRoiAreaRatio = 1.0;
            List<object>? dirtyTiles = null;
            if (s.IncludeJpeg)
            {
                try
                {
                    if (!forceEmit && prevGridForDelta != null && (s.DeltaMode == "atlas" || s.DeltaMode == "tiles"))
                    {
                        var multi = VisionEngine.EncodeMultiTileDelta(frame, prevGridForDelta, s.DeltaMode, s.MaxWidth, s.JpegQuality);
                        deltaKind = multi.Kind;
                        tileAreaRatio = multi.TileAreaRatio;
                        singleRoiAreaRatio = multi.SingleRoiAreaRatio;
                        dirtyTiles = multi.Tiles.Count > 0 ? multi.Tiles : null;
                        if (!string.IsNullOrEmpty(multi.AtlasBase64))
                            jpeg = Convert.FromBase64String(multi.AtlasBase64);
                        else if (multi.Kind == "full" || (multi.Kind == "tiles" && multi.TotalBytes > 0))
                            jpeg = EncodeBgraToJpegBytes(frame, dirtyRect, s.MaxWidth, s.JpegQuality);
                    }
                    else
                    {
                        Rectangle? crop = (dirtyRect.HasValue && dirtyRect.Value.Width >= 24 && dirtyRect.Value.Height >= 24)
                            ? dirtyRect
                            : null;
                        deltaKind = crop.HasValue ? "single_roi" : "full";
                        jpeg = EncodeBgraToJpegBytes(frame, crop, s.MaxWidth, s.JpegQuality);
                    }
                }
                catch { }
            }

            long seq = Interlocked.Increment(ref _globalSeq);
            lock (s.FrameLock)
            {
                if (jpeg != null) s.LatestJpegBytes = jpeg;
                s.LatestSeq = seq;
            }
            s.SignalChangeSafe();

            Interlocked.Increment(ref _totalKeyframes);
            Interlocked.Increment(ref s.KeyframesEmitted);

            var ev = new StreamKeyframeEvent
            {
                Seq = seq,
                Hwnd = s.HwndValue,
                TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Reason = reasonOverride ?? (diff >= s.MinDiff ? "visual" : "uia_dirty"),
                DiffScore = diff,
                DirtyGen = dirtyGen,
                Width = frame.Width,
                Height = frame.Height,
                DirtyRect = dirtyRect,
                DeltaKind = deltaKind,
                TileAreaRatio = tileAreaRatio,
                SingleRoiAreaRatio = singleRoiAreaRatio,
                DirtyTiles = dirtyTiles,
                JpegBytes = jpeg?.Length ?? 0,
                JpegBase64 = (jpeg != null && jpeg.Length > 0) ? Convert.ToBase64String(jpeg) : null
            };

            _recentEvents.Enqueue(ev);
            while (_recentEvents.Count > MaxRecentEvents)
                _recentEvents.TryDequeue(out _);

            foreach (var sub in _subscribers.Values)
                sub.Writer.TryWrite(ev);
        }

        public static byte[]? EncodeBgraToJpegBytes(GpuFrame frame, Rectangle? crop, int maxWidth, int quality)
        {
            if (frame.Width <= 0 || frame.Height <= 0 || frame.Bgra.Length < frame.Width * frame.Height * 4)
                return null;

            using var full = new Bitmap(frame.Width, frame.Height, PixelFormat.Format32bppArgb);
            var bd = full.LockBits(new Rectangle(0, 0, frame.Width, frame.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                Marshal.Copy(frame.Bgra, 0, bd.Scan0, frame.Width * frame.Height * 4);
            }
            finally
            {
                full.UnlockBits(bd);
            }

            Rectangle src = new Rectangle(0, 0, frame.Width, frame.Height);
            if (crop.HasValue)
            {
                var r = Rectangle.Intersect(src, crop.Value);
                if (r.Width >= 8 && r.Height >= 8) src = r;
            }

            int outW = src.Width;
            int outH = src.Height;
            if (maxWidth > 0 && outW > maxWidth)
            {
                double scale = (double)maxWidth / outW;
                outW = maxWidth;
                outH = Math.Max(1, (int)Math.Round(outH * scale));
            }

            using var outBmp = new Bitmap(outW, outH, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(outBmp))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                g.DrawImage(full, new Rectangle(0, 0, outW, outH), src, GraphicsUnit.Pixel);
            }

            var codec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var ms = new MemoryStream();
            if (codec != null)
            {
                using var ep = new EncoderParameters(1);
                using var qParam = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Math.Clamp(quality, 35, 95));
                ep.Param[0] = qParam;
                outBmp.Save(ms, codec, ep);
            }
            else
            {
                outBmp.Save(ms, ImageFormat.Jpeg);
            }
            return ms.ToArray();
        }

        // --- WinCUA v7.0 FlashCore: Temporal Guard & 2D Pipelined Speculative Prefetch ---

        public void RecordAction(IntPtr hwnd, string summary, string? signature = null)
        {
            if (hwnd == IntPtr.Zero) return;
            long key = hwnd.ToInt64();
            var tr = _temporal.GetOrAdd(key, _ => new TemporalTracker());
            long dirtyGen = 0;
            try { dirtyGen = _dirtyGenProvider(hwnd); } catch { }
            lock (tr.Lock)
            {
                tr.LastActionTick = Environment.TickCount64;
                tr.LastActionSummary = summary ?? string.Empty;
                tr.LastActionSignature = signature ?? summary ?? string.Empty;
                tr.ActionBaselineDirtyGen = dirtyGen;
                tr.ActionSeq++;
            }
        }

        public void MarkVisualChange(IntPtr hwnd, double diffRatio)
        {
            if (hwnd == IntPtr.Zero) return;
            var tr = _temporal.GetOrAdd(hwnd.ToInt64(), _ => new TemporalTracker());
            lock (tr.Lock)
            {
                tr.LastVisualChangeTick = Environment.TickCount64;
                tr.LastDiffRatio = diffRatio;
            }
        }

        public bool ShouldDedupAction(IntPtr hwnd, string signature, int dedupWindowMs, out string reason)
        {
            reason = string.Empty;
            if (dedupWindowMs <= 0 || hwnd == IntPtr.Zero || string.IsNullOrEmpty(signature)) return false;
            if (!_temporal.TryGetValue(hwnd.ToInt64(), out var tr)) return false;

            long curDirty = 0;
            try { curDirty = _dirtyGenProvider(hwnd); } catch { }
            long now = Environment.TickCount64;
            lock (tr.Lock)
            {
                if (!string.Equals(tr.LastActionSignature, signature, StringComparison.Ordinal)) return false;
                long elapsed = now - tr.LastActionTick;
                if (elapsed < 0 || elapsed > dedupWindowMs) return false;
                long uiDelta = Math.Max(0, curDirty - tr.ActionBaselineDirtyGen);
                bool visualMovedAfterAction = tr.LastVisualChangeTick > tr.LastActionTick && tr.LastDiffRatio >= 0.005;
                if (uiDelta == 0 && !visualMovedAfterAction)
                {
                    reason = $"OS lag guard: identical '{signature}' repeated after {elapsed}ms with uiDelta=0";
                    return true;
                }
            }
            return false;
        }

        public TemporalWindowSnapshot GetTemporalState(IntPtr hwnd)
        {
            long key = hwnd.ToInt64();
            long now = Environment.TickCount64;
            long curDirty = 0;
            try { if (hwnd != IntPtr.Zero) curDirty = _dirtyGenProvider(hwnd); } catch { }

            if (!_temporal.TryGetValue(key, out var tr))
            {
                return new TemporalWindowSnapshot
                {
                    Hwnd = key,
                    ElapsedSinceLastActionMs = -1,
                    CurrentUiDirtyGen = curDirty,
                    Settling = false,
                    HeaderLine = $"[t=init | uiΔ=0 | pxΔ=0.000 | settling=false]"
                };
            }

            lock (tr.Lock)
            {
                long elapsed = tr.LastActionTick > 0 ? Math.Max(0, now - tr.LastActionTick) : -1;
                long uiDelta = tr.LastActionTick > 0 ? Math.Max(0, curDirty - tr.ActionBaselineDirtyGen) : 0;
                long msSinceVis = tr.LastVisualChangeTick > 0 ? Math.Max(0, now - tr.LastVisualChangeTick) : -1;
                bool settling = (elapsed >= 0 && elapsed < 650 && uiDelta == 0 && (msSinceVis < 0 || tr.LastVisualChangeTick <= tr.LastActionTick))
                    || (msSinceVis >= 0 && msSinceVis < 140);
                string shortAct = string.IsNullOrEmpty(tr.LastActionSummary) ? "none" : (tr.LastActionSummary.Length > 28 ? tr.LastActionSummary[..28] : tr.LastActionSummary);
                string header = elapsed >= 0
                    ? $"[t+{elapsed}ms | last={shortAct} | uiΔ={uiDelta} | pxΔ={tr.LastDiffRatio:F3} | settling={settling.ToString().ToLowerInvariant()}]"
                    : $"[t=init | uiΔ={uiDelta} | pxΔ={tr.LastDiffRatio:F3} | settling={settling.ToString().ToLowerInvariant()}]";
                return new TemporalWindowSnapshot
                {
                    Hwnd = key,
                    ElapsedSinceLastActionMs = elapsed,
                    LastActionSummary = tr.LastActionSummary,
                    LastUiDirtyGen = tr.ActionBaselineDirtyGen,
                    CurrentUiDirtyGen = curDirty,
                    UiDeltaSinceLastAction = uiDelta,
                    LastDiffRatio = Math.Round(tr.LastDiffRatio, 4),
                    MsSinceLastVisualChange = msSinceVis,
                    Settling = settling,
                    HeaderLine = header
                };
            }
        }

        public void ResetPipelineBaseline(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                _pipelineBaselines.Clear();
                _prefetchSlots.Clear();
                return;
            }
            long key = hwnd.ToInt64();
            _pipelineBaselines.TryRemove(key, out _);
            _prefetchSlots.TryRemove(key, out _);
        }

        /// <summary>
        /// Triggers an asynchronous background speculative capture + Multi-Tile Delta encode immediately
        /// after an action completes so the next VLM turn can consume the delta in &lt;1ms.
        /// </summary>
        public void TriggerPostActionPrefetch(
            IntPtr hwnd,
            string deltaMode = "atlas",
            int maxWidth = 1024,
            int quality = 72,
            int waitChangeMs = 60)
        {
            if (_disposed || hwnd == IntPtr.Zero || !Win32Input.IsWindow(hwnd)) return;
            long key = hwnd.ToInt64();
            Interlocked.Increment(ref _prefetchTriggers);

            long actionSeq = 0;
            long baseDirty = 0;
            if (_temporal.TryGetValue(key, out var tr))
            {
                lock (tr.Lock)
                {
                    actionSeq = tr.ActionSeq;
                    baseDirty = tr.ActionBaselineDirtyGen;
                }
            }
            else
            {
                try { baseDirty = _dirtyGenProvider(hwnd); } catch { }
            }

            string mode = string.IsNullOrWhiteSpace(deltaMode) ? "atlas" : deltaMode.Trim().ToLowerInvariant();
            System.Threading.Tasks.Task.Run(() =>
            {
                if (_disposed || !Win32Input.IsWindow(hwnd)) return;
                var sw = Stopwatch.StartNew();
                try
                {
                    if (waitChangeMs > 0)
                        WaitForChangeEvent(hwnd, baseDirty, Math.Clamp(waitChangeMs, 1, 250), CancellationToken.None);

                    var frame = TryGetWarmFrame(hwnd, maxAgeMs: 45) ?? _frameProvider(hwnd);
                    if (frame == null || frame.Width <= 0 || frame.Height <= 0) return;

                    _pipelineBaselines.TryGetValue(key, out var prevGrid);
                    var curGrid = VisionEngine.ComputeLumaGrid32(frame);
                    var delta = VisionEngine.EncodeMultiTileDelta(frame, prevGrid, mode, maxWidth, quality);
                    sw.Stop();

                    _prefetchSlots[key] = new PrefetchSlot
                    {
                        Hwnd = key,
                        ActionSeq = actionSeq,
                        CapturedTick = Environment.TickCount64,
                        DeltaMode = mode,
                        Delta = delta,
                        Grid32 = curGrid,
                        Ready = true,
                        PrefetchMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2)
                    };
                }
                catch { }
            });
        }

        public object ConsumePipelinedFrame(
            IntPtr hwnd,
            string deltaMode = "atlas",
            int maxWidth = 1024,
            int quality = 72,
            int maxAgeMs = 800,
            bool forceFull = false,
            int waitChangeMs = 0)
        {
            var sw = Stopwatch.StartNew();
            if (hwnd == IntPtr.Zero || !Win32Input.IsWindow(hwnd))
                throw new CuaException("WINDOW_NOT_FOUND", $"Window 0x{hwnd.ToInt64():X} does not exist.");

            long key = hwnd.ToInt64();
            string mode = forceFull ? "full" : (string.IsNullOrWhiteSpace(deltaMode) ? "atlas" : deltaMode.Trim().ToLowerInvariant());

            if (!forceFull && _prefetchSlots.TryRemove(key, out var slot) && slot.Ready && slot.Delta != null)
            {
                long age = Environment.TickCount64 - slot.CapturedTick;
                if (age >= 0 && age <= Math.Clamp(maxAgeMs, 50, 5000) && string.Equals(slot.DeltaMode, mode, StringComparison.OrdinalIgnoreCase))
                {
                    if (slot.Grid32 != null) _pipelineBaselines[key] = slot.Grid32;
                    if (slot.Delta.DiffRatio >= 0.004) MarkVisualChange(hwnd, slot.Delta.DiffRatio);
                    Interlocked.Increment(ref _prefetchHits);
                    sw.Stop();
                    return new
                    {
                        ok = true,
                        hwnd = key,
                        prefetchHit = true,
                        prefetchAgeMs = age,
                        prefetchBackgroundMs = slot.PrefetchMs,
                        consumeMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                        prefetchStats = new { triggers = Volatile.Read(ref _prefetchTriggers), hits = Volatile.Read(ref _prefetchHits) },
                        temporal = GetTemporalState(hwnd),
                        delta = slot.Delta
                    };
                }
            }

            if (waitChangeMs > 0)
            {
                long curDirty = 0;
                try { curDirty = _dirtyGenProvider(hwnd); } catch { }
                WaitForChangeEvent(hwnd, curDirty, Math.Clamp(waitChangeMs, 1, 2000), CancellationToken.None);
            }

            var frame = TryGetWarmFrame(hwnd, maxAgeMs: 60) ?? _frameProvider(hwnd);
            if (frame == null || frame.Width <= 0 || frame.Height <= 0)
                throw new CuaException("CAPTURE_FAILED", $"Failed to capture frame for window 0x{key:X}.");

            byte[]? prevGrid = null;
            if (!forceFull) _pipelineBaselines.TryGetValue(key, out prevGrid);
            var nextGrid = VisionEngine.ComputeLumaGrid32(frame);
            var deltaPayload = VisionEngine.EncodeMultiTileDelta(frame, prevGrid, mode, maxWidth, quality);
            _pipelineBaselines[key] = nextGrid;
            if (deltaPayload.DiffRatio >= 0.004) MarkVisualChange(hwnd, deltaPayload.DiffRatio);
            sw.Stop();

            return new
            {
                ok = true,
                hwnd = key,
                prefetchHit = false,
                prefetchAgeMs = 0L,
                prefetchBackgroundMs = 0.0,
                consumeMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                prefetchStats = new { triggers = Volatile.Read(ref _prefetchTriggers), hits = Volatile.Read(ref _prefetchHits) },
                temporal = GetTemporalState(hwnd),
                delta = deltaPayload
            };
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var kv in _sessions.ToArray())
            {
                if (_sessions.TryRemove(kv.Key, out var s))
                    s.Dispose();
            }
            foreach (var kv in _subscribers.ToArray())
            {
                if (_subscribers.TryRemove(kv.Key, out var ch))
                    ch.Writer.TryComplete();
            }
        }
    }
}

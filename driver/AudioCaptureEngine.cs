using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;

namespace WinCuaDriver
{
    public sealed class AudioChunkEvent
    {
        public long Seq { get; init; }
        public long TimestampMs { get; init; }
        public int SampleRate { get; init; }
        public int Channels { get; init; }
        public double RmsLevel { get; init; }
        public bool VoiceActive { get; init; }
        public int ByteLength { get; init; }
        public string PcmBase64 { get; init; } = string.Empty;
    }

    /// <summary>
    /// WinCUA v6.0 Zero-Dependency Native Windows Microphone Continuous Audio Streamer (winmm.dll waveIn).
    /// - Captures 16kHz 16-bit mono PCM in 100ms low-latency buffers directly inside WinCuaDriver.exe.
    /// - Built-in energy RMS VAD (Voice Activity Detection) so silent frames never waste cloud/LLM bandwidth.
    /// - Feeds Gemini Live API / real-time voice-action steering loops via WebSocket /live or RPC audio_poll.
    /// </summary>
    public sealed class AudioCaptureEngine : IDisposable
    {
        private const int DefaultSampleRate = 16000;
        private const int DefaultChannels = 1;
        private const int BitsPerSample = 16;
        private const int BufferCount = 4;
        private const int ChunkMs = 100;

        private const int WHDR_DONE = 0x00000001;
        private const int CALLBACK_FUNCTION = 0x00030000;
        private const int WIM_DATA = 0x3C0;
        private const int WAVE_MAPPER = -1;

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEHDR
        {
            public IntPtr lpData;
            public uint dwBufferLength;
            public uint dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags;
            public uint dwLoops;
            public IntPtr lpNext;
            public IntPtr reserved;
        }

        private delegate void WaveInProc(IntPtr hwi, int uMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2);

        [DllImport("winmm.dll")]
        private static extern int waveInGetNumDevs();

        [DllImport("winmm.dll")]
        private static extern int waveInOpen(out IntPtr hWaveIn, int uDeviceID, ref WAVEFORMATEX lpFormat, WaveInProc dwCallback, IntPtr dwInstance, int dwFlags);

        [DllImport("winmm.dll")]
        private static extern int waveInPrepareHeader(IntPtr hWaveIn, IntPtr lpWaveInHdr, int uSize);

        [DllImport("winmm.dll")]
        private static extern int waveInUnprepareHeader(IntPtr hWaveIn, IntPtr lpWaveInHdr, int uSize);

        [DllImport("winmm.dll")]
        private static extern int waveInAddBuffer(IntPtr hWaveIn, IntPtr lpWaveInHdr, int uSize);

        [DllImport("winmm.dll")]
        private static extern int waveInStart(IntPtr hWaveIn);

        [DllImport("winmm.dll")]
        private static extern int waveInStop(IntPtr hWaveIn);

        [DllImport("winmm.dll")]
        private static extern int waveInReset(IntPtr hWaveIn);

        [DllImport("winmm.dll")]
        private static extern int waveInClose(IntPtr hWaveIn);

        private readonly object _lock = new();
        private IntPtr _hWaveIn = IntPtr.Zero;
        private WaveInProc? _callbackPin;
        private readonly List<IntPtr> _hdrPtrs = new();
        private readonly List<IntPtr> _bufPtrs = new();
        private volatile bool _running;
        private volatile bool _disposed;
        private volatile int _sampleRate = DefaultSampleRate;
        private double _vadThreshold = 0.015;
        private volatile bool _emitSilence;
        private long _sessionGen;
        private int _inCallback;

        private long _seq;
        private long _totalChunks;
        private long _voiceChunks;
        private double _lastRms;

        private readonly ConcurrentQueue<AudioChunkEvent> _recent = new();
        private readonly ConcurrentDictionary<Guid, Channel<AudioChunkEvent>> _subscribers = new();
        private const int MaxRecent = 80;

        public object Start(int sampleRate = DefaultSampleRate, double vadThreshold = 0.015, bool emitSilence = false)
        {
            lock (_lock)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(AudioCaptureEngine));
                if (_running)
                {
                    _vadThreshold = Math.Clamp(vadThreshold, 0.001, 0.5);
                    _emitSilence = emitSilence;
                    return new { ok = true, alreadyRunning = true, sampleRate = _sampleRate, deviceCount = SafeGetDeviceCount() };
                }

                int devs = SafeGetDeviceCount();
                if (devs <= 0)
                {
                    return new
                    {
                        ok = false,
                        code = "NO_AUDIO_DEVICE",
                        message = "No Windows microphone capture device detected (waveInGetNumDevs=0).",
                        deviceCount = 0
                    };
                }

                _sampleRate = Math.Clamp(sampleRate, 8000, 48000);
                _vadThreshold = Math.Clamp(vadThreshold, 0.001, 0.5);
                _emitSilence = emitSilence;

                var fmt = new WAVEFORMATEX
                {
                    wFormatTag = 1, // PCM
                    nChannels = DefaultChannels,
                    nSamplesPerSec = (uint)_sampleRate,
                    wBitsPerSample = BitsPerSample,
                    nBlockAlign = (ushort)(DefaultChannels * (BitsPerSample / 8)),
                    nAvgBytesPerSec = (uint)(_sampleRate * DefaultChannels * (BitsPerSample / 8)),
                    cbSize = 0
                };

                _callbackPin = OnWaveInCallback;
                int openRes = waveInOpen(out _hWaveIn, WAVE_MAPPER, ref fmt, _callbackPin, IntPtr.Zero, CALLBACK_FUNCTION);
                if (openRes != 0 || _hWaveIn == IntPtr.Zero)
                {
                    return new
                    {
                        ok = false,
                        code = "AUDIO_OPEN_FAILED",
                        message = $"waveInOpen failed with MMRESULT={openRes}.",
                        deviceCount = devs
                    };
                }

                int blockAlign = DefaultChannels * (BitsPerSample / 8);
                int chunkBytes = ((_sampleRate * ChunkMs) / 1000) * blockAlign;
                if (chunkBytes < blockAlign) chunkBytes = blockAlign;
                int hdrSize = Marshal.SizeOf<WAVEHDR>();
                long gen = Interlocked.Increment(ref _sessionGen);
                try
                {
                    for (int i = 0; i < BufferCount; i++)
                    {
                        IntPtr dataPtr = Marshal.AllocHGlobal(chunkBytes);
                        IntPtr hdrPtr = Marshal.AllocHGlobal(hdrSize);
                        var hdr = new WAVEHDR
                        {
                            lpData = dataPtr,
                            dwBufferLength = (uint)chunkBytes,
                            dwFlags = 0
                        };
                        Marshal.StructureToPtr(hdr, hdrPtr, false);
                        _bufPtrs.Add(dataPtr);
                        _hdrPtrs.Add(hdrPtr);
                        int prepRes = waveInPrepareHeader(_hWaveIn, hdrPtr, hdrSize);
                        int addRes = prepRes == 0 ? waveInAddBuffer(_hWaveIn, hdrPtr, hdrSize) : prepRes;
                        if (addRes != 0)
                        {
                            StopLocked();
                            return new { ok = false, code = "AUDIO_BUFFER_FAILED", message = $"waveIn prepare/add buffer failed with MMRESULT={addRes}." };
                        }
                    }
                }
                catch (Exception ex)
                {
                    StopLocked();
                    return new { ok = false, code = "AUDIO_ALLOC_FAILED", message = ex.Message };
                }

                _running = true;
                int startRes = waveInStart(_hWaveIn);
                if (startRes != 0)
                {
                    StopLocked();
                    return new
                    {
                        ok = false,
                        code = "AUDIO_START_FAILED",
                        message = $"waveInStart failed with MMRESULT={startRes}."
                    };
                }

                return new
                {
                    ok = true,
                    running = true,
                    sampleRate = _sampleRate,
                    channels = DefaultChannels,
                    bitsPerSample = BitsPerSample,
                    chunkMs = ChunkMs,
                    vadThreshold = _vadThreshold,
                    emitSilence = _emitSilence,
                    deviceCount = devs
                };
            }
        }

        public object Stop()
        {
            lock (_lock)
            {
                bool was = _running;
                StopLocked();
                return new { ok = true, stopped = was, running = false };
            }
        }

        public object GetStatus()
        {
            lock (_lock)
            {
                return new
                {
                    ok = true,
                    running = _running,
                    deviceCount = SafeGetDeviceCount(),
                    sampleRate = _sampleRate,
                    channels = DefaultChannels,
                    vadThreshold = _vadThreshold,
                    emitSilence = _emitSilence,
                    totalChunks = Volatile.Read(ref _totalChunks),
                    voiceChunks = Volatile.Read(ref _voiceChunks),
                    lastRms = Math.Round(Volatile.Read(ref _lastRms), 4),
                    latestSeq = Volatile.Read(ref _seq),
                    subscribers = _subscribers.Count
                };
            }
        }

        public object Poll(long sinceSeq = 0, int limit = 20, bool voiceOnly = false)
        {
            var items = new List<object>();
            foreach (var c in _recent)
            {
                if (c.Seq <= sinceSeq) continue;
                if (voiceOnly && !c.VoiceActive) continue;
                items.Add(new
                {
                    seq = c.Seq,
                    timestampMs = c.TimestampMs,
                    sampleRate = c.SampleRate,
                    channels = c.Channels,
                    rmsLevel = Math.Round(c.RmsLevel, 4),
                    voiceActive = c.VoiceActive,
                    byteLength = c.ByteLength,
                    pcmBase64 = c.PcmBase64
                });
                if (items.Count >= Math.Clamp(limit, 1, 80)) break;
            }
            return new
            {
                ok = true,
                running = _running,
                latestSeq = Volatile.Read(ref _seq),
                count = items.Count,
                chunks = items
            };
        }

        public (Guid SubId, ChannelReader<AudioChunkEvent> Reader) Subscribe()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(AudioCaptureEngine));
            var id = Guid.NewGuid();
            var ch = Channel.CreateBounded<AudioChunkEvent>(new BoundedChannelOptions(32)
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

        private void OnWaveInCallback(IntPtr hwi, int uMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2)
        {
            if (uMsg != WIM_DATA || !_running || dwParam1 == IntPtr.Zero) return;
            Interlocked.Increment(ref _inCallback);
            long myGen = Volatile.Read(ref _sessionGen);
            try
            {
                if (!_running || myGen != Volatile.Read(ref _sessionGen)) return;
                var hdr = Marshal.PtrToStructure<WAVEHDR>(dwParam1);
                int recorded = (int)hdr.dwBytesRecorded;
                if (recorded > 0 && hdr.lpData != IntPtr.Zero)
                {
                    byte[] pcm = new byte[recorded];
                    Marshal.Copy(hdr.lpData, pcm, 0, recorded);
                    double rms = ComputePcm16Rms(pcm);
                    Volatile.Write(ref _lastRms, rms);
                    bool active = rms >= Volatile.Read(ref _vadThreshold);
                    Interlocked.Increment(ref _totalChunks);
                    if (active) Interlocked.Increment(ref _voiceChunks);

                    if (active || _emitSilence)
                    {
                        long seq = Interlocked.Increment(ref _seq);
                        var ev = new AudioChunkEvent
                        {
                            Seq = seq,
                            TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                            SampleRate = _sampleRate,
                            Channels = DefaultChannels,
                            RmsLevel = rms,
                            VoiceActive = active,
                            ByteLength = recorded,
                            PcmBase64 = Convert.ToBase64String(pcm)
                        };
                        _recent.Enqueue(ev);
                        while (_recent.Count > MaxRecent) _recent.TryDequeue(out _);
                        foreach (var sub in _subscribers.Values)
                            sub.Writer.TryWrite(ev);
                    }
                }

                if (_running && hwi != IntPtr.Zero && myGen == Volatile.Read(ref _sessionGen))
                {
                    IntPtr hdrPtr = dwParam1;
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        lock (_lock)
                        {
                            if (_running && _hWaveIn == hwi && myGen == Volatile.Read(ref _sessionGen))
                            {
                                try { waveInAddBuffer(_hWaveIn, hdrPtr, Marshal.SizeOf<WAVEHDR>()); } catch { }
                            }
                        }
                    });
                }
            }
            catch { }
            finally
            {
                Interlocked.Decrement(ref _inCallback);
            }
        }

        private static double ComputePcm16Rms(byte[] pcm)
        {
            int samples = pcm.Length / 2;
            if (samples <= 0) return 0.0;
            double sumSq = 0.0;
            for (int i = 0; i < samples; i++)
            {
                short s = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8));
                double norm = s / 32768.0;
                sumSq += norm * norm;
            }
            return Math.Sqrt(sumSq / samples);
        }

        private void StopLocked()
        {
            _running = false;
            Interlocked.Increment(ref _sessionGen);
            if (_hWaveIn != IntPtr.Zero)
            {
                IntPtr h = _hWaveIn;
                _hWaveIn = IntPtr.Zero;
                try { waveInStop(h); } catch { }
                try { waveInReset(h); } catch { }
                // Wait briefly for in-flight WIM_DATA callbacks to drain before freeing unmanaged headers
                int spins = 0;
                while (Volatile.Read(ref _inCallback) > 0 && spins++ < 50) Thread.Sleep(4);
                int hdrSize = Marshal.SizeOf<WAVEHDR>();
                foreach (var hp in _hdrPtrs)
                {
                    try { waveInUnprepareHeader(h, hp, hdrSize); } catch { }
                }
                try { waveInClose(h); } catch { }
            }
            foreach (var hp in _hdrPtrs) { try { Marshal.FreeHGlobal(hp); } catch { } }
            foreach (var bp in _bufPtrs) { try { Marshal.FreeHGlobal(bp); } catch { } }
            _hdrPtrs.Clear();
            _bufPtrs.Clear();
        }

        private static int SafeGetDeviceCount()
        {
            try { return waveInGetNumDevs(); } catch { return 0; }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (_lock) StopLocked();
            foreach (var kv in _subscribers.ToArray())
            {
                if (_subscribers.TryRemove(kv.Key, out var ch))
                    ch.Writer.TryComplete();
            }
        }
    }
}

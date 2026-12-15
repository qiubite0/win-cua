using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace WinCuaDriver
{
    public sealed class OsReactorEvent
    {
        public long Seq { get; init; }
        public long TimestampMs { get; init; }
        public string Kind { get; init; } = string.Empty; // "file_created" | "file_changed" | "file_renamed" | "clipboard_changed"
        public string WatchId { get; init; } = string.Empty;
        public string? Path { get; init; }
        public string? Detail { get; init; }
    }

    /// <summary>
    /// WinCUA v6.0 Zero-Polling OS Event Reactor (FileSystemWatcher + Clipboard Sequence Watcher).
    /// Wakes agents instantaneously when Revit/CAD finishes exporting a DWG/Excel, a browser download lands,
    /// or clipboard contents change — eliminating blind polling loops.
    /// </summary>
    public sealed class OsEventReactor : IDisposable
    {
        [DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();

        private sealed class FileWatchEntry : IDisposable
        {
            public string Id { get; init; } = string.Empty;
            public string Directory { get; init; } = string.Empty;
            public string Filter { get; init; } = "*.*";
            public FileSystemWatcher Watcher { get; init; } = null!;
            public void Dispose() { try { Watcher.EnableRaisingEvents = false; Watcher.Dispose(); } catch { } }
        }

        private readonly ConcurrentDictionary<string, FileWatchEntry> _fileWatches = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentQueue<OsReactorEvent> _events = new();
        private readonly ManualResetEventSlim _signal = new(false);
        private const int MaxEvents = 256;

        private readonly object _clipLock = new();
        private long _seq;
        private uint _lastClipSeq;
        private volatile bool _clipWatchEnabled;
        private Thread? _clipThread;
        private readonly CancellationTokenSource _cts = new();
        private volatile bool _disposed;

        public OsEventReactor()
        {
            try { _lastClipSeq = GetClipboardSequenceNumber(); } catch { }
        }

        public object AddFileWatch(string? id, string directory, string? filter = "*.*", bool includeSubdirectories = false)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(OsEventReactor));
            if (string.IsNullOrWhiteSpace(directory))
                throw new CuaException("INVALID_ARGUMENT", "watch_file requires a directory path.");

            string expanded = Environment.ExpandEnvironmentVariables(directory.Trim());
            if (expanded.Equals("desktop", StringComparison.OrdinalIgnoreCase))
                expanded = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            else if (expanded.Equals("downloads", StringComparison.OrdinalIgnoreCase))
                expanded = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

            if (!Directory.Exists(expanded))
                throw new CuaException("DIRECTORY_NOT_FOUND", $"Directory not found: {expanded}");

            string watchId = string.IsNullOrWhiteSpace(id) ? $"fw_{Guid.NewGuid():N}"[..12] : id.Trim();
            string flt = string.IsNullOrWhiteSpace(filter) ? "*.*" : filter.Trim();

            var fsw = new FileSystemWatcher(expanded, flt)
            {
                IncludeSubdirectories = includeSubdirectories,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size
            };
            fsw.Created += (_, e) => Emit("file_created", watchId, e.FullPath, e.Name);
            fsw.Changed += (_, e) => Emit("file_changed", watchId, e.FullPath, e.Name);
            fsw.Renamed += (_, e) => Emit("file_renamed", watchId, e.FullPath, $"{e.OldName} -> {e.Name}");
            fsw.Error += (_, e) => Emit("file_watch_error", watchId, expanded, e.GetException()?.Message);

            try
            {
                fsw.EnableRaisingEvents = true;
            }
            catch
            {
                fsw.Dispose();
                throw;
            }

            var newEntry = new FileWatchEntry
            {
                Id = watchId,
                Directory = expanded,
                Filter = flt,
                Watcher = fsw
            };

            FileWatchEntry? replaced = null;
            _fileWatches.AddOrUpdate(watchId, newEntry, (_, old) => { replaced = old; return newEntry; });
            replaced?.Dispose();

            return new
            {
                ok = true,
                id = watchId,
                directory = expanded,
                filter = flt,
                includeSubdirectories
            };
        }

        public object RemoveFileWatch(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return new { ok = true, removed = false };
            if (_fileWatches.TryRemove(id.Trim(), out var entry))
            {
                entry.Dispose();
                return new { ok = true, id = id.Trim(), removed = true };
            }
            return new { ok = true, id = id.Trim(), removed = false };
        }

        public object WaitForFile(string directory, string? filter = "*.*", int timeoutMs = 15000, CancellationToken ct = default)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(OsEventReactor));
            long baseSeq = Volatile.Read(ref _seq);
            string tempId = $"wait_{Guid.NewGuid():N}"[..12];
            AddFileWatch(tempId, directory, filter, includeSubdirectories: false);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
            try
            {
                var sw = Stopwatch.StartNew();
                int limitMs = Math.Clamp(timeoutMs, 100, 600000);
                while (sw.ElapsedMilliseconds < limitMs)
                {
                    if (ct.IsCancellationRequested)
                        throw new CuaException("USER_STOPPED", "wait_file aborted by user.");
                    if (_cts.IsCancellationRequested || _disposed) break;

                    foreach (var ev in _events)
                    {
                        if (ev.Seq > baseSeq && ev.WatchId == tempId && !string.IsNullOrWhiteSpace(ev.Path))
                        {
                            return new
                            {
                                ok = true,
                                matched = true,
                                kind = ev.Kind,
                                path = ev.Path,
                                detail = ev.Detail,
                                elapsedMs = sw.ElapsedMilliseconds
                            };
                        }
                    }
                    int wait = Math.Max(5, Math.Min(35, limitMs - (int)sw.ElapsedMilliseconds));
                    try { _signal.Wait(wait, linked.Token); }
                    catch (OperationCanceledException)
                    {
                        if (ct.IsCancellationRequested)
                            throw new CuaException("USER_STOPPED", "wait_file aborted by user.");
                        break;
                    }
                    catch (ObjectDisposedException) { break; }
                }
                return new { ok = true, matched = false, elapsedMs = sw.ElapsedMilliseconds };
            }
            finally
            {
                RemoveFileWatch(tempId);
            }
        }

        public object SetClipboardWatch(bool enabled)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(OsEventReactor));
            lock (_clipLock)
            {
                if (enabled)
                {
                    try { _lastClipSeq = GetClipboardSequenceNumber(); } catch { }
                }
                _clipWatchEnabled = enabled;
                if (enabled && _clipThread == null)
                {
                    _clipThread = new Thread(RunClipboardWatchLoop)
                    {
                        IsBackground = true,
                        Name = "WinCuaClipboardReactor"
                    };
                    _clipThread.Start();
                }
                return new { ok = true, clipboardWatchEnabled = _clipWatchEnabled, sequence = _lastClipSeq };
            }
        }

        public object PollEvents(long sinceSeq = 0, string? kind = null, int limit = 40)
        {
            var list = new List<object>();
            foreach (var ev in _events)
            {
                if (ev.Seq <= sinceSeq) continue;
                if (!string.IsNullOrWhiteSpace(kind) && !string.Equals(ev.Kind, kind, StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(new
                {
                    seq = ev.Seq,
                    timestampMs = ev.TimestampMs,
                    kind = ev.Kind,
                    watchId = ev.WatchId,
                    path = ev.Path,
                    detail = ev.Detail
                });
                if (list.Count >= Math.Clamp(limit, 1, 200)) break;
            }
            return new
            {
                ok = true,
                latestSeq = Volatile.Read(ref _seq),
                count = list.Count,
                events = list
            };
        }

        public object GetStatus()
        {
            return new
            {
                ok = true,
                fileWatchCount = _fileWatches.Count,
                fileWatches = _fileWatches.Values.Select(w => new { id = w.Id, directory = w.Directory, filter = w.Filter }).ToArray(),
                clipboardWatchEnabled = _clipWatchEnabled,
                latestSeq = Volatile.Read(ref _seq)
            };
        }

        private void RunClipboardWatchLoop()
        {
            while (!_cts.IsCancellationRequested && !_disposed)
            {
                if (_clipWatchEnabled)
                {
                    try
                    {
                        uint cur = GetClipboardSequenceNumber();
                        if (cur != _lastClipSeq)
                        {
                            _lastClipSeq = cur;
                            Emit("clipboard_changed", "clipboard", null, $"seq={cur}");
                        }
                    }
                    catch { }
                }
                try { _cts.Token.WaitHandle.WaitOne(80); } catch { break; }
            }
        }

        private void Emit(string kind, string watchId, string? path, string? detail)
        {
            long seq = Interlocked.Increment(ref _seq);
            _events.Enqueue(new OsReactorEvent
            {
                Seq = seq,
                TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Kind = kind,
                WatchId = watchId,
                Path = path,
                Detail = detail
            });
            while (_events.Count > MaxEvents) _events.TryDequeue(out _);
            try { _signal.Set(); } catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts.Cancel(); } catch { }
            foreach (var kv in _fileWatches.ToArray())
            {
                if (_fileWatches.TryRemove(kv.Key, out var entry))
                    entry.Dispose();
            }
            try { _clipThread?.Join(250); } catch { }
            try { _cts.Dispose(); } catch { }
            try { _signal.Dispose(); } catch { }
        }
    }
}

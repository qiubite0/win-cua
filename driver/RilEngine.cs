using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;

namespace WinCuaDriver
{
    public sealed class RilCommand
    {
        public string Verb { get; init; } = string.Empty;
        public string ArgsRaw { get; init; } = string.Empty;
        public string RawText { get; init; } = string.Empty;
        public bool WasStreamedText { get; init; }
        public int StreamedChars { get; init; }
    }

    public sealed class RilExecOptions
    {
        public IntPtr Hwnd { get; init; }
        public string CoordSpace { get; init; } = "norm1000"; // "norm1000" | "pixel"
        public string? Speed { get; init; }
        public bool StopOnError { get; init; } = true;
        public int DedupWindowMs { get; init; } = 0;
        public bool PrefetchAfter { get; init; } = true;
        public string CaptureDir { get; init; } = string.Empty;
    }

    /// <summary>
    /// WinCUA v7.0 FlashCore Hybrid RIL (Real-time Interaction Language) Engine.
    /// Compresses 50-120 token JSON/XML tool calls into 4-9 token compact commands while
    /// fusing pixel coordinates, SoM badges (#14), UIA3 semantics (a!Export), and 35ms RAM OCR (o!OK).
    /// Supports both batch execution and true token-by-token streaming execution (including live typing
    /// as characters arrive inside «t!"...» before the closing » token).
    /// </summary>
    public sealed class RilEngine
    {
        private sealed class RilStreamSession
        {
            public readonly object SyncLock = new();
            public readonly string Id;
            public readonly RilExecOptions Options;
            public readonly Stopwatch TotalSw = Stopwatch.StartNew();
            public long? FirstActionElapsedMs;
            public int CommandsExecuted;
            public int StreamedCharsTyped;
            public bool Done;
            public string? DoneSummary;
            public readonly List<object> Results = new();
            public readonly StringBuilder FullInput = new();

            // Lexer state machine
            public int State; // 0=Idle, 1=PendingOpenAngle('<'), 2=InCmdHeader, 3=InCmdArgs, 4=InString, 5=InStringEscape, 6=PendingCloseAngle('>')
            public readonly StringBuilder VerbBuf = new();
            public readonly StringBuilder ArgsBuf = new();
            public readonly StringBuilder RawBuf = new();
            public readonly StringBuilder StreamPendingText = new();
            public bool IsStreamingTypeCmd;
            public bool TypeClearFirst;
            public int? TypeTargetNodeId;
            public bool TypeAlreadyStarted;
            public bool Closed;

            public RilStreamSession(string id, RilExecOptions options)
            {
                Id = id;
                Options = options;
            }
        }

        private readonly SafetyGuard _guard;
        private readonly UiaEngine _uia;
        private readonly ConcurrentDictionary<string, RilStreamSession> _sessions = new(StringComparer.Ordinal);

        public RilEngine(SafetyGuard guard, UiaEngine uia)
        {
            _guard = guard ?? throw new ArgumentNullException(nameof(guard));
            _uia = uia ?? throw new ArgumentNullException(nameof(uia));
        }

        public static List<RilCommand> ParseCommands(string input)
        {
            var list = new List<RilCommand>();
            if (string.IsNullOrEmpty(input)) return list;

            int state = 0; // 0=idle, 1=saw '<', 2=verb, 3=args, 4=string, 5=escape, 6=saw '>'
            var verb = new StringBuilder();
            var args = new StringBuilder();
            var raw = new StringBuilder();

            for (int i = 0; i < input.Length; i++)
            {
                char ch = input[i];
                switch (state)
                {
                    case 0:
                        if (ch == '«')
                        {
                            verb.Clear(); args.Clear(); raw.Clear(); raw.Append(ch);
                            state = 2;
                        }
                        else if (ch == '<')
                        {
                            state = 1;
                        }
                        break;
                    case 1:
                        if (ch == '<')
                        {
                            verb.Clear(); args.Clear(); raw.Clear(); raw.Append("<<");
                            state = 2;
                        }
                        else if (ch == '«')
                        {
                            verb.Clear(); args.Clear(); raw.Clear(); raw.Append(ch);
                            state = 2;
                        }
                        else
                        {
                            state = 0;
                        }
                        break;
                    case 2:
                        raw.Append(ch);
                        if (ch == '!')
                        {
                            state = 3;
                        }
                        else if (ch == '»')
                        {
                            list.Add(new RilCommand { Verb = verb.ToString().Trim(), ArgsRaw = string.Empty, RawText = raw.ToString() });
                            state = 0;
                        }
                        else if (ch == '>')
                        {
                            state = 6;
                        }
                        else
                        {
                            verb.Append(ch);
                        }
                        break;
                    case 3:
                        raw.Append(ch);
                        if (ch == '"')
                        {
                            args.Append(ch);
                            state = 4;
                        }
                        else if (ch == '»')
                        {
                            list.Add(new RilCommand { Verb = verb.ToString().Trim(), ArgsRaw = args.ToString().Trim(), RawText = raw.ToString() });
                            state = 0;
                        }
                        else if (ch == '>')
                        {
                            // Peek next char for '>>' terminator (so '>' inside drag '100,200>480,200' works cleanly!)
                            if (i + 1 < input.Length && input[i + 1] == '>')
                            {
                                raw.Append('>');
                                i++;
                                list.Add(new RilCommand { Verb = verb.ToString().Trim(), ArgsRaw = args.ToString().Trim(), RawText = raw.ToString() });
                                state = 0;
                            }
                            else
                            {
                                args.Append(ch);
                            }
                        }
                        else
                        {
                            args.Append(ch);
                        }
                        break;
                    case 4:
                        raw.Append(ch);
                        if (ch == '\\')
                        {
                            args.Append(ch);
                            state = 5;
                        }
                        else if (ch == '"')
                        {
                            args.Append(ch);
                            state = 3;
                        }
                        else
                        {
                            args.Append(ch);
                        }
                        break;
                    case 5:
                        raw.Append(ch);
                        args.Append(ch);
                        state = 4;
                        break;
                    case 6:
                        raw.Append(ch);
                        if (ch == '>')
                        {
                            list.Add(new RilCommand { Verb = verb.ToString().Trim(), ArgsRaw = args.ToString().Trim(), RawText = raw.ToString() });
                            state = 0;
                        }
                        else
                        {
                            verb.Append('>').Append(ch);
                            state = 2;
                        }
                        break;
                }
            }
            return list;
        }

        public object ExecuteBatch(string rilText, RilExecOptions options)
        {
            var sw = Stopwatch.StartNew();
            var prevSpeed = _guard.Speed;
            if (!string.IsNullOrWhiteSpace(options.Speed))
                _guard.SetSpeedProfile(options.Speed);

            var commands = ParseCommands(rilText ?? string.Empty);
            var results = new List<object>();
            var steered = new List<SteerDirective>();
            bool allOk = true;
            bool done = false;
            string? doneSummary = null;
            int executed = 0;

            try
            {
                for (int i = 0; i < commands.Count; i++)
                {
                    _guard.ThrowIfStopped();
                    var dirs = _guard.DrainSteerDirectives();
                    if (dirs.Count > 0)
                    {
                        steered.AddRange(dirs);
                        if (dirs.Any(d => d.Kind == "abort" || d.Kind == "stop"))
                            throw new CuaException("USER_STOPPED", "Aborted by live steer directive during RIL execution.");
                        if (dirs.Any(d => d.Kind == "skip"))
                        {
                            results.Add(new { step = i, verb = commands[i].Verb, skipped = true, reason = "steer_skip" });
                            continue;
                        }
                    }

                    var cmd = commands[i];
                    var stepSw = Stopwatch.StartNew();
                    try
                    {
                        var (res, isDone, summary) = ExecuteSingleCommand(cmd, options);
                        stepSw.Stop();
                        executed++;
                        results.Add(new { step = i, verb = cmd.Verb, raw = cmd.RawText, ok = true, elapsedMs = Math.Round(stepSw.Elapsed.TotalMilliseconds, 2), result = res });
                        if (isDone)
                        {
                            done = true;
                            doneSummary = summary;
                            break;
                        }
                    }
                    catch (CuaException cex) when (cex.Code == "USER_STOPPED")
                    {
                        allOk = false;
                        results.Add(new { step = i, verb = cmd.Verb, raw = cmd.RawText, ok = false, code = cex.Code, error = cex.Message });
                        throw;
                    }
                    catch (Exception ex)
                    {
                        allOk = false;
                        results.Add(new { step = i, verb = cmd.Verb, raw = cmd.RawText, ok = false, error = ex.Message, elapsedMs = Math.Round(stepSw.Elapsed.TotalMilliseconds, 2) });
                        if (options.StopOnError) break;
                    }
                }
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(options.Speed))
                    _guard.SetSpeedProfile(prevSpeed.Name, prevSpeed.CursorPxPerSec, prevSpeed.SettleMs, prevSpeed.ClickHoldMs, prevSpeed.TypeIntervalMs, prevSpeed.NonBlockingCursor);
            }

            if (options.PrefetchAfter && options.Hwnd != IntPtr.Zero && executed > 0 && !done)
            {
                _uia.Stream.TriggerPostActionPrefetch(options.Hwnd);
            }

            sw.Stop();
            var stats = EstimateTokenSavings(rilText ?? string.Empty, commands.Count);
            double totalMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
            return new
            {
                ok = allOk,
                done,
                summary = doneSummary,
                parsedCount = commands.Count,
                executedCount = executed,
                elapsedMs = totalMs,
                avgStepMs = executed > 0 ? Math.Round(sw.Elapsed.TotalMilliseconds / executed, 3) : 0.0,
                tokenStats = stats,
                steered,
                temporal = options.Hwnd != IntPtr.Zero ? _uia.Stream.GetTemporalState(options.Hwnd) : null,
                results
            };
        }

        public object OpenStream(RilExecOptions options)
        {
            CleanupStaleSessions();
            string id = "ril_" + Guid.NewGuid().ToString("N")[..12];
            var sess = new RilStreamSession(id, options);
            _sessions[id] = sess;
            return new
            {
                ok = true,
                sessionId = id,
                hwnd = options.Hwnd.ToInt64(),
                coordSpace = options.CoordSpace
            };
        }

        public object PushStreamChunk(string sessionId, string chunk, bool flush = false)
        {
            if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryGetValue(sessionId, out var s))
                throw new CuaException("SESSION_NOT_FOUND", $"RIL stream session '{sessionId}' not found.");
            if (s.Closed)
                throw new CuaException("SESSION_CLOSED", $"RIL stream session '{sessionId}' is already closed.");

            _guard.ThrowIfStopped();
            var stepResults = new List<object>();
            int typedNow = 0;

            lock (s.SyncLock)
            {
                if (s.Closed)
                    throw new CuaException("SESSION_CLOSED", $"RIL stream session '{sessionId}' is already closed.");

                if (!string.IsNullOrEmpty(chunk))
                {
                    s.FullInput.Append(chunk);
                    ProcessStreamChunk(s, chunk, stepResults, ref typedNow);
                }

                if (s.IsStreamingTypeCmd && s.StreamPendingText.Length > 0)
                {
                    typedNow += FlushStreamingTypeText(s, stepResults);
                }
            }

            if (flush && s.Options.PrefetchAfter && s.Options.Hwnd != IntPtr.Zero && (stepResults.Count > 0 || typedNow > 0) && !s.Done)
            {
                _uia.Stream.TriggerPostActionPrefetch(s.Options.Hwnd);
            }

            return new
            {
                ok = true,
                sessionId,
                done = s.Done,
                summary = s.DoneSummary,
                executedInChunk = stepResults.Count,
                typedCharsInChunk = typedNow,
                totalCommandsExecuted = s.CommandsExecuted,
                totalStreamedChars = s.StreamedCharsTyped,
                firstActionElapsedMs = s.FirstActionElapsedMs,
                elapsedMs = Math.Round(s.TotalSw.Elapsed.TotalMilliseconds, 2),
                results = stepResults
            };
        }

        public object CloseStream(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId) || !_sessions.TryRemove(sessionId, out var s))
                return new { ok = true, sessionId, alreadyClosed = true };

            int tailTyped = 0;
            lock (s.SyncLock)
            {
                s.Closed = true;
                var tailResults = new List<object>();
                if (s.IsStreamingTypeCmd && s.StreamPendingText.Length > 0 && !_guard.BatchToken.IsCancellationRequested)
                {
                    try { tailTyped = FlushStreamingTypeText(s, tailResults); } catch { }
                }
            }

            if (s.Options.PrefetchAfter && s.Options.Hwnd != IntPtr.Zero && s.CommandsExecuted > 0 && !s.Done)
            {
                _uia.Stream.TriggerPostActionPrefetch(s.Options.Hwnd);
            }

            s.TotalSw.Stop();
            var stats = EstimateTokenSavings(s.FullInput.ToString(), Math.Max(1, s.CommandsExecuted));
            return new
            {
                ok = true,
                sessionId,
                done = s.Done,
                summary = s.DoneSummary,
                totalCommandsExecuted = s.CommandsExecuted,
                totalStreamedChars = s.StreamedCharsTyped,
                tailTypedChars = tailTyped,
                firstActionElapsedMs = s.FirstActionElapsedMs,
                totalElapsedMs = Math.Round(s.TotalSw.Elapsed.TotalMilliseconds, 2),
                tokenStats = stats,
                temporal = s.Options.Hwnd != IntPtr.Zero ? _uia.Stream.GetTemporalState(s.Options.Hwnd) : null,
                results = s.Results
            };
        }

        private void ProcessStreamChunk(RilStreamSession s, string chunk, List<object> chunkResults, ref int typedNow)
        {
            for (int i = 0; i < chunk.Length; i++)
            {
                _guard.ThrowIfStopped();
                char ch = chunk[i];

                switch (s.State)
                {
                    case 0: // Idle
                        if (ch == '«')
                        {
                            ResetLexerBuffers(s);
                            s.RawBuf.Append(ch);
                            s.State = 2;
                        }
                        else if (ch == '<')
                        {
                            s.State = 1;
                        }
                        break;

                    case 1: // Saw single '<'
                        if (ch == '<')
                        {
                            ResetLexerBuffers(s);
                            s.RawBuf.Append("<<");
                            s.State = 2;
                        }
                        else if (ch == '«')
                        {
                            ResetLexerBuffers(s);
                            s.RawBuf.Append(ch);
                            s.State = 2;
                        }
                        else
                        {
                            s.State = 0;
                        }
                        break;

                    case 2: // In verb
                        s.RawBuf.Append(ch);
                        if (ch == '!')
                        {
                            string v = s.VerbBuf.ToString().Trim().ToLowerInvariant();
                            s.IsStreamingTypeCmd = v == "t" || v == "type" || v == "t+" || v == "type+";
                            s.TypeClearFirst = v == "t+" || v == "type+";
                            s.TypeTargetNodeId = null;
                            s.TypeAlreadyStarted = false;
                            s.State = 3;
                        }
                        else if (ch == '»')
                        {
                            DispatchCompletedStreamCommand(s, chunkResults);
                            s.State = 0;
                        }
                        else if (ch == '>')
                        {
                            s.State = 6;
                        }
                        else
                        {
                            s.VerbBuf.Append(ch);
                        }
                        break;

                    case 3: // In args (outside string)
                        s.RawBuf.Append(ch);
                        if (ch == '"')
                        {
                            if (s.IsStreamingTypeCmd)
                            {
                                // Check if prefix had a SoM/node selector like #5,
                                string pre = s.ArgsBuf.ToString().Trim().TrimEnd(',').Trim();
                                if (pre.StartsWith("#", StringComparison.Ordinal) && int.TryParse(pre.Substring(1), out int mid))
                                    s.TypeTargetNodeId = ResolveSomNodeId(s.Options.Hwnd, mid);
                            }
                            s.ArgsBuf.Append(ch);
                            s.State = 4;
                        }
                        else if (ch == '»')
                        {
                            if (s.IsStreamingTypeCmd && s.StreamPendingText.Length > 0)
                                typedNow += FlushStreamingTypeText(s, chunkResults);
                            DispatchCompletedStreamCommand(s, chunkResults);
                            s.State = 0;
                        }
                        else if (ch == '>')
                        {
                            // Wait to see if next char is '>' (for '>>') vs drag separator '>'
                            s.State = 6;
                        }
                        else
                        {
                            s.ArgsBuf.Append(ch);
                        }
                        break;

                    case 4: // Inside quoted string
                        s.RawBuf.Append(ch);
                        if (ch == '\\')
                        {
                            s.ArgsBuf.Append(ch);
                            s.State = 5;
                        }
                        else if (ch == '"')
                        {
                            s.ArgsBuf.Append(ch);
                            if (s.IsStreamingTypeCmd && s.StreamPendingText.Length > 0)
                                typedNow += FlushStreamingTypeText(s, chunkResults);
                            s.State = 3;
                        }
                        else
                        {
                            s.ArgsBuf.Append(ch);
                            if (s.IsStreamingTypeCmd)
                            {
                                s.StreamPendingText.Append(ch);
                                if (s.StreamPendingText.Length >= 4)
                                    typedNow += FlushStreamingTypeText(s, chunkResults);
                            }
                        }
                        break;

                    case 5: // Escape inside string
                        s.RawBuf.Append(ch);
                        s.ArgsBuf.Append(ch);
                        if (s.IsStreamingTypeCmd)
                        {
                            char decoded = ch switch
                            {
                                'n' => '\n',
                                'r' => '\r',
                                't' => '\t',
                                '"' => '"',
                                '\\' => '\\',
                                _ => ch
                            };
                            s.StreamPendingText.Append(decoded);
                        }
                        s.State = 4;
                        break;

                    case 6: // Saw '>' outside string (either '>>' close or drag 'x1,y1>x2,y2')
                        s.RawBuf.Append(ch);
                        if (ch == '>')
                        {
                            if (s.IsStreamingTypeCmd && s.StreamPendingText.Length > 0)
                                typedNow += FlushStreamingTypeText(s, chunkResults);
                            DispatchCompletedStreamCommand(s, chunkResults);
                            s.State = 0;
                        }
                        else
                        {
                            s.ArgsBuf.Append('>').Append(ch);
                            s.State = 3;
                        }
                        break;
                }
            }
        }

        private int FlushStreamingTypeText(RilStreamSession s, List<object> chunkResults)
        {
            if (s.StreamPendingText.Length == 0) return 0;
            _guard.ThrowIfStopped();

            string text = s.StreamPendingText.ToString();
            s.StreamPendingText.Clear();

            bool clearNow = s.TypeClearFirst && !s.TypeAlreadyStarted;
            s.TypeAlreadyStarted = true;
            if (!s.FirstActionElapsedMs.HasValue)
                s.FirstActionElapsedMs = s.TotalSw.ElapsedMilliseconds;

            var sw = Stopwatch.StartNew();
            var res = _uia.TypeText(s.Options.Hwnd, s.TypeTargetNodeId, text, clearFirst: clearNow, mode: "auto");
            sw.Stop();

            s.StreamedCharsTyped += text.Length;
            _uia.Stream.RecordAction(s.Options.Hwnd, $"stream_type({text.Length}ch)", $"t:{s.TypeTargetNodeId}");
            var item = new
            {
                streaming = true,
                verb = "t_chunk",
                chars = text.Length,
                clearFirst = clearNow,
                ok = true,
                elapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                result = res
            };
            chunkResults.Add(item);
            s.Results.Add(item);
            return text.Length;
        }

        private void DispatchCompletedStreamCommand(RilStreamSession s, List<object> chunkResults)
        {
            string verb = s.VerbBuf.ToString().Trim();
            string argsRaw = s.ArgsBuf.ToString().Trim();
            string raw = s.RawBuf.ToString();

            if (s.IsStreamingTypeCmd && s.TypeAlreadyStarted)
            {
                // All characters were already streamed live into the target window!
                s.CommandsExecuted++;
                var doneItem = new { verb, raw, ok = true, streamed = true, totalChars = s.StreamedCharsTyped };
                chunkResults.Add(doneItem);
                s.Results.Add(doneItem);
                return;
            }

            var cmd = new RilCommand { Verb = verb, ArgsRaw = argsRaw, RawText = raw };
            if (!s.FirstActionElapsedMs.HasValue)
                s.FirstActionElapsedMs = s.TotalSw.ElapsedMilliseconds;

            var sw = Stopwatch.StartNew();
            try
            {
                var (res, isDone, summary) = ExecuteSingleCommand(cmd, s.Options);
                sw.Stop();
                s.CommandsExecuted++;
                var item = new { verb, raw, ok = true, elapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2), result = res };
                chunkResults.Add(item);
                s.Results.Add(item);
                if (isDone)
                {
                    s.Done = true;
                    s.DoneSummary = summary;
                }
            }
            catch (CuaException cex) when (cex.Code == "USER_STOPPED")
            {
                throw;
            }
            catch (Exception ex)
            {
                sw.Stop();
                var item = new { verb, raw, ok = false, error = ex.Message, elapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2) };
                chunkResults.Add(item);
                s.Results.Add(item);
                if (s.Options.StopOnError) throw;
            }
        }

        private static void ResetLexerBuffers(RilStreamSession s)
        {
            s.VerbBuf.Clear();
            s.ArgsBuf.Clear();
            s.RawBuf.Clear();
            s.StreamPendingText.Clear();
            s.IsStreamingTypeCmd = false;
            s.TypeClearFirst = false;
            s.TypeTargetNodeId = null;
            s.TypeAlreadyStarted = false;
        }

        private (object result, bool isDone, string? summary) ExecuteSingleCommand(RilCommand cmd, RilExecOptions options)
        {
            string verb = cmd.Verb.Trim().ToLowerInvariant();
            string args = cmd.ArgsRaw.Trim();
            IntPtr h = options.Hwnd;

            if (verb == "done" || verb == "finish" || verb == "stop")
            {
                string summary = Unquote(args);
                return (new { ok = true, done = true, summary }, true, summary);
            }

            if (verb == "w" || verb == "wait" || verb == "sleep")
            {
                int ms = int.TryParse(args, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMs) ? parsedMs : 200;
                int clamped = Math.Clamp(ms, 0, 30000);
                if (clamped > 0)
                {
                    try { _guard.BatchToken.WaitHandle.WaitOne(clamped); }
                    catch (ObjectDisposedException) { }
                }
                _guard.ThrowIfStopped();
                return (new { ok = true, sleptMs = clamped }, false, null);
            }

            if (verb == "recall")
            {
                string cleanedStep = args.Trim().TrimStart('#', 'S', 's');
                if (!int.TryParse(cleanedStep, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedStep) || parsedStep < 1)
                    throw new CuaException("INVALID_RIL_ARGS", $"Invalid recall step '{args}'. Expected positive integer step number.");
                if (h != IntPtr.Zero) _uia.Loops.ClearLoopAlert(h);
                return (new { ok = true, recallRequested = true, step = parsedStep }, false, null);
            }

            if (h == IntPtr.Zero)
                throw new CuaException("INVALID_ARGUMENT", $"RIL command '{cmd.RawText}' requires a target hwnd.");

            string actionSig = $"{verb}:{args}";
            if (options.DedupWindowMs > 0 && (verb == "c" || verb == "click" || verb == "a" || verb == "act" || verb == "o" || verb == "ocr"))
            {
                if (_uia.Stream.ShouldDedupAction(h, actionSig, options.DedupWindowMs, out var dedupReason))
                {
                    int waitMs = Math.Min(120, Math.Max(30, options.DedupWindowMs / 2));
                    try { _guard.BatchToken.WaitHandle.WaitOne(waitMs); } catch { }
                    _guard.ThrowIfStopped();
                    return (new { ok = true, deduped = true, reason = dedupReason, waitedMs = waitMs }, false, null);
                }
            }

            object res = verb switch
            {
                "c" or "click" => ExecuteClick(h, args, "left", 1, options),
                "c2" or "dc" or "dblclick" => ExecuteClick(h, args, "left", 2, options),
                "rc" or "rclick" => ExecuteClick(h, args, "right", 1, options),
                "mc" or "mclick" => ExecuteClick(h, args, "middle", 1, options),
                "h" or "hover" => ExecuteHover(h, args, options),
                "a" or "act" => ExecuteSemanticAct(h, args, options),
                "o" or "ocr" => _uia.ClickTextInWindow(h, Unquote(args), false, 0, "left", 1, null, null, null, null, null),
                "g" or "ground" => _uia.GroundVisual(h, Unquote(args), clickAfter: true, captureDir: options.CaptureDir),
                "t" or "type" => ExecuteType(h, args, clearFirst: false),
                "t+" or "type+" => ExecuteType(h, args, clearFirst: true),
                "k" or "key" or "keys" => _uia.SendKeys(h, null, Unquote(args)),
                "d" or "drag" => ExecuteDrag(h, args, options),
                "s" or "scroll" => ExecuteScroll(h, args),
                "zi" or "inspect" => ExecuteZoomInspect(h, args, options),
                "z" or "zoom" => ExecuteZoomOrInspect(h, args, options),
                _ => throw new CuaException("UNSUPPORTED_RIL_VERB", $"Unsupported RIL verb '{cmd.Verb}'.")
            };

            _uia.Stream.RecordAction(h, cmd.RawText, actionSig);
            if (verb == "zi" || verb == "inspect" || (verb == "z" && args.Split(',').Length >= 4))
            {
                _uia.Loops.ClearLoopAlert(h);
            }
            else if (verb == "c" || verb == "click" || verb == "c2" || verb == "dc" || verb == "dblclick" ||
                     verb == "rc" || verb == "rclick" || verb == "mc" || verb == "mclick" ||
                     verb == "a" || verb == "act" || verb == "o" || verb == "ocr" ||
                     verb == "g" || verb == "ground" || verb == "t" || verb == "type" ||
                     verb == "t+" || verb == "type+" || verb == "k" || verb == "key" || verb == "keys" ||
                     verb == "d" || verb == "drag" || verb == "s" || verb == "scroll")
            {
                var loopCheck = _uia.EvaluateLoopGuard(h, actionSig);
                if (loopCheck.LoopDetected)
                {
                    return (new { ok = true, action = res, loopGuard = loopCheck }, false, null);
                }
            }
            return (res, false, null);
        }

        private object ExecuteClick(IntPtr hwnd, string args, string button, int clicks, RilExecOptions options)
        {
            if (args.StartsWith("#", StringComparison.Ordinal))
            {
                if (!int.TryParse(args.Substring(1).Trim(), out int markId))
                    throw new CuaException("INVALID_RIL_ARGS", $"Invalid SoM/node id '{args}'.");
                if (_uia.TryResolveSomMark(hwnd, markId, out var mark))
                {
                    if (mark.NodeId.HasValue && mark.NodeId.Value > 0)
                    {
                        return _uia.Click(hwnd, mark.NodeId.Value, null, null, button, clicks, "auto", force: true, allowRebind: true,
                            targetHandle: mark.TargetHandle, observationId: mark.ObservationId,
                            verifyEffect: false, selfHeal: true, settleMs: _guard.Speed.SettleMs, returnDiff: false, captureDir: options.CaptureDir);
                    }
                    return _uia.Click(hwnd, null, mark.CenterX, mark.CenterY, button, clicks, "auto", force: true, allowRebind: false,
                        verifyEffect: false, selfHeal: false, settleMs: _guard.Speed.SettleMs, returnDiff: false, captureDir: options.CaptureDir);
                }
                return _uia.Click(hwnd, markId, null, null, button, clicks, "auto", force: true, allowRebind: true,
                    verifyEffect: false, selfHeal: true, settleMs: _guard.Speed.SettleMs, returnDiff: false, captureDir: options.CaptureDir);
            }

            var (px, py) = ParseWindowPoint(hwnd, args, options.CoordSpace);
            return _uia.Click(hwnd, null, px, py, button, clicks, "auto", force: true, allowRebind: false,
                verifyEffect: false, selfHeal: false, settleMs: _guard.Speed.SettleMs, returnDiff: false, captureDir: options.CaptureDir);
        }

        private object ExecuteHover(IntPtr hwnd, string args, RilExecOptions options)
        {
            if (args.StartsWith("#", StringComparison.Ordinal) && int.TryParse(args.Substring(1).Trim(), out int markId))
            {
                if (_uia.TryResolveSomMark(hwnd, markId, out var mark))
                    return _uia.Hover(hwnd, mark.NodeId, mark.CenterX, mark.CenterY, 0);
                return _uia.Hover(hwnd, markId, null, null, 0);
            }
            var (px, py) = ParseWindowPoint(hwnd, args, options.CoordSpace);
            return _uia.Hover(hwnd, null, px, py, 0);
        }

        private object ExecuteSemanticAct(IntPtr hwnd, string args, RilExecOptions options)
        {
            string clean = Unquote(args);
            string? role = null;
            string? name = clean;
            string? automationId = null;

            int colon = clean.IndexOf(':');
            if (colon > 0 && colon < clean.Length - 1)
            {
                string left = clean.Substring(0, colon).Trim();
                string right = clean.Substring(colon + 1).Trim();
                if (left.Equals("id", StringComparison.OrdinalIgnoreCase) || left.Equals("aid", StringComparison.OrdinalIgnoreCase))
                {
                    automationId = right;
                    name = null;
                }
                else
                {
                    role = left;
                    name = right;
                }
            }

            return _uia.ActSemantic(hwnd, "click", role, name, automationId, null, null,
                verifyEffect: false, selfHeal: true, settleMs: _guard.Speed.SettleMs, returnDiff: false, captureDir: options.CaptureDir);
        }

        private object ExecuteType(IntPtr hwnd, string args, bool clearFirst)
        {
            int? nodeId = null;
            string? targetHandle = null;
            string? observationId = null;
            string textPart = args;
            if (args.StartsWith("#", StringComparison.Ordinal))
            {
                int comma = args.IndexOf(',');
                if (comma > 1 && int.TryParse(args.Substring(1, comma - 1).Trim(), out int markId))
                {
                    (nodeId, targetHandle, observationId) = ResolveSomTarget(hwnd, markId);
                    textPart = args.Substring(comma + 1).Trim();
                }
            }
            string text = Unquote(textPart);
            return _uia.TypeText(hwnd, nodeId, text, clearFirst, "auto", targetHandle: targetHandle, observationId: observationId, allowRebind: true);
        }

        private object ExecuteDrag(IntPtr hwnd, string args, RilExecOptions options)
        {
            int arrow = args.IndexOf('>');
            if (arrow > 0)
            {
                var (x1, y1) = ParseWindowPoint(hwnd, args.Substring(0, arrow).Trim(), options.CoordSpace);
                var (x2, y2) = ParseWindowPoint(hwnd, args.Substring(arrow + 1).Trim(), options.CoordSpace);
                return _uia.Drag(hwnd, x1, y1, x2, y2, "left", 10, 120);
            }
            var parts = args.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 4)
                throw new CuaException("INVALID_RIL_ARGS", $"Invalid drag args '{args}'. Expected 'x1,y1>x2,y2'.");
            var (dx1, dy1) = ConvertCoordPair(hwnd, parts[0], parts[1], options.CoordSpace);
            var (dx2, dy2) = ConvertCoordPair(hwnd, parts[2], parts[3], options.CoordSpace);
            return _uia.Drag(hwnd, dx1, dy1, dx2, dy2, "left", 10, 120);
        }

        private object ExecuteScroll(IntPtr hwnd, string args)
        {
            string clean = args.Trim().ToLowerInvariant();
            if (int.TryParse(clean, NumberStyles.Integer, CultureInfo.InvariantCulture, out int delta))
            {
                string dir = delta >= 0 ? "up" : "down";
                return _uia.Scroll(hwnd, null, dir, Math.Max(1, Math.Abs(delta)));
            }
            var parts = clean.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string direction = parts.Length > 0 ? parts[0] : "down";
            int amount = parts.Length > 1 && int.TryParse(parts[1], out var a) ? Math.Max(1, Math.Abs(a)) : 3;
            return _uia.Scroll(hwnd, null, direction, amount);
        }

        private object ExecuteZoomOrInspect(IntPtr hwnd, string args, RilExecOptions options)
        {
            var parts = args.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length >= 4)
                return ExecuteZoomInspect(hwnd, args, options);
            return ExecuteZoom(hwnd, args, options);
        }

        private object ExecuteZoomInspect(IntPtr hwnd, string args, RilExecOptions options)
        {
            var parts = args.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 4 ||
                !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double x1) ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double y1) ||
                !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double x2) ||
                !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double y2))
            {
                throw new CuaException("INVALID_RIL_ARGS", $"Invalid zoom inspect args '{args}'. Expected 'x1,y1,x2,y2[,upscale]'.");
            }
            double upscale = parts.Length >= 5 && double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double u) ? u : 2.0;
            return _uia.ZoomInspect(hwnd, x1, y1, x2, y2, options.CoordSpace, upscale, quality: 86, drawSubGrid: true);
        }

        private object ExecuteZoom(IntPtr hwnd, string args, RilExecOptions options)
        {
            var parts = args.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length >= 3)
            {
                var (px, py) = ConvertCoordPair(hwnd, parts[0], parts[1], options.CoordSpace);
                int delta = int.TryParse(parts[2], out var d) ? d : 120;
                return _uia.Zoom(hwnd, px, py, delta);
            }
            int zDelta = int.TryParse(args, out var zd) ? zd : 120;
            Win32Input.GetWindowBounds(hwnd, out var rect);
            int cx = Math.Max(1, (rect.Right - rect.Left) / 2);
            int cy = Math.Max(1, (rect.Bottom - rect.Top) / 2);
            return _uia.Zoom(hwnd, cx, cy, zDelta);
        }

        private (int? nodeId, string? targetHandle, string? observationId) ResolveSomTarget(IntPtr hwnd, int markId)
        {
            if (_uia.TryResolveSomMark(hwnd, markId, out var mark))
                return (mark.NodeId, mark.TargetHandle, mark.ObservationId);
            return (markId, null, null);
        }

        private int? ResolveSomNodeId(IntPtr hwnd, int markId)
        {
            var (nodeId, _, _) = ResolveSomTarget(hwnd, markId);
            return nodeId;
        }

        private static (int x, int y) ParseWindowPoint(IntPtr hwnd, string pair, string coordSpace)
        {
            var parts = pair.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 2)
                throw new CuaException("INVALID_RIL_ARGS", $"Expected 'x,y' coordinate pair, got '{pair}'.");
            return ConvertCoordPair(hwnd, parts[0], parts[1], coordSpace);
        }

        private static (int x, int y) ConvertCoordPair(IntPtr hwnd, string sx, string sy, string coordSpace)
        {
            if (!double.TryParse(sx, NumberStyles.Float, CultureInfo.InvariantCulture, out double dx) ||
                !double.TryParse(sy, NumberStyles.Float, CultureInfo.InvariantCulture, out double dy))
                throw new CuaException("INVALID_RIL_ARGS", $"Invalid numeric coordinates '{sx},{sy}'.");

            if (string.Equals(coordSpace, "pixel", StringComparison.OrdinalIgnoreCase))
                return ((int)Math.Round(dx), (int)Math.Round(dy));

            Win32Input.GetWindowBounds(hwnd, out var rect);
            int w = Math.Max(1, rect.Right - rect.Left);
            int h = Math.Max(1, rect.Bottom - rect.Top);
            int px = (int)Math.Round(Math.Clamp(dx, 0, 1000) * w / 1000.0);
            int py = (int)Math.Round(Math.Clamp(dy, 0, 1000) * h / 1000.0);
            return (px, py);
        }

        private static string Unquote(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            string t = s.Trim();
            if (t.Length >= 2 && t[0] == '"' && t[t.Length - 1] == '"')
            {
                t = t.Substring(1, t.Length - 2);
                var sb = new StringBuilder(t.Length);
                for (int i = 0; i < t.Length; i++)
                {
                    if (t[i] == '\\' && i + 1 < t.Length)
                    {
                        i++;
                        sb.Append(t[i] switch
                        {
                            'n' => '\n',
                            'r' => '\r',
                            't' => '\t',
                            '"' => '"',
                            '\\' => '\\',
                            _ => t[i]
                        });
                    }
                    else
                    {
                        sb.Append(t[i]);
                    }
                }
                return sb.ToString();
            }
            return t;
        }

        private static object EstimateTokenSavings(string rilText, int commandCount)
        {
            int rilChars = rilText?.Length ?? 0;
            int estRilTokens = Math.Max(1, (int)Math.Ceiling(rilChars / 3.2));
            // Standard JSON tool call wrapper (~48 tokens per single action + outer schema)
            int estJsonTokens = Math.Max(1, 14 + Math.Max(1, commandCount) * 42);
            double savingsPct = estJsonTokens > 0
                ? Math.Round(Math.Max(0.0, (1.0 - (double)estRilTokens / estJsonTokens) * 100.0), 1)
                : 0.0;
            return new
            {
                rilChars,
                estimatedRilTokens = estRilTokens,
                estimatedJsonTokens = estJsonTokens,
                tokenSavingsPct = savingsPct
            };
        }

        private void CleanupStaleSessions()
        {
            foreach (var kv in _sessions.ToArray())
            {
                if (kv.Value.TotalSw.ElapsedMilliseconds > 300_000)
                    _sessions.TryRemove(kv.Key, out _);
            }
        }
    }
}

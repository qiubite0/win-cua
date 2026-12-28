using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.WebSockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WinCuaDriver
{
    /// <summary>
    /// Single-instance shared WinCUA v4.5 Daemon hosting:
    /// 1) Multi-client Named Pipe (\\.\pipe\WinCuaDaemon_v2) with cross-elevation DACL;
    /// 2) Loopback-only authenticated HTTP JSON-RPC (127.0.0.1:17892) with X-WinCua-Session lease tracking & TTL watchdog;
    /// 3) Fair FIFO batch execution queue with batchToken validation (eliminates timeout ghost-clicks) & force-release on emergency stop;
    /// 4) XSS-hardened Live Studio with one-time ticket auth (zero token exposure in daemon.json or command lines).
    /// </summary>
    public sealed class DaemonServer : IDisposable
    {
        public const string DefaultPipeName = "WinCuaDaemon_v2";
        public const int DefaultHttpPort = 17892;

        public string PipeName { get; }
        public int HttpPort { get; }
        public bool IsHttpReady => Volatile.Read(ref _httpReady) == 1;

        private readonly string _stateDir;
        private readonly string _captureDir;
        private readonly string _tokenPath;
        private readonly string _adminStopKeyPath;
        private readonly string _daemonInfoPath;
        private readonly string _authToken;
        private readonly string _adminStopKey;
        private readonly SafetyGuard _guard;
        private readonly UiaEngine _uia;
        private readonly Func<string, JsonElement, string, object?> _dispatcher;

        private readonly SemaphoreSlim _batchGate = new SemaphoreSlim(1, 1);
        private readonly object _queueLock = new object();
        private CancellationTokenSource _stopCycleCts = new CancellationTokenSource();
        private readonly CancellationTokenSource _shutdownCts = new CancellationTokenSource();
        private readonly ConcurrentDictionary<string, long> _studioTickets = new();
        private readonly ConcurrentDictionary<string, long> _studioCookies = new();

        private string? _activeOwnerClientId;
        private string? _activeAgentId;
        private string? _activeBatchToken;
        private long _activeLeaseExpiresTick;
        private int _activeLeaseTtlMs = 60000;
        private int _queuedWaiters;
        private int _connectedClients;
        private int _httpReady;

        private HttpListener? _httpListener;

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        public DaemonServer(
            string stateDir,
            string captureDir,
            SafetyGuard guard,
            UiaEngine uia,
            Func<string, JsonElement, string, object?> dispatcher,
            string? pipeName = null,
            int httpPort = DefaultHttpPort)
        {
            _stateDir = stateDir;
            _captureDir = captureDir;
            _guard = guard;
            _uia = uia;
            _dispatcher = dispatcher;
            PipeName = string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName : pipeName.Trim();
            HttpPort = httpPort > 0 ? httpPort : DefaultHttpPort;

            _tokenPath = Path.Combine(stateDir, "daemon-token.txt");
            _adminStopKeyPath = Path.Combine(stateDir, "daemon-admin.key");
            _daemonInfoPath = Path.Combine(stateDir, "daemon.json");
            _authToken = LoadOrCreateSecret(_tokenPath, restrictAcl: true);
            _adminStopKey = LoadOrCreateSecret(_adminStopKeyPath, restrictAcl: true, forceRotate: true);

            _guard.EmergencyStopTriggered += OnEmergencyStop;
        }

        public bool IsBatchLocked => _activeOwnerClientId != null;
        public int QueuedCount => Volatile.Read(ref _queuedWaiters);
        public int ConnectedClients => Volatile.Read(ref _connectedClients);
        public string? ActiveAgentId => _activeAgentId;

        public bool IsOwner(string clientId)
        {
            lock (_queueLock)
            {
                return string.Equals(_activeOwnerClientId, clientId, StringComparison.Ordinal);
            }
        }

        public bool IsValidAdminStopKey(string? key)
        {
            return !string.IsNullOrWhiteSpace(key) && FixedTimeEquals(key.Trim(), _adminStopKey);
        }

        private static string LoadOrCreateSecret(string path, bool restrictAcl, bool forceRotate = false)
        {
            if (!forceRotate)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        var existing = File.ReadAllText(path, Encoding.UTF8).Trim();
                        if (existing.Length >= 32)
                        {
                            if (restrictAcl) TryRestrictFileAcl(path);
                            return existing;
                        }
                    }
                }
                catch { }
            }

            var bytes = RandomNumberGenerator.GetBytes(32);
            var token = Convert.ToHexString(bytes).ToLowerInvariant();
            File.WriteAllText(path, token, new UTF8Encoding(false));
            if (restrictAcl) TryRestrictFileAcl(path);
            return token;
        }

        private static void TryRestrictFileAcl(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                var fs = new FileSecurity();
                fs.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                var curSid = WindowsIdentity.GetCurrent().User;
                if (curSid != null)
                    fs.AddAccessRule(new FileSystemAccessRule(curSid, FileSystemRights.FullControl, AccessControlType.Allow));
                var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                fs.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
                fi.SetAccessControl(fs);
            }
            catch { }
        }

        private void OnEmergencyStop()
        {
            CancellationTokenSource old;
            bool shouldReleaseGate = false;
            lock (_queueLock)
            {
                old = _stopCycleCts;
                _stopCycleCts = new CancellationTokenSource();
                if (_activeOwnerClientId != null)
                {
                    _activeOwnerClientId = null;
                    _activeAgentId = null;
                    _activeBatchToken = null;
                    _activeLeaseExpiresTick = 0;
                    shouldReleaseGate = true;
                }
            }
            try { old.Cancel(); } catch { }
            try { old.Dispose(); } catch { }
            if (shouldReleaseGate)
            {
                _guard.SetQueueState("", Volatile.Read(ref _queuedWaiters));
                try { if (_batchGate.CurrentCount == 0) _batchGate.Release(); } catch { }
            }
        }

        public void TouchLeaseIfOwner(string clientId)
        {
            lock (_queueLock)
            {
                if (string.Equals(_activeOwnerClientId, clientId, StringComparison.Ordinal))
                {
                    _activeLeaseExpiresTick = Environment.TickCount64 + _activeLeaseTtlMs;
                }
            }
        }

        public void ValidateBatchToken(string clientId, string batchToken)
        {
            lock (_queueLock)
            {
                if (string.IsNullOrEmpty(_activeBatchToken) ||
                    !string.Equals(_activeBatchToken, batchToken, StringComparison.Ordinal) ||
                    !string.Equals(_activeOwnerClientId, clientId, StringComparison.Ordinal))
                {
                    throw new CuaException("BATCH_EXPIRED", "Batch lease has expired or been superseded; refusing ghost execution.");
                }
                _activeLeaseExpiresTick = Environment.TickCount64 + _activeLeaseTtlMs;
            }
        }

        public async Task<string> AcquireBatchSlotAsync(string clientId, string agentId, int waitTimeoutMs, int leaseTtlMs = 60000)
        {
            lock (_queueLock)
            {
                if (string.Equals(_activeOwnerClientId, clientId, StringComparison.Ordinal) && _activeBatchToken != null)
                {
                    _activeLeaseTtlMs = Math.Clamp(leaseTtlMs <= 0 ? 60000 : leaseTtlMs, 1000, 300000);
                    _activeLeaseExpiresTick = Environment.TickCount64 + _activeLeaseTtlMs;
                    return _activeBatchToken;
                }
            }

            waitTimeoutMs = Math.Clamp(waitTimeoutMs <= 0 ? 60000 : waitTimeoutMs, 500, 300000);
            CancellationToken stopToken;
            lock (_queueLock)
            {
                stopToken = _stopCycleCts.Token;
            }

            int q = Interlocked.Increment(ref _queuedWaiters);
            _guard.SetQueueState(_activeAgentId, Math.Max(0, q - (_activeOwnerClientId == null ? 1 : 0)));

            bool acquired = false;
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopToken, _shutdownCts.Token);
                acquired = await _batchGate.WaitAsync(waitTimeoutMs, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw new CuaException("USER_STOPPED", "Queued CUA batch was cancelled by user emergency stop.");
            }
            finally
            {
                int rem = Interlocked.Decrement(ref _queuedWaiters);
                if (!acquired)
                {
                    _guard.SetQueueState(_activeAgentId, Math.Max(0, rem));
                }
            }

            if (!acquired)
            {
                throw new CuaException("QUEUE_TIMEOUT", $"Timed out after {waitTimeoutMs}ms waiting for active CUA agent '{_activeAgentId ?? "unknown"}' to finish.");
            }

            string batchToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
            int clampedTtl = Math.Clamp(leaseTtlMs <= 0 ? 60000 : leaseTtlMs, 1000, 300000);
            lock (_queueLock)
            {
                _activeOwnerClientId = clientId;
                _activeAgentId = string.IsNullOrWhiteSpace(agentId) ? "agent" : agentId.Trim();
                _activeBatchToken = batchToken;
                _activeLeaseTtlMs = clampedTtl;
                _activeLeaseExpiresTick = Environment.TickCount64 + clampedTtl;
            }
            _guard.SetQueueState(_activeAgentId, Volatile.Read(ref _queuedWaiters));
            return batchToken;
        }

        public void ReleaseBatchSlot(string clientId, bool force = false)
        {
            bool shouldRelease = false;
            lock (_queueLock)
            {
                if (_activeOwnerClientId == null) return;
                if (!force && !string.Equals(_activeOwnerClientId, clientId, StringComparison.Ordinal))
                    return;
                _activeOwnerClientId = null;
                _activeAgentId = null;
                _activeBatchToken = null;
                _activeLeaseExpiresTick = 0;
                shouldRelease = true;
            }
            if (shouldRelease)
            {
                _guard.SetQueueState("", Volatile.Read(ref _queuedWaiters));
                try { if (_batchGate.CurrentCount == 0) _batchGate.Release(); } catch { }
            }
        }

        public object MintStudioTicket()
        {
            var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(20)).ToLowerInvariant();
            _studioTickets[ticket] = Environment.TickCount64 + 30_000;
            return new
            {
                ok = true,
                ticket,
                expiresInSec = 30,
                studioUrl = $"http://127.0.0.1:{HttpPort}/studio?ticket={ticket}"
            };
        }

        public void RequestShutdown()
        {
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(60).ConfigureAwait(false); } catch { }
                try { _shutdownCts.Cancel(); } catch { }
            });
        }

        public void RunBlocking()
        {
            WriteDaemonInfo(httpReady: false);

            var pipeTask = Task.Run(() => RunPipeAcceptLoop(_shutdownCts.Token));
            var httpTask = Task.Run(() => RunHttpLoop(_shutdownCts.Token));
            var watchdogTask = Task.Run(() => RunLeaseWatchdogLoop(_shutdownCts.Token));

            try
            {
                _shutdownCts.Token.WaitHandle.WaitOne();
            }
            catch { }

            try { _httpListener?.Stop(); } catch { }
            try { Task.WaitAll(new[] { pipeTask, httpTask, watchdogTask }, 1200); } catch { }
            TryDeleteDaemonInfo();
        }

        private async Task RunLeaseWatchdogLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    long now = Environment.TickCount64;
                    string? expiredOwner = null;
                    lock (_queueLock)
                    {
                        if (_activeOwnerClientId != null &&
                            _activeOwnerClientId.StartsWith("http-", StringComparison.Ordinal) &&
                            _activeLeaseExpiresTick > 0 &&
                            now > _activeLeaseExpiresTick)
                        {
                            expiredOwner = _activeOwnerClientId;
                        }
                    }

                    if (expiredOwner != null)
                    {
                        bool released = false;
                        lock (_queueLock)
                        {
                            if (string.Equals(_activeOwnerClientId, expiredOwner, StringComparison.Ordinal))
                            {
                                _activeOwnerClientId = null;
                                _activeAgentId = null;
                                _activeLeaseExpiresTick = 0;
                                released = true;
                            }
                        }
                        if (released)
                        {
                            _guard.Capabilities?.WriteAudit("watchdog", "lease_expired", true, "LEASE_TIMEOUT", expiredOwner, "Auto-released stale HTTP batch lease");
                            try { _guard.EndBatch(false, 0, true, 0, IntPtr.Zero, null); } catch { }
                            try { _batchGate.Release(); } catch { }
                        }
                    }

                    foreach (var kv in _studioTickets)
                    {
                        if (now > kv.Value) _studioTickets.TryRemove(kv.Key, out _);
                    }
                    foreach (var kv in _studioCookies)
                    {
                        if (now > kv.Value) _studioCookies.TryRemove(kv.Key, out _);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch { }
            }
        }

        private void WriteDaemonInfo(bool httpReady)
        {
            Volatile.Write(ref _httpReady, httpReady ? 1 : 0);
            try
            {
                var info = new
                {
                    version = Program.Version,
                    pid = Environment.ProcessId,
                    isElevated = SafetyGuard.IsElevated,
                    uia3Active = _uia.IsUia3Active,
                    gpuCapture = _uia.GpuCaptureStatus,
                    permissionMode = _guard.Capabilities?.Mode.ToString().ToLowerInvariant() ?? "standard",
                    pipeName = PipeName,
                    httpPort = HttpPort,
                    httpUrl = httpReady ? $"http://127.0.0.1:{HttpPort}" : null,
                    studioUrl = httpReady ? $"http://127.0.0.1:{HttpPort}/studio" : null,
                    tokenPath = _tokenPath,
                    startedAtUtc = DateTime.UtcNow.ToString("o")
                };
                File.WriteAllText(_daemonInfoPath, JsonSerializer.Serialize(info, JsonOpts), new UTF8Encoding(false));
            }
            catch { }
        }

        private void TryDeleteDaemonInfo()
        {
            try
            {
                if (File.Exists(_daemonInfoPath)) File.Delete(_daemonInfoPath);
            }
            catch { }
        }

        private NamedPipeServerStream CreateSecuredPipe()
        {
            var ps = new PipeSecurity();
            var curSid = WindowsIdentity.GetCurrent().User;
            if (curSid != null)
            {
                ps.AddAccessRule(new PipeAccessRule(curSid, PipeAccessRights.FullControl, AccessControlType.Allow));
            }
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            ps.AddAccessRule(new PipeAccessRule(admins, PipeAccessRights.FullControl, AccessControlType.Allow));

            return NamedPipeServerStreamAcl.Create(
                PipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                65536,
                65536,
                ps);
        }

        private async Task RunPipeAcceptLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                NamedPipeServerStream? pipe = null;
                try
                {
                    pipe = CreateSecuredPipe();
                    await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    var accepted = pipe;
                    pipe = null;
                    _ = Task.Run(() => HandlePipeClientAsync(accepted, ct));
                }
                catch (OperationCanceledException)
                {
                    pipe?.Dispose();
                    break;
                }
                catch
                {
                    pipe?.Dispose();
                    try { await Task.Delay(120, ct).ConfigureAwait(false); } catch { break; }
                }
            }
        }

        private async Task HandlePipeClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
        {
            string clientId = "pipe-" + Guid.NewGuid().ToString("N").Substring(0, 10);
            Interlocked.Increment(ref _connectedClients);
            try
            {
                using (pipe)
                using (var reader = new StreamReader(pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true))
                using (var writer = new StreamWriter(pipe, new UTF8Encoding(false), bufferSize: 8192, leaveOpen: true) { AutoFlush = true })
                {
                    while (!ct.IsCancellationRequested && pipe.IsConnected)
                    {
                        var line = await reader.ReadLineAsync().ConfigureAwait(false);
                        if (line == null) break;
                        if (string.IsNullOrWhiteSpace(line)) continue;

                        string responseJson = ExecuteRpcLine(line, clientId);
                        await writer.WriteLineAsync(responseJson).ConfigureAwait(false);
                    }
                }
            }
            catch { }
            finally
            {
                if (IsOwner(clientId))
                {
                    try { _guard.EndBatch(false, 0, true, 0, IntPtr.Zero, null); } catch { }
                    ReleaseBatchSlot(clientId);
                }
                Interlocked.Decrement(ref _connectedClients);
            }
        }

        private async Task RunHttpLoop(CancellationToken ct)
        {
            try
            {
                _httpListener = new HttpListener();
                _httpListener.Prefixes.Add($"http://127.0.0.1:{HttpPort}/");
                _httpListener.Start();
                WriteDaemonInfo(httpReady: true);
            }
            catch
            {
                return;
            }

            while (!ct.IsCancellationRequested && _httpListener.IsListening)
            {
                try
                {
                    var ctx = await _httpListener.GetContextAsync().ConfigureAwait(false);
                    _ = Task.Run(() => HandleHttpRequestAsync(ctx));
                }
                catch
                {
                    if (ct.IsCancellationRequested) break;
                }
            }
        }

        private bool IsHttpAuthorized(HttpListenerRequest req)
        {
            var auth = req.Headers["Authorization"] ?? string.Empty;
            var expected = "Bearer " + _authToken;
            if (FixedTimeEquals(auth, expected)) return true;

            var cookie = req.Cookies["wincua_studio"]?.Value;
            if (!string.IsNullOrEmpty(cookie) &&
                _studioCookies.TryGetValue(cookie, out var exp) &&
                Environment.TickCount64 <= exp)
            {
                return true;
            }
            return false;
        }

        private async Task HandleHttpRequestAsync(HttpListenerContext ctx)
        {
            try
            {
                var req = ctx.Request;
                var resp = ctx.Response;
                resp.ContentType = "application/json; charset=utf-8";

                var absPath = req.Url?.AbsolutePath ?? "/";
                if (req.HttpMethod == "GET" && (absPath == "/health" || absPath == "/"))
                {
                    var payload = JsonSerializer.Serialize(new
                    {
                        ok = true,
                        name = "WinCuaDaemon",
                        version = Program.Version,
                        pid = Environment.ProcessId,
                        isElevated = SafetyGuard.IsElevated,
                        uia3Active = _uia.IsUia3Active,
                        gpuCapture = _uia.GpuCaptureStatus,
                        permissionMode = _guard.Capabilities?.Mode.ToString().ToLowerInvariant() ?? "standard",
                        pipeName = PipeName,
                        httpPort = HttpPort,
                        connectedClients = ConnectedClients,
                        queuedCount = QueuedCount,
                        activeAgent = ActiveAgentId
                    }, JsonOpts);
                    var bytes = Encoding.UTF8.GetBytes(payload);
                    resp.StatusCode = 200;
                    await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                    resp.Close();
                    return;
                }

                // One-time ticket exchange for Live Studio (sets HttpOnly SameSite=Strict cookie and redirects to clean /studio URL)
                if (req.HttpMethod == "GET" && absPath == "/studio")
                {
                    var ticket = req.QueryString["ticket"];
                    if (!string.IsNullOrEmpty(ticket) &&
                        _studioTickets.TryRemove(ticket, out var expTick) &&
                        Environment.TickCount64 <= expTick)
                    {
                        var sid = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
                        _studioCookies[sid] = Environment.TickCount64 + 8L * 3600 * 1000;
                        resp.Headers.Add("Set-Cookie", $"wincua_studio={sid}; Path=/; HttpOnly; SameSite=Strict");
                        resp.StatusCode = 302;
                        resp.RedirectLocation = "/studio";
                        resp.Close();
                        return;
                    }

                    if (!IsHttpAuthorized(req))
                    {
                        resp.StatusCode = 401;
                        resp.ContentType = "text/plain; charset=utf-8";
                        var msg = Encoding.UTF8.GetBytes("Unauthorized: open Live Studio via 'wincua studio' (one-time ticket auth).");
                        await resp.OutputStream.WriteAsync(msg, 0, msg.Length).ConfigureAwait(false);
                        resp.Close();
                        return;
                    }

                    resp.ContentType = "text/html; charset=utf-8";
                    var html = BuildLiveStudioHtml(_guard.Capabilities?.Mode.ToString().ToLowerInvariant() ?? "standard");
                    var bytes = Encoding.UTF8.GetBytes(html);
                    resp.StatusCode = 200;
                    await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                    resp.Close();
                    return;
                }

                if (!IsHttpAuthorized(req))
                {
                    resp.StatusCode = 401;
                    var bytes = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":{\"code\":\"UNAUTHORIZED\",\"message\":\"Invalid or missing Bearer token / session cookie.\"}}");
                    await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                    resp.Close();
                    return;
                }

                if (req.HttpMethod == "POST" && absPath == "/studio-ticket")
                {
                    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(MintStudioTicket(), JsonOpts));
                    resp.StatusCode = 200;
                    await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                    resp.Close();
                    return;
                }

                if (req.HttpMethod == "GET" && absPath == "/stream")
                {
                    await HandleMjpegStreamAsync(req, resp).ConfigureAwait(false);
                    return;
                }

                if (req.HttpMethod == "GET" && absPath == "/stream/events")
                {
                    await HandleSseStreamAsync(req, resp).ConfigureAwait(false);
                    return;
                }

                if (req.HttpMethod == "GET" && absPath == "/stream/latest.jpg")
                {
                    long hwndVal = 0;
                    long.TryParse(req.QueryString["hwnd"], out hwndVal);
                    int q = int.TryParse(req.QueryString["quality"], out var qv) ? Math.Clamp(qv, 35, 95) : 76;
                    int mw = int.TryParse(req.QueryString["maxWidth"], out var mwv) ? Math.Clamp(mwv, 320, 3840) : 1280;
                    var jpg = _uia.Stream.TryGetLatestJpeg(new IntPtr(hwndVal), q, mw);
                    if (jpg == null || jpg.Length == 0)
                    {
                        resp.StatusCode = 404;
                        resp.Close();
                        return;
                    }
                    resp.StatusCode = 200;
                    resp.ContentType = "image/jpeg";
                    resp.Headers["Cache-Control"] = "no-cache";
                    await resp.OutputStream.WriteAsync(jpg, 0, jpg.Length).ConfigureAwait(false);
                    resp.Close();
                    return;
                }

                if (req.HttpMethod == "POST" && absPath == "/steer")
                {
                    using var sr = new StreamReader(req.InputStream, Encoding.UTF8);
                    var body = await sr.ReadToEndAsync().ConfigureAwait(false);
                    string kind = "redirect";
                    string? text = null;
                    string? speed = null;
                    try
                    {
                        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                        var r = doc.RootElement;
                        if (r.TryGetProperty("kind", out var ke)) kind = ke.GetString() ?? "redirect";
                        if (r.TryGetProperty("text", out var te)) text = te.GetString();
                        if (r.TryGetProperty("speed", out var se)) speed = se.GetString();
                    }
                    catch { text = body; }
                    var res = _guard.PushSteer(kind, text, speed, "http");
                    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(res, JsonOpts));
                    resp.StatusCode = 200;
                    await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                    resp.Close();
                    return;
                }

                if (absPath == "/live" && req.IsWebSocketRequest)
                {
                    await HandleLiveWebSocketAsync(ctx).ConfigureAwait(false);
                    return;
                }

                if (req.HttpMethod == "POST" && absPath == "/rpc")
                {
                    using var sr = new StreamReader(req.InputStream, Encoding.UTF8);
                    var body = await sr.ReadToEndAsync().ConfigureAwait(false);
                    var sessHdr = (req.Headers["X-WinCua-Session"] ?? string.Empty).Trim();
                    string clientId = !string.IsNullOrEmpty(sessHdr)
                        ? "http-" + SanitizeSessionId(sessHdr)
                        : "http-" + Guid.NewGuid().ToString("N").Substring(0, 8);

                    string outJson = ExecuteRpcLine(body, clientId);
                    var bytes = Encoding.UTF8.GetBytes(outJson);
                    resp.StatusCode = 200;
                    await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                    resp.Close();
                    return;
                }

                resp.StatusCode = 404;
                resp.Close();
            }
            catch
            {
                try { ctx.Response.Close(); } catch { }
            }
        }

        private static string SanitizeSessionId(string raw)
        {
            var sb = new StringBuilder(Math.Min(raw.Length, 32));
            foreach (char c in raw)
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_') sb.Append(c);
                if (sb.Length >= 32) break;
            }
            return sb.Length > 0 ? sb.ToString() : Guid.NewGuid().ToString("N").Substring(0, 8);
        }

        private string ExecuteRpcLine(string line, string clientId)
        {
            string reqId = "";
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                reqId = root.TryGetProperty("id", out var idEl) ? idEl.ToString() : "";
                var method = root.GetProperty("method").GetString() ?? "";
                var p = root.TryGetProperty("params", out var pEl) ? pEl : default;

                // Allow sessionId override inside JSON payload for HTTP clients without custom headers
                if (clientId.StartsWith("http-", StringComparison.Ordinal) &&
                    p.ValueKind == JsonValueKind.Object &&
                    p.TryGetProperty("sessionId", out var sidEl) &&
                    sidEl.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(sidEl.GetString()))
                {
                    clientId = "http-" + SanitizeSessionId(sidEl.GetString()!);
                }

                object? result = _dispatcher(method, p, clientId);
                return JsonSerializer.Serialize(new { id = reqId, ok = true, result }, JsonOpts);
            }
            catch (CuaException cex)
            {
                return JsonSerializer.Serialize(new
                {
                    id = reqId,
                    ok = false,
                    error = new { code = cex.Code, message = cex.Message, details = cex.Details }
                }, JsonOpts);
            }
            catch (Exception ex)
            {
                return JsonSerializer.Serialize(new
                {
                    id = reqId,
                    ok = false,
                    error = new { code = "INTERNAL_ERROR", message = ex.Message }
                }, JsonOpts);
            }
        }

        private async Task HandleMjpegStreamAsync(HttpListenerRequest req, HttpListenerResponse resp)
        {
            long hwndVal = 0;
            long.TryParse(req.QueryString["hwnd"], out hwndVal);
            int fps = int.TryParse(req.QueryString["fps"], out var f) ? Math.Clamp(f, 1, 30) : 15;
            int maxWidth = int.TryParse(req.QueryString["maxWidth"], out var mw) ? Math.Clamp(mw, 320, 1920) : 1120;
            int quality = int.TryParse(req.QueryString["quality"], out var q) ? Math.Clamp(q, 40, 92) : 76;
            int delayMs = Math.Max(30, 1000 / fps);

            var hwnd = new IntPtr(hwndVal);
            if (hwnd == IntPtr.Zero || !Win32Input.IsWindow(hwnd))
            {
                resp.StatusCode = 400;
                var err = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":\"Invalid hwnd\"}");
                await resp.OutputStream.WriteAsync(err, 0, err.Length).ConfigureAwait(false);
                resp.Close();
                return;
            }

            resp.StatusCode = 200;
            resp.ContentType = "multipart/x-mixed-replace; boundary=wincuaframe";
            resp.SendChunked = true;
            resp.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";

            var ct = _shutdownCts.Token;
            try
            {
                while (!ct.IsCancellationRequested && Win32Input.IsWindow(hwnd))
                {
                    var frame = _uia.Stream.TryGetWarmFrame(hwnd, maxAgeMs: 90) ?? _uia.Gpu.TryCaptureWindow(hwnd, waitNewFrameMs: Math.Min(delayMs, 24)) ?? Win32Input.CaptureWindowToBgraFrame(hwnd);
                    if (frame != null && frame.Width > 0 && frame.Height > 0)
                    {
                        var jpeg = GpuCaptureEngine.EncodeFrameToJpeg(frame, maxWidth, quality);
                        var hdr = Encoding.ASCII.GetBytes($"--wincuaframe\r\nContent-Type: image/jpeg\r\nContent-Length: {jpeg.Length}\r\n\r\n");
                        await resp.OutputStream.WriteAsync(hdr, 0, hdr.Length, ct).ConfigureAwait(false);
                        await resp.OutputStream.WriteAsync(jpeg, 0, jpeg.Length, ct).ConfigureAwait(false);
                        await resp.OutputStream.WriteAsync(new byte[] { 13, 10 }, 0, 2, ct).ConfigureAwait(false);
                        await resp.OutputStream.FlushAsync(ct).ConfigureAwait(false);
                    }
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                }
            }
            catch { }
            finally
            {
                try { resp.Close(); } catch { }
            }
        }

        private async Task HandleSseStreamAsync(HttpListenerRequest req, HttpListenerResponse resp)
        {
            long hwndVal = 0;
            long.TryParse(req.QueryString["hwnd"], out hwndVal);
            int fps = int.TryParse(req.QueryString["fps"], out var f) ? Math.Clamp(f, 1, 30) : 12;
            bool includeJpeg = !string.Equals(req.QueryString["jpeg"], "0", StringComparison.OrdinalIgnoreCase);

            if (hwndVal != 0 && Win32Input.IsWindow(new IntPtr(hwndVal)))
            {
                try { _uia.Stream.StartStream(new IntPtr(hwndVal), fps: fps, idleTimeoutMs: 60000, includeJpeg: includeJpeg); } catch { }
            }

            resp.StatusCode = 200;
            resp.ContentType = "text/event-stream; charset=utf-8";
            resp.SendChunked = true;
            resp.Headers["Cache-Control"] = "no-cache";

            var (subId, reader) = _uia.Stream.Subscribe();
            var ct = _shutdownCts.Token;
            try
            {
                var hello = Encoding.UTF8.GetBytes($"event: ready\ndata: {{\"ok\":true,\"version\":\"{Program.Version}\",\"hwnd\":{hwndVal}}}\n\n");
                await resp.OutputStream.WriteAsync(hello, 0, hello.Length, ct).ConfigureAwait(false);
                await resp.OutputStream.FlushAsync(ct).ConfigureAwait(false);

                while (!ct.IsCancellationRequested)
                {
                    var waitTask = reader.WaitToReadAsync(ct).AsTask();
                    var delayTask = Task.Delay(8000, ct);
                    var winner = await Task.WhenAny(waitTask, delayTask).ConfigureAwait(false);
                    if (winner == delayTask)
                    {
                        // Periodic SSE keepalive detects disconnected clients so Subscribe() never leaks!
                        var ka = Encoding.ASCII.GetBytes(": keepalive\n\n");
                        await resp.OutputStream.WriteAsync(ka, 0, ka.Length, ct).ConfigureAwait(false);
                        await resp.OutputStream.FlushAsync(ct).ConfigureAwait(false);
                        continue;
                    }
                    if (!await waitTask.ConfigureAwait(false)) break;
                    while (reader.TryRead(out var ev))
                    {
                        if (hwndVal != 0 && ev.Hwnd != hwndVal) continue;
                        var json = JsonSerializer.Serialize(new
                        {
                            seq = ev.Seq,
                            hwnd = ev.Hwnd,
                            timestampMs = ev.TimestampMs,
                            reason = ev.Reason,
                            diffScore = Math.Round(ev.DiffScore, 4),
                            dirtyGen = ev.DirtyGen,
                            width = ev.Width,
                            height = ev.Height,
                            dirtyRect = ev.DirtyRect.HasValue ? new { x = ev.DirtyRect.Value.X, y = ev.DirtyRect.Value.Y, width = ev.DirtyRect.Value.Width, height = ev.DirtyRect.Value.Height } : null,
                            jpegBytes = ev.JpegBytes,
                            jpegBase64 = includeJpeg ? ev.JpegBase64 : null
                        }, JsonOpts);
                        var chunk = Encoding.UTF8.GetBytes($"event: keyframe\ndata: {json}\n\n");
                        await resp.OutputStream.WriteAsync(chunk, 0, chunk.Length, ct).ConfigureAwait(false);
                        await resp.OutputStream.FlushAsync(ct).ConfigureAwait(false);
                    }
                }
            }
            catch { }
            finally
            {
                _uia.Stream.Unsubscribe(subId);
                try { resp.Close(); } catch { }
            }
        }

        private async Task HandleLiveWebSocketAsync(HttpListenerContext ctx)
        {
            HttpListenerWebSocketContext wsCtx;
            try
            {
                wsCtx = await ctx.AcceptWebSocketAsync(subProtocol: null).ConfigureAwait(false);
            }
            catch
            {
                ctx.Response.StatusCode = 400;
                ctx.Response.Close();
                return;
            }

            var ws = wsCtx.WebSocket;
            long hwndVal = 0;
            long.TryParse(ctx.Request.QueryString["hwnd"], out hwndVal);
            bool withAudio = string.Equals(ctx.Request.QueryString["audio"], "1", StringComparison.OrdinalIgnoreCase);
            string deltaMode = ctx.Request.QueryString["deltaMode"] ?? "atlas";
            bool startedAudioHere = false;
            Guid? vSubId = null;
            Guid? aSubId = null;
            using var wsCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            using var sendLock = new SemaphoreSlim(1, 1);
            string clientId = "ws-" + Guid.NewGuid().ToString("N")[..8];
            Task? videoPump = null;
            Task? audioPump = null;

            async Task SendJsonAsync(object payload)
            {
                if (ws.State != WebSocketState.Open) return;
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOpts));
                await sendLock.WaitAsync(wsCts.Token).ConfigureAwait(false);
                try
                {
                    if (ws.State == WebSocketState.Open)
                        await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, wsCts.Token).ConfigureAwait(false);
                }
                finally { sendLock.Release(); }
            }

            try
            {
                if (hwndVal != 0 && Win32Input.IsWindow(new IntPtr(hwndVal)))
                {
                    try { _uia.Stream.StartStream(new IntPtr(hwndVal), fps: 12, idleTimeoutMs: 120000, includeJpeg: true, deltaMode: deltaMode); } catch { }
                }
                if (withAudio)
                {
                    try { _uia.Audio.Start(); startedAudioHere = true; } catch { }
                }

                var vSub = _uia.Stream.Subscribe();
                vSubId = vSub.SubId;
                var aSub = _uia.Audio.Subscribe();
                aSubId = aSub.SubId;

                videoPump = Task.Run(async () =>
                {
                    try
                    {
                        await foreach (var ev in vSub.Reader.ReadAllAsync(wsCts.Token).ConfigureAwait(false))
                        {
                            if (hwndVal != 0 && ev.Hwnd != hwndVal) continue;
                            await SendJsonAsync(new { type = "video_keyframe", ev.Seq, ev.Hwnd, ev.TimestampMs, ev.Reason, diffScore = Math.Round(ev.DiffScore, 4), ev.Width, ev.Height, ev.DeltaKind, ev.TileAreaRatio, ev.SingleRoiAreaRatio, ev.DirtyTiles, ev.JpegBytes, ev.JpegBase64 }).ConfigureAwait(false);
                        }
                    }
                    catch { }
                });

                audioPump = Task.Run(async () =>
                {
                    try
                    {
                        await foreach (var ac in aSub.Reader.ReadAllAsync(wsCts.Token).ConfigureAwait(false))
                        {
                            await SendJsonAsync(new { type = "audio_pcm", ac.Seq, ac.TimestampMs, ac.SampleRate, ac.Channels, rmsLevel = Math.Round(ac.RmsLevel, 4), ac.VoiceActive, ac.ByteLength, ac.PcmBase64 }).ConfigureAwait(false);
                        }
                    }
                    catch { }
                });

                await SendJsonAsync(new { type = "hello", version = Program.Version, hwnd = hwndVal, audio = withAudio }).ConfigureAwait(false);
                var buf = new byte[65536];
                const int maxWsMessageBytes = 4 * 1024 * 1024;
                while (ws.State == WebSocketState.Open && !wsCts.IsCancellationRequested)
                {
                    using var sb = new MemoryStream();
                    WebSocketReceiveResult r;
                    bool oversized = false;
                    do
                    {
                        r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), wsCts.Token).ConfigureAwait(false);
                        if (r.MessageType == WebSocketMessageType.Close) break;
                        if (sb.Length + r.Count > maxWsMessageBytes) { oversized = true; break; }
                        sb.Write(buf, 0, r.Count);
                    } while (!r.EndOfMessage);

                    if (r.MessageType == WebSocketMessageType.Close || oversized) break;
                    string msg = Encoding.UTF8.GetString(sb.ToArray()).Trim();
                    if (string.IsNullOrEmpty(msg)) continue;

                    // v7.0 FlashCore direct compact RIL over persistent WebSocket (zero JSON wrapper overhead!)
                    if (msg.StartsWith("ril:", StringComparison.OrdinalIgnoreCase) || msg.StartsWith("«", StringComparison.Ordinal) || msg.StartsWith("<<", StringComparison.Ordinal))
                    {
                        string rilPayload = msg.StartsWith("ril:", StringComparison.OrdinalIgnoreCase) ? msg.Substring(4).Trim() : msg;
                        var rilRpc = JsonSerializer.Serialize(new { id = "ws-ril", method = "ril_exec", @params = new { hwnd = hwndVal, ril = rilPayload } }, JsonOpts);
                        string rilOut = await Task.Run(() => ExecuteRpcLine(rilRpc, clientId), wsCts.Token).ConfigureAwait(false);
                        await SendJsonAsync(new { type = "ril_result", raw = JsonSerializer.Deserialize<JsonElement>(rilOut) }).ConfigureAwait(false);
                        continue;
                    }

                    string outJson = await Task.Run(() => ExecuteRpcLine(msg, clientId), wsCts.Token).ConfigureAwait(false);
                    await SendJsonAsync(new { type = "rpc_result", raw = JsonSerializer.Deserialize<JsonElement>(outJson) }).ConfigureAwait(false);
                }
            }
            catch { }
            finally
            {
                wsCts.Cancel();
                if (vSubId.HasValue) _uia.Stream.Unsubscribe(vSubId.Value);
                if (aSubId.HasValue) _uia.Audio.Unsubscribe(aSubId.Value);
                if (startedAudioHere) { try { _uia.Audio.Stop(); } catch { } }
                try { if (videoPump != null) await videoPump.ConfigureAwait(false); } catch { }
                try { if (audioPump != null) await audioPump.ConfigureAwait(false); } catch { }
                // Guarantee no batch-slot deadlock if a WS client disconnects mid-batch!
                try
                {
                    if (string.Equals(_activeOwnerClientId, clientId, StringComparison.Ordinal))
                    {
                        try { _guard.EndBatch(false, 0, true, 0, IntPtr.Zero, null); } catch { }
                        ReleaseBatchSlot(clientId);
                    }
                }
                catch { }
                try
                {
                    if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
                        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
                ws.Dispose();
            }
        }

        private static string BuildLiveStudioHtml(string permMode) => $@"<!DOCTYPE html>
<html lang=""zh-CN""><head><meta charset=""utf-8""/><title>WinCUA v8.0 HyperMind Live Studio 4.0</title>
<style>
*{{box-sizing:border-box;margin:0;padding:0}}body{{background:#050812;color:#e2e8f0;font-family:'Microsoft YaHei UI',Segoe UI,sans-serif;height:100vh;display:flex;flex-direction:column}}
header{{display:flex;align-items:center;justify-content:space-between;padding:10px 18px;background:#0a1020;border-bottom:1px solid #1e293b;gap:10px;flex-wrap:wrap}}
h1{{font-size:15.5px;font-weight:800;color:#7dd3fc}} .badge{{font-size:11px;padding:2px 8px;border-radius:999px;background:#1e293b;color:#34d399;border:1px solid #334155;margin-left:6px}}
.btns{{display:flex;gap:6px;align-items:center;flex-wrap:wrap}}
button{{background:#1e293b;color:#e2e8f0;border:1px solid #334155;padding:5px 10px;border-radius:8px;cursor:pointer;font-size:12px;font-weight:700}}
button:hover,button.on{{border-color:#38bdf8;background:#0c4a6e;color:#fff}} .btn-red{{background:#be123c;border-color:#fb7185;color:#fff}} .btn-green{{background:#047857;border-color:#34d399;color:#fff}}
input.steer{{background:#0f172a;border:1px solid #334155;color:#f8fafc;padding:5px 10px;border-radius:8px;font-size:12px;width:220px}}
main{{flex:1;display:grid;grid-template-columns:260px 1fr 330px;min-height:0}}
.col{{border-right:1px solid #1e293b;padding:12px;overflow:auto}} .col:last-child{{border-right:none}}
.witem{{padding:8px 10px;border-radius:8px;border:1px solid #1e293b;margin-bottom:8px;cursor:pointer;background:#0f172a}}
.witem.active,.witem:hover{{border-color:#38bdf8;background:#13203a}} .wtitle{{font-size:12.5px;font-weight:700;color:#f8fafc;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}}
.wmeta{{font-size:11px;color:#94a3b8;display:flex;justify-content:space-between;margin-top:4px}}
.stage{{display:flex;flex-direction:column;align-items:center;justify-content:center;background:#03060e;padding:12px;position:relative;overflow:hidden}}
#streamImg{{max-width:100%;max-height:100%;border:1px solid #334155;border-radius:10px;cursor:crosshair}}
pre{{background:#090f1e;border:1px solid #1e293b;border-radius:8px;padding:10px;font-size:11.5px;color:#6ee7b7;white-space:pre-wrap;word-break:break-all;margin-top:8px}}
h3{{font-size:13px;color:#38bdf8;margin:10px 0 6px}} .log{{font-size:11.5px;color:#cbd5e1;padding:6px 8px;border-radius:6px;background:#0f172a;margin-bottom:6px;border-left:3px solid #34d399}}
</style></head><body>
<header>
  <h1>⚡ WinCUA v6.0 OmniStream Studio <span class=""badge"">{WebUtility.HtmlEncode(permMode)} · 无限制</span><span id=""spdBadge"" class=""badge"">fast</span></h1>
  <div class=""btns"">
    <button onclick=""setSpd('demo')"">🐢 Demo</button>
    <button onclick=""setSpd('normal')"">🚶 Normal</button>
    <button onclick=""setSpd('fast')"">⚡ Fast</button>
    <button onclick=""setSpd('hyper')"">🚀 Hyper</button>
    <input id=""steerIn"" class=""steer"" placeholder=""中途实时纠偏指令 (回车发送)..."" onkeydown=""if(event.key==='Enter')sendSteer()"" />
    <button onclick=""sendSteer()"">🎯 纠偏</button>
    <button onclick=""refreshAll()"">🔄 刷新</button>
    <button class=""btn-green"" onclick=""restoreGhosts()"">👻 还原隐身</button>
    <button class=""btn-red"" onclick=""panicStop()"">⏹ 急停 (双按Esc)</button>
  </div>
</header>
<main>
  <div class=""col""><h3 style=""margin-top:0"">活动窗口（点选透视）</h3><div id=""winList""></div></div>
  <div class=""stage"">
    <div id=""stageHint"" style=""color:#64748b;font-size:13px"">← 请在左侧选择一个窗口开启 WGC GPU 实时透视流（点击画面可拾取元素选择器）</div>
    <img id=""streamImg"" style=""display:none"" onclick=""pickOnStream(event)"" />
  </div>
  <div class=""col"">
    <h3 style=""margin-top:0"">🎯 元素拾取器（点击中间画面）</h3>
    <pre id=""pickOut"">等待拾取...</pre>
    <h3>📡 OmniStream 实时遥测</h3>
    <pre id=""teleOut"">加载中...</pre>
    <h3>🤖 AutoPilot 审计日志</h3>
    <div id=""apLog""></div>
    <h3>🔔 桌面事件反应堆</h3>
    <div id=""trgLog""></div>
  </div>
</main>
<script>
let curWin = null;
function esc(s){{ return String(s ?? '').replace(/[&<>""']/g, c => ({{'&':'&amp;','<':'&lt;','>':'&gt;','""':'&quot;',""'"":'&#39;'}}[c])); }}
async function rpc(method, params={{}}){{
  const r = await fetch('/rpc', {{method:'POST',credentials:'same-origin',headers:{{'Content-Type':'application/json'}},body:JSON.stringify({{id:'s',method,params}})}});
  return (await r.json()).result;
}}
async function setSpd(preset){{ await rpc('set_speed_profile', {{preset}}); document.getElementById('spdBadge').textContent = preset; }}
async function sendSteer(){{
  const el = document.getElementById('steerIn'); const txt = el.value.trim(); if(!txt) return;
  await rpc('steer_push', {{kind:'redirect', text:txt, source:'studio'}}); el.value = ''; refreshAll();
}}
async function refreshAll(){{
  const wins = await rpc('list_windows', {{includeMinimized:false}}) || [];
  const el = document.getElementById('winList'); el.innerHTML='';
  for(const w of wins){{
    const d = document.createElement('div');
    d.className = 'witem' + (curWin && curWin.hwnd===w.hwnd ? ' active':'');
    const titleEl = document.createElement('div'); titleEl.className = 'wtitle'; titleEl.textContent = w.title || '';
    const metaEl = document.createElement('div'); metaEl.className = 'wmeta';
    const procEl = document.createElement('span'); procEl.textContent = w.processName || '';
    const btn = document.createElement('button'); btn.textContent = '👻隐身';
    btn.onclick = (ev) => {{ ev.stopPropagation(); toggleGhost(w.hwnd); }};
    metaEl.appendChild(procEl); metaEl.appendChild(btn);
    d.appendChild(titleEl); d.appendChild(metaEl);
    d.onclick = () => selectWin(w);
    el.appendChild(d);
  }}
  const st = await rpc('stream_status', {{}});
  const au = await rpc('audio_status', {{}});
  document.getElementById('teleOut').textContent = JSON.stringify({{stream: st, audio: au}}, null, 2);
  const hist = (await rpc('autopilot_history', {{clear:false}}))?.entries || [];
  document.getElementById('apLog').innerHTML = hist.slice(-8).reverse().map(e=>`<div class=""log""><b>${{esc(e.title)}}</b> → ${{esc(e.clickedButton||e.action)}} (${{esc(e.elapsedMs)}}ms)</div>`).join('') || '<div style=""color:#64748b;font-size:12px"">暂无记录</div>';
  const tev = (await rpc('trigger_events', {{clear:false}}))?.events || [];
  document.getElementById('trgLog').innerHTML = tev.slice(-8).reverse().map(e=>`<div class=""log"">[${{esc(e.kind)}}] ${{esc(e.summary)}}</div>`).join('') || '<div style=""color:#64748b;font-size:12px"">暂无触发事件</div>';
}}
function selectWin(w){{
  curWin = w;
  document.getElementById('stageHint').style.display='none';
  const img = document.getElementById('streamImg');
  img.style.display='block';
  img.src = `/stream?hwnd=${{encodeURIComponent(w.hwnd)}}&fps=15&maxWidth=1120&t=${{Date.now()}}`;
  refreshAll();
}}
async function toggleGhost(hwnd){{ await rpc('ghost_enter', {{hwnd, alpha:1, clickThrough:true}}); refreshAll(); }}
async function restoreGhosts(){{ await rpc('ghost_restore_all', {{}}); refreshAll(); }}
async function panicStop(){{ await rpc('emergency_stop', {{reason:'Live Studio 急停'}}); refreshAll(); }}
async function pickOnStream(ev){{
  if(!curWin) return;
  const img = ev.target;
  const r = img.getBoundingClientRect();
  const rx = (ev.clientX - r.left) / r.width;
  const ry = (ev.clientY - r.top) / r.height;
  const sx = Math.round(curWin.rect.x + rx * curWin.rect.width);
  const sy = Math.round(curWin.rect.y + ry * curWin.rect.height);
  const res = await rpc('element_at_point', {{x:sx, y:sy}});
  document.getElementById('pickOut').textContent = res?.ok ? `${{res.selector}}\n\n${{res.snippet}}` : JSON.stringify(res, null, 2);
}}
refreshAll(); setInterval(refreshAll, 4000);
</script></body></html>";

        private static bool FixedTimeEquals(string a, string b)
        {
            var ba = Encoding.UTF8.GetBytes(a);
            var bb = Encoding.UTF8.GetBytes(b);
            return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
        }

        public void Dispose()
        {
            _guard.EmergencyStopTriggered -= OnEmergencyStop;
            try { _shutdownCts.Cancel(); } catch { }
            try { _httpListener?.Close(); } catch { }
            try { _batchGate.Dispose(); } catch { }
            try { _stopCycleCts.Dispose(); } catch { }
            try { _shutdownCts.Dispose(); } catch { }
        }
    }
}

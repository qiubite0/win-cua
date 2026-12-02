using System;
using System.IO;
using System.IO.Pipes;
using System.Net;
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
    /// Single-instance shared WinCUA v2.0 Daemon hosting:
    /// 1) Multi-client Named Pipe (\\.\pipe\WinCuaDaemon_v2) with cross-elevation DACL so standard agents can talk to an elevated daemon;
    /// 2) Loopback-only authenticated HTTP JSON-RPC (127.0.0.1:17892, Bearer token in state/daemon-token.txt);
    /// 3) Fair FIFO batch execution queue (replaces hard BUSY_CONCURRENT rejections) with auto-release on client disconnect & instant HUD Stop cancellation.
    /// </summary>
    public sealed class DaemonServer : IDisposable
    {
        public const string PipeName = "WinCuaDaemon_v2";
        public const int HttpPort = 17892;

        private readonly string _stateDir;
        private readonly string _captureDir;
        private readonly string _tokenPath;
        private readonly string _daemonInfoPath;
        private readonly string _authToken;
        private readonly SafetyGuard _guard;
        private readonly UiaEngine _uia;
        private readonly Func<string, JsonElement, string, object?> _dispatcher;

        private readonly SemaphoreSlim _batchGate = new SemaphoreSlim(1, 1);
        private readonly object _queueLock = new object();
        private CancellationTokenSource _stopCycleCts = new CancellationTokenSource();
        private readonly CancellationTokenSource _shutdownCts = new CancellationTokenSource();

        private string? _activeOwnerClientId;
        private string? _activeAgentId;
        private int _queuedWaiters;
        private int _connectedClients;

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
            Func<string, JsonElement, string, object?> dispatcher)
        {
            _stateDir = stateDir;
            _captureDir = captureDir;
            _guard = guard;
            _uia = uia;
            _dispatcher = dispatcher;
            _tokenPath = Path.Combine(stateDir, "daemon-token.txt");
            _daemonInfoPath = Path.Combine(stateDir, "daemon.json");
            _authToken = LoadOrCreateToken(_tokenPath);

            _guard.EmergencyStopTriggered += OnEmergencyStop;
        }

        public bool IsBatchLocked => _activeOwnerClientId != null;
        public int QueuedCount => Volatile.Read(ref _queuedWaiters);
        public int ConnectedClients => Volatile.Read(ref _connectedClients);
        public string? ActiveAgentId => _activeAgentId;

        private static string LoadOrCreateToken(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    var existing = File.ReadAllText(path, Encoding.UTF8).Trim();
                    if (existing.Length >= 32) return existing;
                }
            }
            catch { }

            var bytes = RandomNumberGenerator.GetBytes(32);
            var token = Convert.ToHexString(bytes).ToLowerInvariant();
            File.WriteAllText(path, token, new UTF8Encoding(false));
            return token;
        }

        private void OnEmergencyStop()
        {
            CancellationTokenSource old;
            lock (_queueLock)
            {
                old = _stopCycleCts;
                _stopCycleCts = new CancellationTokenSource();
            }
            try { old.Cancel(); } catch { }
            try { old.Dispose(); } catch { }
        }

        public async Task AcquireBatchSlotAsync(string clientId, string agentId, int waitTimeoutMs)
        {
            if (string.Equals(_activeOwnerClientId, clientId, StringComparison.Ordinal))
            {
                return;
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

            _activeOwnerClientId = clientId;
            _activeAgentId = string.IsNullOrWhiteSpace(agentId) ? "agent" : agentId.Trim();
            _guard.SetQueueState(_activeAgentId, Volatile.Read(ref _queuedWaiters));
        }

        public void ReleaseBatchSlot(string clientId)
        {
            if (!string.Equals(_activeOwnerClientId, clientId, StringComparison.Ordinal))
                return;
            _activeOwnerClientId = null;
            _activeAgentId = null;
            _guard.SetQueueState("", Volatile.Read(ref _queuedWaiters));
            try { _batchGate.Release(); } catch { }
        }

        public void RequestShutdown()
        {
            try { _shutdownCts.Cancel(); } catch { }
        }

        public void RunBlocking()
        {
            WriteDaemonInfo(httpReady: false);

            var pipeTask = Task.Run(() => RunPipeAcceptLoop(_shutdownCts.Token));
            var httpTask = Task.Run(() => RunHttpLoop(_shutdownCts.Token));

            try
            {
                _shutdownCts.Token.WaitHandle.WaitOne();
            }
            catch { }

            try { _httpListener?.Stop(); } catch { }
            try { Task.WaitAll(new[] { pipeTask, httpTask }, 1200); } catch { }
            TryDeleteDaemonInfo();
        }

        private void WriteDaemonInfo(bool httpReady)
        {
            try
            {
                var info = new
                {
                    version = "2.0.0",
                    pid = Environment.ProcessId,
                    isElevated = SafetyGuard.IsElevated,
                    pipeName = PipeName,
                    httpUrl = httpReady ? $"http://127.0.0.1:{HttpPort}" : null,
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
            // Allow current user (even non-elevated MCP clients) to connect to an elevated daemon seamlessly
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
                // Auto-release batch lock if a client crashes mid-batch so other agents never deadlock!
                if (string.Equals(_activeOwnerClientId, clientId, StringComparison.Ordinal))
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
                // Non-fatal if port is occupied; Named Pipe still serves all MCP & CLI clients.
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

        private async Task HandleHttpRequestAsync(HttpListenerContext ctx)
        {
            try
            {
                var req = ctx.Request;
                var resp = ctx.Response;
                resp.ContentType = "application/json; charset=utf-8";

                if (req.HttpMethod == "GET" && (req.Url?.AbsolutePath == "/health" || req.Url?.AbsolutePath == "/"))
                {
                    var payload = JsonSerializer.Serialize(new
                    {
                        ok = true,
                        name = "WinCuaDaemon",
                        version = "2.0.0",
                        pid = Environment.ProcessId,
                        isElevated = SafetyGuard.IsElevated,
                        pipeName = PipeName,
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

                var auth = req.Headers["Authorization"] ?? string.Empty;
                var expected = "Bearer " + _authToken;
                if (!FixedTimeEquals(auth, expected))
                {
                    resp.StatusCode = 401;
                    var bytes = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":{\"code\":\"UNAUTHORIZED\",\"message\":\"Invalid or missing Bearer token.\"}}");
                    await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                    resp.Close();
                    return;
                }

                if (req.HttpMethod == "POST" && req.Url?.AbsolutePath == "/rpc")
                {
                    using var sr = new StreamReader(req.InputStream, Encoding.UTF8);
                    var body = await sr.ReadToEndAsync().ConfigureAwait(false);
                    string clientId = "http-" + Guid.NewGuid().ToString("N").Substring(0, 8);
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

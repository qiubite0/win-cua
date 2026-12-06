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
                    version = "4.0.0",
                    pid = Environment.ProcessId,
                    isElevated = SafetyGuard.IsElevated,
                    uia3Active = _uia.IsUia3Active,
                    gpuCapture = _uia.GpuCaptureStatus,
                    pipeName = PipeName,
                    httpUrl = httpReady ? $"http://127.0.0.1:{HttpPort}" : null,
                    studioUrl = httpReady ? $"http://127.0.0.1:{HttpPort}/studio?token={_authToken}" : null,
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
                        version = "4.0.0",
                        pid = Environment.ProcessId,
                        isElevated = SafetyGuard.IsElevated,
                        uia3Active = _uia.IsUia3Active,
                        gpuCapture = _uia.GpuCaptureStatus,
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
                var queryToken = req.QueryString["token"] ?? string.Empty;
                var expected = "Bearer " + _authToken;
                bool authed = FixedTimeEquals(auth, expected) || (!string.IsNullOrEmpty(queryToken) && FixedTimeEquals(queryToken, _authToken));
                if (!authed)
                {
                    resp.StatusCode = 401;
                    var bytes = Encoding.UTF8.GetBytes("{\"ok\":false,\"error\":{\"code\":\"UNAUTHORIZED\",\"message\":\"Invalid or missing Bearer token.\"}}");
                    await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                    resp.Close();
                    return;
                }

                if (req.HttpMethod == "GET" && req.Url?.AbsolutePath == "/studio")
                {
                    resp.ContentType = "text/html; charset=utf-8";
                    var html = BuildLiveStudioHtml(_authToken);
                    var bytes = Encoding.UTF8.GetBytes(html);
                    resp.StatusCode = 200;
                    await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                    resp.Close();
                    return;
                }

                if (req.HttpMethod == "GET" && req.Url?.AbsolutePath == "/stream")
                {
                    await HandleMjpegStreamAsync(req, resp).ConfigureAwait(false);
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
                    var frame = _uia.Gpu.TryCaptureWindow(hwnd, waitNewFrameMs: Math.Min(delayMs, 24));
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

        private static string BuildLiveStudioHtml(string token) => $@"<!DOCTYPE html>
<html lang=""zh-CN""><head><meta charset=""utf-8""/><title>WinCUA v4.0 Live Studio</title>
<style>
*{{box-sizing:border-box;margin:0;padding:0}}body{{background:#050812;color:#e2e8f0;font-family:'Microsoft YaHei UI',Segoe UI,sans-serif;height:100vh;display:flex;flex-direction:column}}
header{{display:flex;align-items:center;justify-content:space-between;padding:10px 18px;background:#0a1020;border-bottom:1px solid #1e293b}}
h1{{font-size:16px;font-weight:800;color:#7dd3fc}} .btns{{display:flex;gap:8px}}
button{{background:#1e293b;color:#e2e8f0;border:1px solid #334155;padding:6px 12px;border-radius:8px;cursor:pointer;font-size:12px;font-weight:700}}
button:hover{{border-color:#38bdf8}} .btn-red{{background:#be123c;border-color:#fb7185;color:#fff}} .btn-green{{background:#047857;border-color:#34d399;color:#fff}}
main{{flex:1;display:grid;grid-template-columns:280px 1fr 320px;min-height:0}}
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
  <h1>⚡ WinCUA v4.0 Live Studio · WGC GPU 实时透视控制台</h1>
  <div class=""btns"">
    <button onclick=""refreshAll()"">🔄 刷新窗口</button>
    <button class=""btn-green"" onclick=""restoreGhosts()"">👻 还原全部隐身窗</button>
    <button class=""btn-red"" onclick=""panicStop()"">⏹ 紧急终止</button>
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
    <h3>🤖 AutoPilot 审计日志</h3>
    <div id=""apLog""></div>
    <h3>🔔 桌面事件反应堆</h3>
    <div id=""trgLog""></div>
  </div>
</main>
<script>
const TOK = {JsonSerializer.Serialize(token)};
let curWin = null;
async function rpc(method, params={{}}){{
  const r = await fetch('/rpc', {{method:'POST',headers:{{'Content-Type':'application/json','Authorization':'Bearer '+TOK}},body:JSON.stringify({{id:'s',method,params}})}});
  return (await r.json()).result;
}}
async function refreshAll(){{
  const wins = await rpc('list_windows', {{includeMinimized:false}}) || [];
  const el = document.getElementById('winList'); el.innerHTML='';
  for(const w of wins){{
    const d = document.createElement('div');
    d.className = 'witem' + (curWin && curWin.hwnd===w.hwnd ? ' active':'');
    d.innerHTML = `<div class=""wtitle"">${{w.title}}</div><div class=""wmeta""><span>${{w.processName}}</span><button onclick=""event.stopPropagation();toggleGhost(${{w.hwnd}})"">👻隐身</button></div>`;
    d.onclick = () => selectWin(w);
    el.appendChild(d);
  }}
  const hist = (await rpc('autopilot_history', {{clear:false}}))?.entries || [];
  document.getElementById('apLog').innerHTML = hist.slice(-8).reverse().map(e=>`<div class=""log""><b>${{e.title}}</b> → ${{e.clickedButton||e.action}} (${{e.elapsedMs}}ms)</div>`).join('') || '<div style=""color:#64748b;font-size:12px"">暂无记录</div>';
  const tev = (await rpc('trigger_events', {{clear:false}}))?.events || [];
  document.getElementById('trgLog').innerHTML = tev.slice(-8).reverse().map(e=>`<div class=""log"">[${{e.kind}}] ${{e.summary}}</div>`).join('') || '<div style=""color:#64748b;font-size:12px"">暂无触发事件</div>';
}}
function selectWin(w){{
  curWin = w;
  document.getElementById('stageHint').style.display='none';
  const img = document.getElementById('streamImg');
  img.style.display='block';
  img.src = `/stream?hwnd=${{w.hwnd}}&fps=15&maxWidth=1120&token=${{encodeURIComponent(TOK)}}&t=${{Date.now()}}`;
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

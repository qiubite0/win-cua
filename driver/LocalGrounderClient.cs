using System;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace WinCuaDriver
{
    public sealed class GrounderResult
    {
        public bool Ok { get; set; }
        public bool Found { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int NormX { get; set; }
        public int NormY { get; set; }
        public double Confidence { get; set; }
        public double ElapsedMs { get; set; }
        public string Provider { get; set; } = string.Empty;
        public string? RawResponse { get; set; }
        public string? Error { get; set; }
    }

    /// <summary>
    /// Pluggable Tier-5 local visual grounding client (GUI-Actor-7B / UI-TARS-2-7B via Ollama / vLLM / SGLang
    /// or a lightweight simple JSON endpoint). Disabled by default unless WINCUA_GROUNDER_URL is set or
    /// Configure() supplies an endpoint URL.
    /// </summary>
    public sealed class LocalGrounderClient : IDisposable
    {
        private const int DefaultTimeoutMs = 8000;
        private const string DefaultModel = "gui-actor-7b";
        private const string FormatOpenAiVision = "openai_vision";
        private const string FormatSimpleJson = "simple_json";

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        private static readonly Regex JsonPairRegex = new Regex(
            @"""(?:normX|x)""\s*:\s*(-?\d+(?:\.\d+)?)\s*,\s*""(?:normY|y)""\s*:\s*(-?\d+(?:\.\d+)?)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex BboxRegex = new Regex(
            @"\[\s*(-?\d+(?:\.\d+)?)\s*,\s*(-?\d+(?:\.\d+)?)\s*,\s*(-?\d+(?:\.\d+)?)\s*,\s*(-?\d+(?:\.\d+)?)\s*\]",
            RegexOptions.Compiled);

        private static readonly Regex PointPairRegex = new Regex(
            @"(?:^|[\(\[\s:])(-?\d{1,4}(?:\.\d+)?)\s*[,;]\s*(-?\d{1,4}(?:\.\d+)?)(?:$|[\)\]\s\.])",
            RegexOptions.Compiled);

        private const int MaxResponseBytes = 256 * 1024;
        private readonly object _configLock = new();
        private readonly HttpClient _httpClient;
        private bool _allowRemote;

        private string _endpointUrl = string.Empty;
        private string _model = DefaultModel;
        private string _apiKey = string.Empty;
        private string _format = FormatOpenAiVision;
        private int _timeoutMs = DefaultTimeoutMs;
        private bool _enabled;

        private long _totalCalls;
        private long _totalHits;
        private long _totalErrors;
        private int _disposed;

        public LocalGrounderClient()
        {
            // Disable auto-redirects to prevent SSRF redirect bypasses
            var handler = new HttpClientHandler { AllowAutoRedirect = false };
            _httpClient = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };

            string? envUrl = Environment.GetEnvironmentVariable("WINCUA_GROUNDER_URL");
            string? envModel = Environment.GetEnvironmentVariable("WINCUA_GROUNDER_MODEL");
            string? envApiKey = Environment.GetEnvironmentVariable("WINCUA_GROUNDER_API_KEY");
            string? envFormat = Environment.GetEnvironmentVariable("WINCUA_GROUNDER_FORMAT");
            _allowRemote = string.Equals(Environment.GetEnvironmentVariable("WINCUA_GROUNDER_ALLOW_REMOTE"), "1", StringComparison.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(envUrl))
            {
                try
                {
                    ValidateEndpointUrl(envUrl.Trim(), _allowRemote);
                    _endpointUrl = envUrl.Trim();
                    _enabled = true;
                }
                catch
                {
                    _endpointUrl = string.Empty;
                    _enabled = false;
                }
            }
            if (!string.IsNullOrWhiteSpace(envModel))
            {
                _model = envModel.Trim();
            }
            if (!string.IsNullOrWhiteSpace(envApiKey))
            {
                _apiKey = envApiKey.Trim();
            }
            if (!string.IsNullOrWhiteSpace(envFormat))
            {
                _format = NormalizeFormat(envFormat);
            }
        }

        public bool IsConfigured
        {
            get
            {
                lock (_configLock)
                {
                    return Volatile.Read(ref _disposed) == 0
                        && _enabled
                        && !string.IsNullOrWhiteSpace(_endpointUrl);
                }
            }
        }

        public object Configure(
            string? endpointUrl,
            string? model = null,
            string? apiKey = null,
            string? format = null,
            int? timeoutMs = null,
            bool? enabled = null,
            bool? allowRemote = null)
        {
            lock (_configLock)
            {
                if (allowRemote.HasValue)
                    _allowRemote = allowRemote.Value;

                if (endpointUrl != null)
                {
                    string trimmed = endpointUrl.Trim();
                    if (!string.IsNullOrEmpty(trimmed))
                        ValidateEndpointUrl(trimmed, _allowRemote);
                    _endpointUrl = trimmed;
                    if (enabled == null)
                    {
                        _enabled = !string.IsNullOrWhiteSpace(_endpointUrl);
                    }
                }

                if (model != null)
                {
                    string m = model.Trim();
                    _model = string.IsNullOrEmpty(m) ? DefaultModel : m;
                }

                if (apiKey != null)
                {
                    _apiKey = apiKey.Trim();
                }

                if (format != null)
                {
                    _format = NormalizeFormat(format);
                }

                if (timeoutMs.HasValue)
                {
                    _timeoutMs = Math.Clamp(timeoutMs.Value, 500, 60000);
                }

                if (enabled.HasValue)
                {
                    _enabled = enabled.Value;
                }
            }

            return GetStatus();
        }

        public object GetStatus()
        {
            lock (_configLock)
            {
                bool configured = Volatile.Read(ref _disposed) == 0
                    && _enabled
                    && !string.IsNullOrWhiteSpace(_endpointUrl);

                return new
                {
                    ok = true,
                    configured,
                    enabled = _enabled,
                    endpointUrl = _endpointUrl,
                    model = _model,
                    format = _format,
                    timeoutMs = _timeoutMs,
                    hasApiKey = !string.IsNullOrWhiteSpace(_apiKey),
                    totalCalls = Volatile.Read(ref _totalCalls),
                    totalHits = Volatile.Read(ref _totalHits),
                    totalErrors = Volatile.Read(ref _totalErrors)
                };
            }
        }

        public GrounderResult GroundElement(GpuFrame frame, string query, int quality = 78, int maxWidth = 1024)
        {
            var sw = Stopwatch.StartNew();

            string endpointUrl;
            string model;
            string apiKey;
            string format;
            int timeoutMs;
            bool enabled;

            lock (_configLock)
            {
                endpointUrl = _endpointUrl;
                model = _model;
                apiKey = _apiKey;
                format = _format;
                timeoutMs = _timeoutMs;
                enabled = _enabled;
            }

            string providerLabel = $"{format}:{model}";

            if (Volatile.Read(ref _disposed) != 0)
            {
                return Fail(providerLabel, sw, "LocalGrounderClient has been disposed.");
            }

            if (!enabled || string.IsNullOrWhiteSpace(endpointUrl))
            {
                return Fail(providerLabel, sw, "Local visual grounder is not configured.");
            }

            if (frame == null || frame.Width <= 0 || frame.Height <= 0 || frame.Bgra == null || frame.Bgra.Length == 0)
            {
                return Fail(providerLabel, sw, "Invalid or empty GpuFrame.");
            }

            string trimmedQuery = (query ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmedQuery))
            {
                return Fail(providerLabel, sw, "Grounder query is required.");
            }

            Interlocked.Increment(ref _totalCalls);

            try
            {
                int safeQuality = Math.Clamp(quality, 35, 95);
                int safeMaxWidth = Math.Clamp(maxWidth, 256, 3840);
                byte[]? jpegBytes = StreamEngine.EncodeBgraToJpegBytes(frame, null, safeMaxWidth, safeQuality);
                if (jpegBytes == null || jpegBytes.Length == 0)
                {
                    Interlocked.Increment(ref _totalErrors);
                    return Fail(providerLabel, sw, "Failed to encode GpuFrame to JPEG.");
                }

                string imageBase64 = Convert.ToBase64String(jpegBytes);

                GrounderResult result = string.Equals(format, FormatSimpleJson, StringComparison.OrdinalIgnoreCase)
                    ? CallSimpleJsonEndpoint(endpointUrl, apiKey, timeoutMs, providerLabel, frame.Width, frame.Height, trimmedQuery, imageBase64, sw)
                    : CallOpenAiVisionEndpoint(endpointUrl, model, apiKey, timeoutMs, providerLabel, frame.Width, frame.Height, trimmedQuery, imageBase64, sw);

                if (!result.Ok)
                {
                    Interlocked.Increment(ref _totalErrors);
                }
                else if (result.Found)
                {
                    Interlocked.Increment(ref _totalHits);
                }

                return result;
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref _totalErrors);
                return Fail(providerLabel, sw, $"Local grounder request timed out after {timeoutMs}ms.");
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _totalErrors);
                return Fail(providerLabel, sw, ex.Message);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try { _httpClient.Dispose(); } catch { }
        }

        private GrounderResult CallSimpleJsonEndpoint(
            string endpointUrl,
            string apiKey,
            int timeoutMs,
            string providerLabel,
            int frameWidth,
            int frameHeight,
            string query,
            string imageBase64,
            Stopwatch sw)
        {
            var payload = new
            {
                query,
                width = frameWidth,
                height = frameHeight,
                imageBase64
            };

            string responseBody = PostJson(endpointUrl, apiKey, timeoutMs, JsonSerializer.Serialize(payload, JsonOpts));
            sw.Stop();

            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new GrounderResult
                {
                    Ok = false,
                    Found = false,
                    ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                    Provider = providerLabel,
                    RawResponse = Truncate(responseBody, 512),
                    Error = "Simple JSON grounder response is not a JSON object."
                };
            }

            bool hasFound = TryGetBool(root, "found", out bool found);
            bool hasX = TryGetDouble(root, "x", out double rawX);
            bool hasY = TryGetDouble(root, "y", out double rawY);
            bool hasNormX = TryGetDouble(root, "normX", out double rawNormX);
            bool hasNormY = TryGetDouble(root, "normY", out double rawNormY);
            double confidence = TryGetDouble(root, "confidence", out double conf) ? Math.Clamp(conf, 0.0, 1.0) : 0.85;

            if (hasFound && !found)
            {
                return new GrounderResult
                {
                    Ok = true,
                    Found = false,
                    Confidence = 0.0,
                    ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                    Provider = providerLabel,
                    RawResponse = Truncate(responseBody, 512)
                };
            }

            int px;
            int py;
            int nx;
            int ny;

            if (hasX && hasY)
            {
                px = Math.Clamp((int)Math.Round(rawX), 0, Math.Max(0, frameWidth - 1));
                py = Math.Clamp((int)Math.Round(rawY), 0, Math.Max(0, frameHeight - 1));
                nx = hasNormX ? ClampNorm(rawNormX) : PixelToNorm(px, frameWidth);
                ny = hasNormY ? ClampNorm(rawNormY) : PixelToNorm(py, frameHeight);
            }
            else if (hasNormX && hasNormY)
            {
                nx = ClampNorm(rawNormX);
                ny = ClampNorm(rawNormY);
                px = NormToPixel(nx, frameWidth);
                py = NormToPixel(ny, frameHeight);
            }
            else
            {
                return new GrounderResult
                {
                    Ok = true,
                    Found = false,
                    Confidence = 0.0,
                    ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                    Provider = providerLabel,
                    RawResponse = Truncate(responseBody, 512),
                    Error = "Response did not include valid coordinates."
                };
            }

            return new GrounderResult
            {
                Ok = true,
                Found = true,
                X = px,
                Y = py,
                NormX = nx,
                NormY = ny,
                Confidence = confidence,
                ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                Provider = providerLabel,
                RawResponse = Truncate(responseBody, 512)
            };
        }

        private GrounderResult CallOpenAiVisionEndpoint(
            string endpointUrl,
            string model,
            string apiKey,
            int timeoutMs,
            string providerLabel,
            int frameWidth,
            int frameHeight,
            string query,
            string imageBase64,
            Stopwatch sw)
        {
            string url = ResolveOpenAiCompletionsUrl(endpointUrl);

            var payload = new
            {
                model,
                temperature = 0.0,
                max_tokens = 64,
                messages = new object[]
                {
                    new
                    {
                        role = "system",
                        content = "You are a precise GUI visual grounding model. Return ONLY the center coordinate of the requested UI element in normalized 0..1000 space as x,y or JSON {\"x\": int, \"y\": int}. If the element is not visible, reply NOT_FOUND."
                    },
                    new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new
                            {
                                type = "text",
                                text = $"Locate UI element: {query}. Reply ONLY with normalized 0..1000 coordinates x,y."
                            },
                            new
                            {
                                type = "image_url",
                                image_url = new
                                {
                                    url = $"data:image/jpeg;base64,{imageBase64}"
                                }
                            }
                        }
                    }
                }
            };

            string responseBody = PostJson(url, apiKey, timeoutMs, JsonSerializer.Serialize(payload));
            sw.Stop();

            string? content = ExtractOpenAiMessageText(responseBody);
            if (string.IsNullOrWhiteSpace(content))
            {
                return new GrounderResult
                {
                    Ok = false,
                    Found = false,
                    ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                    Provider = providerLabel,
                    RawResponse = Truncate(responseBody, 512),
                    Error = "Empty message content from OpenAI vision grounder."
                };
            }

            if (content.Contains("NOT_FOUND", StringComparison.OrdinalIgnoreCase)
                || content.Contains("\"found\":false", StringComparison.OrdinalIgnoreCase)
                || content.Contains("\"found\": false", StringComparison.OrdinalIgnoreCase))
            {
                return new GrounderResult
                {
                    Ok = true,
                    Found = false,
                    Confidence = 0.0,
                    ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                    Provider = providerLabel,
                    RawResponse = Truncate(content, 512)
                };
            }

            if (!TryParseNormalizedCoordinates(content, out int normX, out int normY, out double confidence))
            {
                return new GrounderResult
                {
                    Ok = true,
                    Found = false,
                    Confidence = 0.0,
                    ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                    Provider = providerLabel,
                    RawResponse = Truncate(content, 512),
                    Error = "Could not parse normalized coordinates from grounder response."
                };
            }

            return new GrounderResult
            {
                Ok = true,
                Found = true,
                X = NormToPixel(normX, frameWidth),
                Y = NormToPixel(normY, frameHeight),
                NormX = normX,
                NormY = normY,
                Confidence = confidence,
                ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                Provider = providerLabel,
                RawResponse = Truncate(content, 512)
            };
        }

        private static void ValidateEndpointUrl(string url, bool allowRemote)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                throw new CuaException("INVALID_GROUNDER_URL", $"Invalid grounder URL: '{url}'.");

            if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                throw new CuaException("SSRF_BLOCKED", $"Grounder URL scheme '{uri.Scheme}' is not allowed; only http/https.");

            // Always block cloud metadata / link-local hosts (169.254.0.0/16, fe80::)
            string host = uri.Host;
            if (host.StartsWith("169.254.", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(host, "metadata.google.internal", StringComparison.OrdinalIgnoreCase))
                throw new CuaException("SSRF_BLOCKED", $"Grounder host '{host}' is blocked (link-local/metadata SSRF protection).");

            if (!allowRemote && !uri.IsLoopback)
                throw new CuaException("SSRF_BLOCKED", $"Grounder endpoint '{host}' is non-loopback. Local Grounder defaults to localhost/127.0.0.1 only; pass allowRemote=true or set WINCUA_GROUNDER_ALLOW_REMOTE=1 to permit remote hosts.");
        }

        private string PostJson(string url, string apiKey, int timeoutMs, string jsonBody)
        {
            bool allowRemote;
            lock (_configLock) { allowRemote = _allowRemote; }
            ValidateEndpointUrl(url, allowRemote);

            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }

            using var cts = new CancellationTokenSource(timeoutMs);
            using var resp = _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false)
                .GetAwaiter()
                .GetResult();

            using var stream = resp.Content.ReadAsStreamAsync(cts.Token)
                .ConfigureAwait(false)
                .GetAwaiter()
                .GetResult();
            using var ms = new System.IO.MemoryStream();
            var buf = new byte[8192];
            int total = 0;
            while (true)
            {
                int n = stream.ReadAsync(buf, 0, Math.Min(buf.Length, MaxResponseBytes - total), cts.Token)
                    .ConfigureAwait(false)
                    .GetAwaiter()
                    .GetResult();
                if (n <= 0) break;
                ms.Write(buf, 0, n);
                total += n;
                if (total >= MaxResponseBytes) break;
            }
            string body = Encoding.UTF8.GetString(ms.ToArray());

            if (!resp.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}): {Truncate(body, 256)}");
            }

            return body;
        }

        private static string ResolveOpenAiCompletionsUrl(string endpointUrl)
        {
            string trimmed = endpointUrl.Trim().TrimEnd('/');
            if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                return trimmed;
            if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
                return trimmed + "/chat/completions";

            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
                && (string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/"))
            {
                return trimmed + "/v1/chat/completions";
            }

            return trimmed;
        }

        private static string? ExtractOpenAiMessageText(string responseBody)
        {
            using var doc = JsonDocument.Parse(responseBody);
            var root = doc.RootElement;
            if (!root.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
            {
                return null;
            }

            var first = choices[0];
            if (!first.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
                return null;

            if (!message.TryGetProperty("content", out var content))
                return null;

            if (content.ValueKind == JsonValueKind.String)
                return content.GetString();

            if (content.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind == JsonValueKind.Object
                        && part.TryGetProperty("text", out var textEl)
                        && textEl.ValueKind == JsonValueKind.String)
                    {
                        if (sb.Length > 0) sb.Append(' ');
                        sb.Append(textEl.GetString());
                    }
                }
                return sb.ToString();
            }

            return content.GetRawText();
        }

        private static bool TryParseNormalizedCoordinates(string text, out int normX, out int normY, out double confidence)
        {
            normX = 0;
            normY = 0;
            confidence = 0.85;

            if (string.IsNullOrWhiteSpace(text))
                return false;

            // 1. Direct JSON object inside response
            int openBrace = text.IndexOf('{');
            int closeBrace = text.LastIndexOf('}');
            if (openBrace >= 0 && closeBrace > openBrace)
            {
                string jsonSlice = text.Substring(openBrace, closeBrace - openBrace + 1);
                try
                {
                    using var doc = JsonDocument.Parse(jsonSlice);
                    var obj = doc.RootElement;
                    if (obj.ValueKind == JsonValueKind.Object)
                    {
                        if (TryGetBool(obj, "found", out bool found) && !found)
                            return false;

                        if (TryGetDouble(obj, "confidence", out double conf))
                            confidence = Math.Clamp(conf, 0.0, 1.0);

                        if ((TryGetDouble(obj, "normX", out double nx, out string rawNx) && TryGetDouble(obj, "normY", out double ny, out string rawNy))
                            || (TryGetDouble(obj, "x", out nx, out rawNx) && TryGetDouble(obj, "y", out ny, out rawNy)))
                        {
                            normX = NormalizeCoordValue(nx, rawNx, rawNy);
                            normY = NormalizeCoordValue(ny, rawNx, rawNy);
                            return true;
                        }
                    }
                }
                catch
                {
                    // Fall through to regex extraction.
                }
            }

            // 2. JSON-like key/value pair match
            var jsonPair = JsonPairRegex.Match(text);
            if (jsonPair.Success
                && TryParseDoubleInvariant(jsonPair.Groups[1].Value, out double jx)
                && TryParseDoubleInvariant(jsonPair.Groups[2].Value, out double jy))
            {
                normX = NormalizeCoordValue(jx, jsonPair.Groups[1].Value, jsonPair.Groups[2].Value);
                normY = NormalizeCoordValue(jy, jsonPair.Groups[1].Value, jsonPair.Groups[2].Value);
                return true;
            }

            // 3. Bounding box [x1, y1, x2, y2] -> center point
            var bbox = BboxRegex.Match(text);
            if (bbox.Success
                && TryParseDoubleInvariant(bbox.Groups[1].Value, out double x1)
                && TryParseDoubleInvariant(bbox.Groups[2].Value, out double y1)
                && TryParseDoubleInvariant(bbox.Groups[3].Value, out double x2)
                && TryParseDoubleInvariant(bbox.Groups[4].Value, out double y2))
            {
                double cx = (x1 + x2) * 0.5;
                double cy = (y1 + y2) * 0.5;
                normX = NormalizeCoordValue(cx, bbox.Groups[1].Value, bbox.Groups[3].Value);
                normY = NormalizeCoordValue(cy, bbox.Groups[2].Value, bbox.Groups[4].Value);
                return true;
            }

            // 4. Plain pair: "420, 310", "(420,310)", "<point>420 310</point>", "0.42, 0.31"
            var pair = PointPairRegex.Match(text);
            if (pair.Success
                && TryParseDoubleInvariant(pair.Groups[1].Value, out double px)
                && TryParseDoubleInvariant(pair.Groups[2].Value, out double py))
            {
                normX = NormalizeCoordValue(px, pair.Groups[1].Value, pair.Groups[2].Value);
                normY = NormalizeCoordValue(py, pair.Groups[1].Value, pair.Groups[2].Value);
                return true;
            }

            return false;
        }

        private static int NormalizeCoordValue(double value, params string[] rawTokens)
        {
            bool looksUnitFloat = value >= 0.0 && value <= 1.0;
            if (looksUnitFloat)
            {
                bool hasDecimal = false;
                for (int i = 0; i < rawTokens.Length; i++)
                {
                    if (rawTokens[i].Contains('.'))
                    {
                        hasDecimal = true;
                        break;
                    }
                }
                if (hasDecimal)
                    return ClampNorm(value * 1000.0);
            }
            return ClampNorm(value);
        }

        private static int ClampNorm(double v) => Math.Clamp((int)Math.Round(v), 0, 1000);

        private static int NormToPixel(int norm, int dimension)
        {
            if (dimension <= 1) return 0;
            return Math.Clamp((int)Math.Round((norm / 1000.0) * (dimension - 1)), 0, dimension - 1);
        }

        private static int PixelToNorm(int pixel, int dimension)
        {
            if (dimension <= 1) return 0;
            return Math.Clamp((int)Math.Round((pixel / (double)(dimension - 1)) * 1000.0), 0, 1000);
        }

        private static bool TryParseDoubleInvariant(string s, out double value)
        {
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
        }

        private static bool TryGetBool(JsonElement obj, string name, out bool value)
        {
            value = false;
            foreach (var prop in obj.EnumerateObject())
            {
                if (!string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                if (prop.Value.ValueKind == JsonValueKind.True) { value = true; return true; }
                if (prop.Value.ValueKind == JsonValueKind.False) { value = false; return true; }
            }
            return false;
        }

        private static bool TryGetDouble(JsonElement obj, string name, out double value)
            => TryGetDouble(obj, name, out value, out _);

        private static bool TryGetDouble(JsonElement obj, string name, out double value, out string rawToken)
        {
            value = 0.0;
            rawToken = string.Empty;
            foreach (var prop in obj.EnumerateObject())
            {
                if (!string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDouble(out value))
                {
                    rawToken = prop.Value.GetRawText();
                    return true;
                }
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    string str = prop.Value.GetString() ?? string.Empty;
                    if (TryParseDoubleInvariant(str, out value))
                    {
                        rawToken = str;
                        return true;
                    }
                }
            }
            return false;
        }

        private static string NormalizeFormat(string? format)
        {
            string f = (format ?? string.Empty).Trim().ToLowerInvariant();
            return f == FormatSimpleJson ? FormatSimpleJson : FormatOpenAiVision;
        }

        private static GrounderResult Fail(string provider, Stopwatch sw, string error)
        {
            sw.Stop();
            return new GrounderResult
            {
                Ok = false,
                Found = false,
                ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                Provider = provider,
                Error = error
            };
        }

        private static string Truncate(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= maxLen) return s;
            return s.Substring(0, maxLen) + "...";
        }
    }
}

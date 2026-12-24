#nullable enable
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.AssetParser;

public class ParserApiException : Exception
{
    public ParserApiException(string message, Exception? innerException = null) : base(message, innerException) { }
}

public sealed class ParserAuthenticationException : ParserApiException
{
    public ParserAuthenticationException(string message, Exception? innerException = null) : base(message, innerException) { }
}

public sealed class MediaParserApiClient : IDisposable
{
    public static readonly Uri DefaultBaseAddress = new("https://parse.flyinglife.cn/api/");
    public static readonly Uri DefaultHomePageUri = new("https://parse.flyinglife.cn/");
    private const int MaxTransientAttempts = 3;
    private static readonly TimeSpan ParseAttemptTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan LoginAttemptTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan DefaultParseTimeout = TimeSpan.FromSeconds(10);
    private readonly IParserAuthStore _authStore;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly Uri _baseAddress;
    private readonly Uri? _imageFallbackAddress;
    private readonly TimeSpan _parseTimeout;
    private readonly SemaphoreSlim _parseGate = new(1, 1);

    /// <summary>当前解析服务对应的网站主页地址（用于登录弹框一键跳转系统浏览器）。</summary>
    public Uri HomePageUri => new(_baseAddress, "/");
    public TimeSpan ParseTimeout => _parseTimeout;

    public MediaParserApiClient(IParserAuthStore authStore, HttpClient? httpClient = null, Uri? baseAddress = null,
        Uri? imageFallbackAddress = null, TimeSpan? parseTimeout = null)
    {
        _authStore = authStore ?? throw new ArgumentNullException(nameof(authStore));
        _httpClient = httpClient ?? CreatePooledHttpClient();
        _ownsClient = httpClient is null;
        _baseAddress = baseAddress ?? DefaultBaseAddress;
        _imageFallbackAddress = imageFallbackAddress;
        _parseTimeout = parseTimeout ?? DefaultParseTimeout;
        if (_parseTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(parseTimeout));
        if (_httpClient.DefaultRequestHeaders.UserAgent.Count == 0)
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
    }

    private static HttpClient CreatePooledHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            MaxConnectionsPerServer = 8
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
    }

    public async Task<ParserParseResult> ParseAsync(string url, CancellationToken cancellationToken = default)
    {
        string normalized = (url ?? string.Empty).Trim();
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out Uri? sourceUri)
            || (sourceUri.Scheme != Uri.UriSchemeHttp && sourceUri.Scheme != Uri.UriSchemeHttps))
            throw new ParserApiException("请输入以 http:// 或 https:// 开头的有效链接。");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_parseTimeout);
        try
        {
            return await ParseWithinDeadlineAsync(normalized, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ParserApiException($"解析超时（上限 {_parseTimeout.TotalSeconds:0.#} 秒），请更换链接后重试。");
        }
    }

    private async Task<ParserParseResult> ParseWithinDeadlineAsync(string normalized, CancellationToken cancellationToken)
    {
        await _parseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ParserAuthData auth = _authStore.Load();
            string session = auth.SessionId;
            if (string.IsNullOrWhiteSpace(session)) session = await LoginAsync(auth, cancellationToken).ConfigureAwait(false);

            bool reauthenticated = false;
            while (true)
            {
                ApiEnvelope response = await ParseRequestWithRetryAsync(normalized, session, modeHint: null, cancellationToken).ConfigureAwait(false);
                if (response.Success)
                {
                    ParserParseResult primary = response.Data is JsonElement data
                        ? ParserResponseAdapter.Parse(data)
                        : new ParserParseResult();
                    bool hasVideo = primary.MediaItems.Exists(item => string.Equals(item.Type, "视频", StringComparison.Ordinal));
                    bool hasImage = primary.MediaItems.Exists(item => string.Equals(item.Type, "图片", StringComparison.Ordinal));
                    if (!hasVideo && hasImage)
                    {
                        primary.UsedImageFallback = true;
                        primary.FallbackReason = "未返回视频，已自动展示图片结果";
                    }
                    else if (primary.MediaItems.Count == 0 && _imageFallbackAddress is not null)
                    {
                        ParserParseResult? fallback = await TryImageFallbackAsync(normalized, session, "视频接口返回为空", cancellationToken).ConfigureAwait(false);
                        if (fallback is not null) return fallback;
                    }
                    return primary;
                }

                if (!reauthenticated && IsInvalidSession(response))
                {
                    auth.SessionId = string.Empty;
                    _authStore.Save(auth);
                    try
                    {
                        session = await LoginAsync(auth, cancellationToken).ConfigureAwait(false);
                    }
                    catch (ParserApiException error)
                    {
                        throw new ParserAuthenticationException("登录状态已失效，自动重新登录失败：" + error.Message);
                    }
                    catch (HttpRequestException)
                    {
                        throw new ParserAuthenticationException("登录状态已失效，自动重新登录失败：网络异常，请检查连接后重试。");
                    }
                    reauthenticated = true;
                    continue;
                }

                // 第 4 条：视频接口返回失败时，默认自动改调图片模式/图片接口，不要求用户手动切换。
                if (!IsInvalidSession(response))
                {
                    string reason = FormatHumanReadableError(response.Message, response.HttpStatus);
                    ParserParseResult? fallback = await TryImageFallbackAsync(normalized, session, reason, cancellationToken).ConfigureAwait(false);
                    if (fallback is not null) return fallback;
                    throw new ParserApiException(reason);
                }

                throw new ParserApiException(FormatHumanReadableError(response.Message, response.HttpStatus));
            }
        }
        finally { _parseGate.Release(); }
    }

    private async Task<ParserParseResult?> TryImageFallbackAsync(string url, string session, string primaryReason, CancellationToken cancellationToken)
    {
        try
        {
            ApiEnvelope fallbackEnvelope = await ParseRequestWithRetryAsync(url, session, modeHint: "image", cancellationToken, maxAttempts: 1, overrideUri: _imageFallbackAddress).ConfigureAwait(false);
            if (!fallbackEnvelope.Success || fallbackEnvelope.Data is not JsonElement data) return null;
            ParserParseResult parsed = ParserResponseAdapter.Parse(data);
            if (parsed.MediaItems.Count == 0) return null;
            parsed.UsedImageFallback = true;
            parsed.FallbackReason = $"视频解析失败，已自动切换图片接口（原原因：{primaryReason}）";
            return parsed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"图片接口自动降级未成功：{ex.GetType().Name} HRESULT=0x{ex.HResult:X8}");
            return null;
        }
    }

    public async Task AuthenticateAsync(CancellationToken cancellationToken = default)
    {
        await _parseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ParserAuthData auth = _authStore.Load();
            await LoginAsync(auth, cancellationToken).ConfigureAwait(false);
        }
        finally { _parseGate.Release(); }
    }

    private async Task<string> LoginAsync(ParserAuthData auth, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(auth.Email) || string.IsNullOrEmpty(auth.Password))
            throw new ParserAuthenticationException("请先到软件设置填写素材解析邮箱和密码。");

        Exception? lastNetworkError = null;
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attemptCts.CancelAfter(LoginAttemptTimeout);
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseAddress, "login.php"));
                request.Content = new StringContent(JsonSerializer.Serialize(new { email = auth.Email, password = auth.Password }), Encoding.UTF8, "application/json");
                using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, attemptCts.Token).ConfigureAwait(false);
                ApiEnvelope envelope = await ReadEnvelopeAsync(response, attemptCts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode || !envelope.Success)
                    throw new ParserAuthenticationException(string.IsNullOrWhiteSpace(envelope.Message)
                        ? "网站拒绝登录，请检查设置中的邮箱和密码。"
                        : "网站登录失败：" + envelope.Message);

                string? session = envelope.Data is JsonElement data ? ParserResponseAdapter.ReadString(data, "session_id") : null;
                if (string.IsNullOrWhiteSpace(session))
                    throw new ParserAuthenticationException("网站登录成功，但没有返回会话信息；请稍后重试。");

                auth.SessionId = session;
                _authStore.Save(auth);
                return session;
            }
            catch (Exception ex) when (IsTransientNetworkError(ex, cancellationToken) && attempt < 2)
            {
                lastNetworkError = ex;
                await Task.Delay(TimeSpan.FromMilliseconds(700 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }
        throw new ParserAuthenticationException("登录解析服务超时，请检查网络后重试。", lastNetworkError);
    }

    private async Task<ApiEnvelope> ParseRequestWithRetryAsync(
        string url,
        string session,
        string? modeHint,
        CancellationToken cancellationToken,
        int maxAttempts = MaxTransientAttempts,
        Uri? overrideUri = null)
    {
        ApiEnvelope? lastEnvelope = null;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                attemptCts.CancelAfter(ParseAttemptTimeout);
                ApiEnvelope envelope = await ParseRequestAsync(url, session, modeHint, overrideUri, attemptCts.Token).ConfigureAwait(false);
                if (envelope.Success || IsInvalidSession(envelope)) return envelope;
                lastEnvelope = envelope;
                if (attempt < maxAttempts && IsTransientEnvelope(envelope))
                {
                    int delayMs = attempt == 1 ? 800 : 1800;
                    global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"解析服务瞬时超时/异常（第 {attempt}/{maxAttempts} 次），将在 {delayMs}ms 后重试。");
                    await Task.Delay(TimeSpan.FromMilliseconds(delayMs), cancellationToken).ConfigureAwait(false);
                    continue;
                }
                return envelope;
            }
            catch (Exception ex) when (IsTransientNetworkError(ex, cancellationToken))
            {
                if (attempt < maxAttempts)
                {
                    int delayMs = attempt == 1 ? 800 : 1800;
                    global::MediaTools.Core.Logging.AppLog.Warn("AssetParser", $"解析请求连接异常（第 {attempt}/{maxAttempts} 次），将在 {delayMs}ms 后重试：{ex.GetType().Name}");
                    await Task.Delay(TimeSpan.FromMilliseconds(delayMs), cancellationToken).ConfigureAwait(false);
                    continue;
                }
                throw new ParserApiException($"解析服务连接超时，已自动重试 {maxAttempts} 次，请稍后再试或确认链接是否有效。");
            }
        }
        return lastEnvelope ?? new ApiEnvelope { Success = false, Message = "解析服务暂时没有响应，请稍后重试。" };
    }

    private async Task<ApiEnvelope> ParseRequestAsync(string url, string session, string? modeHint, Uri? overrideUri, CancellationToken cancellationToken)
    {
        Uri endpoint = overrideUri ?? new Uri(_baseAddress, "parse.php");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.TryAddWithoutValidation("X-Session-Id", session);
        object payload = string.IsNullOrWhiteSpace(modeHint)
            ? new { url }
            : new { url, type = modeHint, mode = modeHint };
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        ApiEnvelope envelope = await ReadEnvelopeAsync(response, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            envelope.InvalidSession = true;
        return envelope;
    }

    private static bool IsTransientNetworkError(Exception ex, CancellationToken callerToken)
        => !callerToken.IsCancellationRequested && (ex is HttpRequestException or TaskCanceledException or TimeoutException or System.IO.IOException);

    private static bool IsTransientEnvelope(ApiEnvelope envelope)
    {
        if (envelope.HttpStatus is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
            return true;
        string msg = envelope.Message ?? string.Empty;
        return msg.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("0 bytes received", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("连接失败", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("连接超时", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("网络", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("繁忙", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("稍后再试", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("稍后重试", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatHumanReadableError(string? rawMessage, HttpStatusCode status)
    {
        string msg = (rawMessage ?? string.Empty).Trim();
        if (msg.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("0 bytes received", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("连接超时", StringComparison.OrdinalIgnoreCase))
            return "解析服务连接超时（已自动重试），请稍后再试或确认链接是否有效。";
        if (msg.Contains("连接失败", StringComparison.OrdinalIgnoreCase))
            return "解析服务暂时连不上目标平台，已自动重试，请稍后再试。";
        if (status is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
            return $"解析服务暂时不可用（HTTP {(int)status}），请稍后重试。";
        if (status == HttpStatusCode.TooManyRequests)
            return "请求过于频繁，请稍等几秒再解析。";
        if (string.IsNullOrWhiteSpace(msg))
            return status == 0 || status == HttpStatusCode.OK
                ? "解析失败，服务未返回具体原因。"
                : $"解析请求失败（HTTP {(int)status}）。";
        return msg.StartsWith("解析失败", StringComparison.Ordinal) ? msg : "解析失败：" + msg;
    }

    private static async Task<ApiEnvelope> ReadEnvelopeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        JsonDocument document;
        try { document = JsonDocument.Parse(body); }
        catch (JsonException)
        {
            return new ApiEnvelope
            {
                Success = false,
                Message = response.IsSuccessStatusCode ? "网站返回的数据格式无效。" : $"网站请求失败（HTTP {(int)response.StatusCode}）。",
                HttpStatus = response.StatusCode
            };
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            int? code = ParserResponseAdapter.ReadInt(root, "code");
            string message = ParserResponseAdapter.ReadString(root, "message") ?? string.Empty;
            JsonElement? data = ParserResponseAdapter.TryGetProperty(root, "data", out JsonElement value) ? value.Clone() : null;
            return new ApiEnvelope
            {
                Success = response.IsSuccessStatusCode && code is 0 or 200,
                Message = message,
                Data = data,
                HttpStatus = response.StatusCode,
                InvalidSession = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || code is 401 or 403
            };
        }
    }

    private static bool IsInvalidSession(ApiEnvelope response)
    {
        if (response.InvalidSession) return true;
        return response.Message.Contains("登录", StringComparison.OrdinalIgnoreCase)
            || response.Message.Contains("登入", StringComparison.OrdinalIgnoreCase)
            || response.Message.Contains("设备", StringComparison.OrdinalIgnoreCase)
            || response.Message.Contains("login", StringComparison.OrdinalIgnoreCase)
            || response.Message.Contains("device", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        _parseGate.Dispose();
        if (_ownsClient) _httpClient.Dispose();
    }

    private sealed class ApiEnvelope
    {
        public bool Success { get; init; }
        public bool InvalidSession { get; set; }
        public string Message { get; init; } = string.Empty;
        public JsonElement? Data { get; init; }
        public HttpStatusCode HttpStatus { get; init; }
    }
}

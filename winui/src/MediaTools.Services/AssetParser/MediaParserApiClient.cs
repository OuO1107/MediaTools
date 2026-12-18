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
    public ParserApiException(string message) : base(message) { }
}

public sealed class ParserAuthenticationException : ParserApiException
{
    public ParserAuthenticationException(string message) : base(message) { }
}

public sealed class MediaParserApiClient : IDisposable
{
    public static readonly Uri DefaultBaseAddress = new("https://parse.flyinglife.cn/api/");
    private readonly IParserAuthStore _authStore;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly Uri _baseAddress;
    private readonly SemaphoreSlim _parseGate = new(1, 1);

    public MediaParserApiClient(IParserAuthStore authStore, HttpClient? httpClient = null, Uri? baseAddress = null)
    {
        _authStore = authStore ?? throw new ArgumentNullException(nameof(authStore));
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        _ownsClient = httpClient is null;
        _baseAddress = baseAddress ?? DefaultBaseAddress;
        if (_httpClient.DefaultRequestHeaders.UserAgent.Count == 0)
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
    }

    public async Task<ParserParseResult> ParseAsync(string url, CancellationToken cancellationToken = default)
    {
        string normalized = (url ?? string.Empty).Trim();
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out Uri? sourceUri)
            || (sourceUri.Scheme != Uri.UriSchemeHttp && sourceUri.Scheme != Uri.UriSchemeHttps))
            throw new ParserApiException("请输入以 http:// 或 https:// 开头的有效链接。");

        await _parseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ParserAuthData auth = _authStore.Load();
            string session = auth.SessionId;
            if (string.IsNullOrWhiteSpace(session)) session = await LoginAsync(auth, cancellationToken).ConfigureAwait(false);

            bool reauthenticated = false;
            while (true)
            {
                ApiEnvelope response = await ParseRequestAsync(normalized, session, cancellationToken).ConfigureAwait(false);
                if (response.Success)
                {
                    if (response.Data is not JsonElement data) return new ParserParseResult();
                    return ParserResponseAdapter.Parse(data);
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

                throw new ParserApiException(string.IsNullOrWhiteSpace(response.Message)
                    ? "解析失败，网站未提供原因。"
                    : "解析失败：" + response.Message);
            }
        }
        finally { _parseGate.Release(); }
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

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseAddress, "login.php"));
        request.Content = new StringContent(JsonSerializer.Serialize(new { email = auth.Email, password = auth.Password }), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        ApiEnvelope envelope = await ReadEnvelopeAsync(response, cancellationToken).ConfigureAwait(false);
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

    private async Task<ApiEnvelope> ParseRequestAsync(string url, string session, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseAddress, "parse.php"));
        request.Headers.TryAddWithoutValidation("X-Session-Id", session);
        request.Content = new StringContent(JsonSerializer.Serialize(new { url }), Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        ApiEnvelope envelope = await ReadEnvelopeAsync(response, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            envelope.InvalidSession = true;
        return envelope;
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

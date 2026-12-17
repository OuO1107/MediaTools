#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.AssetParser;

public static class AssetParserSelfTest
{
    private static int _checks;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 1) throw new ArgumentException("请传入新建的隔离测试目录。");
        string root = Path.GetFullPath(args[0]);
        if (Directory.Exists(root)) throw new IOException("测试目录已存在，拒绝覆盖。");
        Directory.CreateDirectory(root);
        try
        {
            Adapter();
            await ApiSessionReuseAsync();
            await ApiReauthenticationAsync();
            await ApiReauthenticationFailureAsync();
            AuthEncryption(root);
            await LocalHistoryAsync(root);
            await RangeDownloadAsync(root);
            Console.WriteLine($"PASS AssetParserSelfTest: {_checks} assertions; {DateTimeOffset.Now:o}; fixtures={root}");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("FAIL AssetParserSelfTest: " + error);
            return 1;
        }
    }

    private static void Adapter()
    {
        using JsonDocument document = JsonDocument.Parse("""
        {
          "title": "旅行记录|||作者信息",
          "text": "原始文案",
          "videos": [
            { "id": "same-video", "url": "https://media.example.invalid/a.mp4", "name": "主视频", "quality": "1080p", "format": "mp4", "size": 1048576, "thumbnail": "https://media.example.invalid/a.jpg" },
            { "id": "same-video", "url": "https://media.example.invalid/a-low.mp4", "name": "主视频", "quality": "720p", "format": "mp4" }
          ],
          "video": { "play_url": "https://media.example.invalid/b.mp4", "resolution": "720p" },
          "images": ["https://media.example.invalid/c.webp", { "image_url": "https://media.example.invalid/e.jpg" }, null, 17],
          "future_payload": { "downloadLink": "https://media.example.invalid/d.bin", "flag": true },
          "unexpected_field": { "newShape": [1, "two", null] }
        }
        """);
        ParserParseResult result = ParserResponseAdapter.Parse(document.RootElement);
        Check(result.Title == "旅行记录", "标题取 ||| 前段");
        Check(result.Text == "原始文案", "读取文案");
        Check(result.MediaItems.Count == 6, "已知和新增字段都能提取素材");
        Check(result.MediaItems.Count(item => item.Type == "视频") == 3, "视频数组与单视频字段都显示");
        Check(result.MediaItems.Count(item => item.Type == "图片") == 2, "图片字段显示");
        Check(result.MediaItems.Where(item => item.Name == "主视频").Select(item => item.GroupKey).Distinct().Count() == 1, "同视频不同清晰度共用画质组");
        Check(result.MediaItems.Any(item => item.Url.EndsWith("d.bin", StringComparison.Ordinal)), "未知扩展字段容错");
        Check(result.MediaItems.Any(item => item.Size == "1 MB"), "真实字节数格式化显示");
        Check(result.MediaItems.Any(item => item.ThumbnailUrl.EndsWith("a.jpg", StringComparison.Ordinal)), "读取缩略图字段");
        Check(result.AdditionalInfo.Contains("unexpected_field", StringComparison.Ordinal), "未知字段保留为附加信息");
        using JsonDocument mixed = JsonDocument.Parse("""{"title":null,"videos":null,"video":5,"images":{"unexpected":[false,{}]},"another_new_field":{"x":{"y":{"z":0}}}}""");
        ParserParseResult tolerant = ParserResponseAdapter.Parse(mixed.RootElement);
        Check(tolerant.MediaItems.Count == 0, "空值和新结构不导致解析崩溃");
    }

    private static async Task ApiSessionReuseAsync()
    {
        int loginCount = 0;
        int parseCount = 0;
        var auth = new MemoryAuthStore { Data = new ParserAuthData { Email = "test@example.invalid", Password = "fixture-only", SessionId = "cached-session" } };
        using var handler = new FixtureHandler(async (request, token) =>
        {
            Check(request.Headers.UserAgent.Count > 0, "API 请求带浏览器 User-Agent");
            if (request.RequestUri!.AbsolutePath.EndsWith("login.php", StringComparison.Ordinal)) loginCount++;
            if (request.RequestUri.AbsolutePath.EndsWith("parse.php", StringComparison.Ordinal))
            {
                parseCount++;
                Check(request.Headers.TryGetValues("X-Session-Id", out IEnumerable<string>? values) && values.Single() == "cached-session", "复用缓存会话");
                return JsonResponse("""{"code":200,"data":{"title":"缓存会话","images":[]}}""");
            }
            return JsonResponse("{}" );
        });
        using var http = new HttpClient(handler);
        using var client = new MediaParserApiClient(auth, http, new Uri("https://parser.test.invalid/api/"));
        await client.ParseAsync("https://source.example.invalid/one");
        await client.ParseAsync("https://source.example.invalid/two");
        Check(loginCount == 0 && parseCount == 2, "缓存有效时不重复登录");
    }

    private static async Task ApiReauthenticationAsync()
    {
        int loginCount = 0;
        int parseCount = 0;
        var auth = new MemoryAuthStore { Data = new ParserAuthData { Email = "test@example.invalid", Password = "fixture-only", SessionId = "expired-session" } };
        using var handler = new FixtureHandler(async (request, token) =>
        {
            Check(request.Headers.UserAgent.Count > 0, "自动重登仍带 User-Agent");
            if (request.RequestUri!.AbsolutePath.EndsWith("login.php", StringComparison.Ordinal))
            {
                loginCount++;
                string body = await request.Content!.ReadAsStringAsync(token);
                using JsonDocument credentials = JsonDocument.Parse(body);
                Check(credentials.RootElement.GetProperty("email").GetString() == "test@example.invalid", "登录账号按接口字段提交");
                Check(credentials.RootElement.GetProperty("password").GetString() == "fixture-only", "登录密码只送入登录请求");
                return JsonResponse("""{"code":0,"data":{"session_id":"renewed-session"}}""");
            }

            parseCount++;
            request.Headers.TryGetValues("X-Session-Id", out IEnumerable<string>? sessionValues);
            string session = sessionValues!.Single();
            if (session == "expired-session") return JsonResponse("""{"code":401,"message":"登录失效"}""");
            Check(session == "renewed-session", "重登后当前解析任务使用新会话");
            return JsonResponse("""{"code":"0","data":{"title":"恢复后继续","video":{"url":"https://media.example.invalid/recovered.mp4"}}}""");
        });
        using var http = new HttpClient(handler);
        using var client = new MediaParserApiClient(auth, http, new Uri("https://parser.test.invalid/api/"));
        ParserParseResult result = await client.ParseAsync("https://source.example.invalid/item");
        Check(loginCount == 1 && parseCount == 2, "会话失效时只重登一次并继续原解析");
        Check(auth.Data.SessionId == "renewed-session", "更新后的会话写入缓存");
        Check(result.MediaItems.Count == 1, "重登后返回原解析结果");
    }

    private static async Task ApiReauthenticationFailureAsync()
    {
        int loginCount = 0;
        int parseCount = 0;
        var auth = new MemoryAuthStore { Data = new ParserAuthData { Email = "test@example.invalid", Password = "fixture-only", SessionId = "expired" } };
        using var handler = new FixtureHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("login.php", StringComparison.Ordinal))
            {
                loginCount++;
                return Task.FromResult(JsonResponse("""{"code":403,"message":"账号设备数量已达上限"}"""));
            }
            parseCount++;
            return Task.FromResult(JsonResponse("""{"code":403,"message":"设备登录已失效"}"""));
        });
        using var http = new HttpClient(handler);
        using var client = new MediaParserApiClient(auth, http, new Uri("https://parser.test.invalid/api/"));
        bool explicitFailure = false;
        try { await client.ParseAsync("https://source.example.invalid/item"); }
        catch (ParserAuthenticationException error) { explicitFailure = error.Message.Contains("自动重新登录失败", StringComparison.Ordinal); }
        Check(explicitFailure, "自动重登失败返回明确提示");
        Check(loginCount == 1 && parseCount == 1, "重登失败不重复调用网站");
    }

    private static void AuthEncryption(string root)
    {
        string directory = Path.Combine(root, "auth");
        var store = new DpapiParserAuthStore(directory);
        var state = new ParserAuthData { Email = "fixture@example.invalid", Password = "fixture-password-only", SessionId = "fixture-session-only" };
        store.Save(state);
        ParserAuthData loaded = store.Load();
        Check(loaded.Email == state.Email && loaded.Password == state.Password && loaded.SessionId == state.SessionId, "DPAPI 凭据和会话往返");
        byte[] bytes = File.ReadAllBytes(Path.Combine(directory, "auth.dpapi"));
        string utf8 = Encoding.UTF8.GetString(bytes);
        string utf16 = Encoding.Unicode.GetString(bytes);
        Check(!utf8.Contains(state.Email, StringComparison.Ordinal) && !utf8.Contains(state.Password, StringComparison.Ordinal), "DPAPI 文件没有账号密码明文");
        Check(!utf16.Contains(state.Email, StringComparison.Ordinal) && !utf16.Contains(state.SessionId, StringComparison.Ordinal), "DPAPI 文件没有会话明文");
    }

    private static async Task LocalHistoryAsync(string root)
    {
        string directory = Path.Combine(root, "history");
        var store = new ParserLocalStore(directory);
        var data = new ParserLocalData
        {
            Options = new ParserAppOptions { DownloadDirectory = Path.Combine(root, "Downloads"), DownloadMode = "manual", OpenFolderAfterDownload = true },
            History = new List<ParserHistoryEntry>
            {
                new()
                {
                    OriginalLink = "https://source.example.invalid/local",
                    Title = "本地历史",
                    Status = "解析完成",
                    Summary = "1 项素材",
                    DownloadStatus = "已完成",
                    LocalPath = Path.Combine(root, "Downloads", "history.mp4"),
                    MediaItems = new List<ParserMediaItem> { new() { Name = "history.mp4", Url = "https://media.example.invalid/history.mp4", Type = "视频", DownloadStatus = ParserDownloadStatus.Completed } }
                }
            }
        };
        await store.SaveAsync(data);
        ParserLocalData loaded = await store.LoadAsync();
        Check(loaded.History.Count == 1 && loaded.History[0].OriginalLink == data.History[0].OriginalLink, "历史记录离线保存");
        Check(loaded.History[0].MediaItems.Single().DownloadStatus == ParserDownloadStatus.Completed, "下载状态恢复");
        Check(loaded.Options.DownloadMode == "manual" && loaded.Options.OpenFolderAfterDownload, "下载设置恢复");
    }

    private static async Task RangeDownloadAsync(string root)
    {
        byte[] payload = Enumerable.Range(0, 200000).Select(value => (byte)(value % 251)).ToArray();
        int rangeRequests = 0;
        int transientFailures = 0;
        using var handler = new FixtureHandler((request, _) =>
        {
            RangeHeaderValue? range = request.Headers.Range;
            if (range is null) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
            var spec = range.Ranges.Single();
            long from = spec.From ?? 0;
            long to = Math.Min(spec.To ?? (payload.Length - 1), payload.Length - 1);
            Interlocked.Increment(ref rangeRequests);
            if (from == 0 && to > 0 && Interlocked.CompareExchange(ref transientFailures, 1, 0) == 0)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            byte[] slice = payload[(int)from..((int)to + 1)];
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(slice) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, payload.Length);
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            return Task.FromResult(response);
        });
        using var http = new HttpClient(handler);
        using var manager = new ParserDownloadManager(Path.Combine(root, "partials"), http);
        var completed = new TaskCompletionSource<ParserDownloadUpdateEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.Changed += (_, update) => { if (update.Status == ParserDownloadStatus.Completed) completed.TrySetResult(update); };
        string downloadDirectory = Path.Combine(root, "Downloads");
        bool queued = manager.Enqueue(new ParserDownloadRequest
        {
            EntryId = "entry-one",
            ItemId = "video-one",
            Url = "https://media.example.invalid/video.bin",
            Title = "测试素材",
            ItemName = "视频一",
            Type = "视频",
            Format = "bin",
            DownloadDirectory = downloadDirectory
        });
        Check(queued, "下载任务入队");
        Task winner = await Task.WhenAny(completed.Task, Task.Delay(TimeSpan.FromSeconds(20)));
        Check(winner == completed.Task, "Range 下载任务完成");
        ParserDownloadUpdateEventArgs update = await completed.Task;
        Check(File.Exists(update.LocalPath), "下载文件落盘");
        Check(SHA256.HashData(File.ReadAllBytes(update.LocalPath)).SequenceEqual(SHA256.HashData(payload)), "分片合并字节一致");
        Check(rangeRequests >= 4 && transientFailures == 1, "支持 Range 分片并自动重试短暂失败");
        Check(Path.GetDirectoryName(update.LocalPath) == downloadDirectory, "文件直接保存到选定目录");
    }

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("自测失败：" + name);
        _checks++;
    }

    private sealed class MemoryAuthStore : IParserAuthStore
    {
        public ParserAuthData Data { get; set; } = new();
        public ParserAuthData Load() => new() { Email = Data.Email, Password = Data.Password, SessionId = Data.SessionId };
        public void Save(ParserAuthData state) => Data = new() { Email = state.Email, Password = state.Password, SessionId = state.SessionId };
    }

    private sealed class FixtureHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }
}

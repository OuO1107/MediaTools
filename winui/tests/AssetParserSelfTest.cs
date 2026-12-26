#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services;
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
            LinkExtractor();
            Adapter();
            VideoCoverFallback();
            ToolCatalog();
            ParseVideoSourceAndAdapter();
            await ParseVideoCliAndArchiveToolDownloadAsync(root);
            await ApiSessionReuseAsync();
            await ApiReauthenticationAsync();
            await ApiReauthenticationFailureAsync();
            await ApiFirstLoginAsync();
            await ApiVideoFailureFallbackAndMergeAsync();
            await ApiParseTimeoutAndCancelAsync();
            AuthEncryption(root);
            AuthFallbackAndLegacyPriority(root);
            StorageErrorAndAppPathsTest(root);
            OrientationLegacyCacheReuseTest(root);
            await LocalHistoryAsync(root);
            await LocalHistoryFallbackAsync(root);
            await LocalHistoryAllFailedMessageAsync(root);
            await AutoDownloadOptionsAndThumbnailCacheAsync(root);
            await RangeDownloadAsync(root);
            await IndependentToolDownloadAsync(root);
            string? realTool = Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_REAL_TOOL");
            if (!string.IsNullOrWhiteSpace(realTool)) await RealSingleToolDownloadAsync(root, realTool);
            Console.WriteLine($"PASS AssetParserSelfTest: {_checks} assertions; {DateTimeOffset.Now:o}; fixtures={root}");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("FAIL AssetParserSelfTest: " + error);
            return 1;
        }
    }

    private static void LinkExtractor()
    {
        string douyin = "8.74 G@v.fB Dhb:/ :1pm 08/22 大肥鱼没有卡用啦# 大肥鱼 # deepseek # 国模 https://v.douyin.com/e2BospmBhXc/ 复制此链接，打开Dou音搜索，直接观看视频!";
        string[] dy = ParserLinkExtractor.ExtractWebLinks(douyin);
        Check(dy.Length == 1 && dy[0] == "https://v.douyin.com/e2BospmBhXc/", "抖音分享文本准确提取短链且忽略前后口令：" + string.Join(",", dy));

        string xhs = "看这个超实用！https://www.xiaohongshu.com/explore/67a1b2c3d4e5?xsec_token=Ab_Cd-123&xsec_source=pc_share快去看看，别错过！";
        string[] xhsLinks = ParserLinkExtractor.ExtractWebLinks(xhs);
        Check(xhsLinks.Length == 1 && xhsLinks[0] == "https://www.xiaohongshu.com/explore/67a1b2c3d4e5?xsec_token=Ab_Cd-123&xsec_source=pc_share",
            "小红书链接紧贴中文无空格也能准确截断：" + string.Join(",", xhsLinks));

        string bili = "【超清实测】 https://b23.tv/AbCd123，以及完整地址（https://www.bilibili.com/video/BV1xx411c7mD?p=1&t=32）。";
        string[] biliLinks = ParserLinkExtractor.ExtractWebLinks(bili);
        Check(biliLinks.Length == 2
            && biliLinks[0] == "https://b23.tv/AbCd123"
            && biliLinks[1] == "https://www.bilibili.com/video/BV1xx411c7mD?p=1&t=32",
            "B站多链接与中文括号/句号标点正确分离：" + string.Join(",", biliLinks));

        string ks = "快手分享 https://v.kuaishou.com/9XyZ12 复制打开快手；视频号 https://channels.weixin.qq.com/web/pages/feed?oid=123&nid=456!";
        string[] ksLinks = ParserLinkExtractor.ExtractWebLinks(ks);
        Check(ksLinks.Length == 2
            && ksLinks[0] == "https://v.kuaishou.com/9XyZ12"
            && ksLinks[1] == "https://channels.weixin.qq.com/web/pages/feed?oid=123&nid=456",
            "快手与视频号分享文本都能提取：" + string.Join(",", ksLinks));

        string parens = "百科 (https://example.com/wiki/Foo_(bar))，重复 https://example.com/wiki/Foo_(bar)";
        string[] parenLinks = ParserLinkExtractor.ExtractWebLinks(parens);
        Check(parenLinks.Length == 1 && parenLinks[0] == "https://example.com/wiki/Foo_(bar)",
            "保留链接内成对括号并去除外层括号与重复链接：" + string.Join(",", parenLinks));

        string[] none = ParserLinkExtractor.ExtractWebLinks("这是一段纯中文分享文本，没有网址，只有口令 8.74 G@v.fB");
        Check(none.Length == 0, "不含 http/https 链接时返回空数组");

        Console.WriteLine("INFO LinkExtractor 抖音实测输出: " + string.Join(", ", dy));
    }

    private static void Adapter()
    {
        using JsonDocument document = JsonDocument.Parse("""
        {
          "title": "旅行记录|||作者信息",
          "text": "原始文案",
          "videos": [
            { "id": "same-video", "url": "https://media.example.invalid/a.mp4", "name": "主视频", "quality": "1080p", "bitrate": "6 Mbps", "format": "mp4", "size": 1048576, "thumbnail": "https://media.example.invalid/a.jpg" },
            { "id": "same-video", "url": "https://media.example.invalid/a-low.mp4", "name": "主视频", "quality": "720p", "format": "mp4" }
          ],
          "video": { "play_url": "https://media.example.invalid/b.mp4", "resolution": "720p" },
          "images": ["https://media.example.invalid/c.webp", { "image_url": "https://media.example.invalid/e.jpg" }, null, 17],
          "audio": "https://media.example.invalid/audio.mp3",
          "future_payload": { "downloadLink": "https://media.example.invalid/d.bin", "flag": true },
          "unexpected_field": { "newShape": [1, "two", null] }
        }
        """);
        ParserParseResult result = ParserResponseAdapter.Parse(document.RootElement);
        Check(result.Title == "旅行记录", "标题取 ||| 前段");
        Check(result.Text == "原始文案", "读取文案");
        Check(result.MediaItems.Count == 7, "已知和新增字段都能提取素材");
        Check(result.MediaItems.Count(item => item.Type == "视频") == 3, "视频数组与单视频字段都显示");
        Check(result.MediaItems.Count(item => item.Type == "图片") == 2, "图片字段显示");
        Check(result.MediaItems.Count(item => item.Type == "音频") == 1, "音频类型按接口字段和后缀归类");
        Check(result.MediaItems.Where(item => item.Name == "主视频").Select(item => item.GroupKey).Distinct().Count() == 1, "同视频不同清晰度共用画质组");
        Check(result.MediaItems.Any(item => item.Url.EndsWith("d.bin", StringComparison.Ordinal)), "未知扩展字段容错");
        Check(result.MediaItems.Any(item => item.Size == "1 MB"), "真实字节数格式化显示");
        Check(result.MediaItems.Any(item => item.Bitrate == "6 Mbps" && item.QualityOptionDisplay.Contains("1 MB", StringComparison.Ordinal)), "清晰度选项包含服务返回的码率和大小");
        Check(result.MediaItems.Any(item => item.Quality == "720p" && item.QualityOptionDisplay.Contains("码率未提供", StringComparison.Ordinal)
            && item.QualityOptionDisplay.Contains("大小未提供", StringComparison.Ordinal)), "缺失清晰度信息时明确显示未提供");
        Check(result.MediaItems.Any(item => item.ThumbnailUrl.EndsWith("a.jpg", StringComparison.Ordinal)), "读取缩略图字段");
        Check(result.MediaItems.Any(item => item.Url.EndsWith("c.webp", StringComparison.Ordinal) && item.ThumbnailUrl == item.Url), "图片没有独立封面时直接显示图片源");
        Check(new ParserAppOptions().DownloadMode == "manual", "下载默认为手动确认");
        Check(result.AdditionalInfo.Contains("unexpected_field", StringComparison.Ordinal), "未知字段保留为附加信息");
        using JsonDocument mixed = JsonDocument.Parse("""{"title":null,"videos":null,"video":5,"images":{"unexpected":[false,{}]},"another_new_field":{"x":{"y":{"z":0}}}}""");
        ParserParseResult tolerant = ParserResponseAdapter.Parse(mixed.RootElement);
        Check(tolerant.MediaItems.Count == 0, "空值和新结构不导致解析崩溃");
    }

    private static void VideoCoverFallback()
    {
        // 1) 组内视频先于图片：无封面视频取同条目/同组高清图片原图（优先 item.Url 而非低清 thumb）
        using (JsonDocument doc = JsonDocument.Parse("""
        {
          "title": "视频先于图片",
          "videos": [{ "url": "https://media.example.invalid/v-main.mp4", "quality": "1080p" }],
          "images": [
            { "url": "https://media.example.invalid/cover-low.jpg", "thumbnail": "https://media.example.invalid/cover-low-thumb.jpg", "quality": "360p" },
            { "url": "https://media.example.invalid/cover-hd.jpg", "thumbnail": "https://media.example.invalid/cover-hd-thumb.jpg", "quality": "1080p" }
          ]
        }
        """))
        {
            ParserParseResult parsed = ParserResponseAdapter.Parse(doc.RootElement);
            ParserMediaItem video = parsed.MediaItems.Single(item => item.Type == "视频");
            Check(video.ThumbnailUrl == "https://media.example.invalid/cover-hd.jpg", "视频先于图片时取最高清图片原图作封面：" + video.ThumbnailUrl);
            Console.WriteLine($"INFO VideoCoverFallback case=video_before_image group={video.GroupKey} display={video.ThumbnailUrl}");
        }

        // 2) 视频已有有效封面：不覆盖（即使同组有更高清图片）
        using (JsonDocument doc = JsonDocument.Parse("""
        {
          "title": "已有封面不换",
          "videos": [{ "url": "https://media.example.invalid/v-keep.mp4", "cover": "https://media.example.invalid/v-existing.jpg", "quality": "720p" }],
          "images": [{ "url": "https://media.example.invalid/img-4k.jpg", "quality": "4K" }]
        }
        """))
        {
            ParserParseResult parsed = ParserResponseAdapter.Parse(doc.RootElement);
            ParserMediaItem video = parsed.MediaItems.Single(item => item.Type == "视频");
            Check(video.ThumbnailUrl == "https://media.example.invalid/v-existing.jpg", "已有有效视频封面时不得被图片替换：" + video.ThumbnailUrl);
            Console.WriteLine($"INFO VideoCoverFallback case=existing_cover group={video.GroupKey} display={video.ThumbnailUrl}");
        }

        // 3) 多清晰度同一视频组中只要任一清晰度已有有效封面，整组不借图片封面
        var multiVariantItems = new List<ParserMediaItem>
        {
            new() { GroupKey = "videos:multi", Type = "视频", Quality = "1080p", Url = "https://media.example.invalid/m-1080.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "videos:multi", Type = "视频", Quality = "720p", Url = "https://media.example.invalid/m-720.mp4", ThumbnailUrl = "https://media.example.invalid/m-cover.jpg" },
            new() { GroupKey = "images:0", Type = "图片", Quality = "原图", Url = "https://media.example.invalid/other-orig.jpg", ThumbnailUrl = "https://media.example.invalid/other-orig.jpg" }
        };
        Dictionary<string, string> multiMap = ParserResponseAdapter.ResolveFallbackThumbnailMap(multiVariantItems);
        Check(!multiMap.ContainsKey("视频:videos:multi"), "同视频组任一清晰度已有有效封面时不生成回退覆盖");
        Console.WriteLine("INFO VideoCoverFallback case=multi_variant_existing group=videos:multi fallback=<none>");

        // 4) 视频下载地址/视频后缀不得当封面：坏 cover 回退到高清图；无可用图保持为空
        using (JsonDocument doc = JsonDocument.Parse("""
        {
          "title": "拒绝视频地址作封面",
          "videos": [{ "url": "https://media.example.invalid/bad.mp4", "cover": "https://media.example.invalid/bad.mp4" }],
          "images": [
            { "url": "https://media.example.invalid/fake-img.mp4", "quality": "4K" },
            { "url": "https://media.example.invalid/real-img.jpg", "quality": "高清" }
          ]
        }
        """))
        {
            ParserParseResult parsed = ParserResponseAdapter.Parse(doc.RootElement);
            ParserMediaItem video = parsed.MediaItems.Single(item => item.Type == "视频");
            Check(video.ThumbnailUrl == "https://media.example.invalid/real-img.jpg", "拒绝视频下载地址及视频后缀作为封面并改取真实图片：" + video.ThumbnailUrl);
            Console.WriteLine($"INFO VideoCoverFallback case=reject_video_url group={video.GroupKey} display={video.ThumbnailUrl}");
        }

        var noUsableImageItems = new List<ParserMediaItem>
        {
            new() { GroupKey = "videos:0", Type = "视频", Url = "https://media.example.invalid/play-noext", ThumbnailUrl = "https://media.example.invalid/play-noext" },
            new() { GroupKey = "images:0", Type = "图片", Url = "https://media.example.invalid/play-noext", ThumbnailUrl = string.Empty },
            new() { GroupKey = "images:1", Type = "图片", Url = "https://media.example.invalid/clip.webm", ThumbnailUrl = string.Empty }
        };
        Dictionary<string, string> noUsableMap = ParserResponseAdapter.ResolveFallbackThumbnailMap(noUsableImageItems);
        Check(!noUsableMap.ContainsKey("视频:videos:0"), "无可用图片且候选仅为视频地址时保持无封面");
        Console.WriteLine("INFO VideoCoverFallback case=no_usable_image group=videos:0 fallback=<none>");

        // 5) 两个组交错（显式非根归属 + 共享 GroupKey）：各取本组，绝不串组借图
        var interleavedGroups = new List<ParserMediaItem>
        {
            new() { GroupKey = "g1", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "视频", Url = "https://media.example.invalid/v1.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "g2", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "视频", Url = "https://media.example.invalid/v2.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "g1", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "图片", Quality = "高清", Url = "https://media.example.invalid/g1.jpg", ThumbnailUrl = "https://media.example.invalid/g1-thumb.jpg" },
            new() { GroupKey = "g2", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "图片", Quality = "4K", Url = "https://media.example.invalid/g2.jpg", ThumbnailUrl = "https://media.example.invalid/g2-thumb.jpg" }
        };
        Dictionary<string, string> interleavedMap = ParserResponseAdapter.ResolveFallbackThumbnailMap(interleavedGroups);
        Check(interleavedMap.GetValueOrDefault("视频:g1") == "https://media.example.invalid/g1.jpg"
            && interleavedMap.GetValueOrDefault("视频:g2") == "https://media.example.invalid/g2.jpg",
            "显式同组交错时各自取本组高清图片封面");
        Console.WriteLine($"INFO VideoCoverFallback case=interleaved_explicit g1={interleavedMap["视频:g1"]} g2={interleavedMap["视频:g2"]}");

        var missingOneGroup = new List<ParserMediaItem>
        {
            new() { GroupKey = "g1", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "视频", Url = "https://media.example.invalid/v1.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "g2", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "视频", Url = "https://media.example.invalid/v2.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "g2", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "图片", Quality = "原图", Url = "https://media.example.invalid/g2.jpg", ThumbnailUrl = "https://media.example.invalid/g2.jpg" }
        };
        Dictionary<string, string> missingOneMap = ParserResponseAdapter.ResolveFallbackThumbnailMap(missingOneGroup);
        Check(!missingOneMap.ContainsKey("视频:g1") && missingOneMap.GetValueOrDefault("视频:g2") == "https://media.example.invalid/g2.jpg",
            "显式分组中缺图组绝不借用别组图片封面");
        Console.WriteLine($"INFO VideoCoverFallback case=no_cross_group_borrow g1=<none> g2={missingOneMap["视频:g2"]}");

        // 6) 根集合 JSON 跨 videos/images 共享业务 id（含纯数字 id）：交错匹配且缺图组不串图（含存在未配对图片 id3 也不误借）且保持基线 GroupKey
        using (JsonDocument doc = JsonDocument.Parse("""
        {
          "title": "跨集合ID交错",
          "videos": [
            { "id": "1", "url": "https://media.example.invalid/id1.mp4" },
            { "id": "2", "url": "https://media.example.invalid/id2.mp4" }
          ],
          "images": [
            { "id": "2", "url": "https://media.example.invalid/id2.jpg", "quality": "1080p" },
            { "id": "3", "url": "https://media.example.invalid/id3.jpg", "quality": "4K" }
          ]
        }
        """))
        {
            ParserParseResult parsed = ParserResponseAdapter.Parse(doc.RootElement);
            ParserMediaItem v1 = parsed.MediaItems.Single(item => item.Url.EndsWith("id1.mp4", StringComparison.Ordinal));
            ParserMediaItem v2 = parsed.MediaItems.Single(item => item.Url.EndsWith("id2.mp4", StringComparison.Ordinal));
            Check(v1.GroupKey == "videos:0" && v2.GroupKey == "videos:1",
                $"跨集合共享id不改变基线 GroupKey：v1={v1.GroupKey}, v2={v2.GroupKey}");
            Check(string.IsNullOrEmpty(v1.ThumbnailUrl), "跨集合共享id场景中无匹配图片的 id1 视频保持无封面：" + v1.ThumbnailUrl);
            Check(v2.ThumbnailUrl == "https://media.example.invalid/id2.jpg", "跨集合共享id场景中 id2 视频取 id2 图片封面：" + v2.ThumbnailUrl);
            Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(parsed.MediaItems).Count == 0,
                "解析后再次走 BuildResultGroups 路径时 id1 仍不得误借 id2/id3 图片");
            Console.WriteLine($"INFO VideoCoverFallback case=cross_collection_id v1Group={v1.GroupKey} v1={v1.ThumbnailUrl} v2Group={v2.GroupKey} v2={v2.ThumbnailUrl}");
        }

        // 6b) 返工反例①：根数组视频 id=A、图片 id=B 均唯一且无交集，A 绝不得误借 B（解析态与再查询均一致）
        using (JsonDocument doc = JsonDocument.Parse("""
        {
          "title": "显式不同组无交集",
          "videos": [{ "id": "A", "url": "https://media.example.invalid/disjoint-a.mp4" }],
          "images": [{ "id": "B", "url": "https://media.example.invalid/disjoint-b.jpg", "quality": "原图" }]
        }
        """))
        {
            ParserParseResult parsed = ParserResponseAdapter.Parse(doc.RootElement);
            ParserMediaItem vA = parsed.MediaItems.Single(item => item.Type == "视频");
            Check(vA.GroupKey == "videos:0", "唯一显式 id=A 保持基线 GroupKey=videos:0：" + vA.GroupKey);
            Check(string.IsNullOrEmpty(vA.ThumbnailUrl), "根数组视频 id=A 不得误借无交集图片 id=B：" + vA.ThumbnailUrl);
            Check(!ParserResponseAdapter.ResolveFallbackThumbnailMap(parsed.MediaItems).ContainsKey(ParserResponseAdapter.GetResultGroupKey(vA)),
                "再次按 BuildResultGroups 键解析时 id=A 仍不得误借 id=B");
            Console.WriteLine($"INFO VideoCoverFallback case=disjoint_explicit_ab vGroup={ParserResponseAdapter.GetResultGroupKey(vA)} vCover=<none>");
        }

        // 6c) 返工反例①：本组图无效（视频直链/后缀）且旁组有有效图，本组不得向外组借图
        using (JsonDocument doc = JsonDocument.Parse("""
        {
          "title": "本组图无效且旁组有图",
          "videos": [{ "id": "A", "url": "https://media.example.invalid/inv-a.mp4" }],
          "images": [
            { "id": "A", "url": "https://media.example.invalid/inv-a.mp4", "quality": "4K" },
            { "id": "B", "url": "https://media.example.invalid/adj-b.jpg", "quality": "原图" }
          ]
        }
        """))
        {
            ParserParseResult parsed = ParserResponseAdapter.Parse(doc.RootElement);
            ParserMediaItem vA = parsed.MediaItems.Single(item => item.Type == "视频");
            Check(string.IsNullOrEmpty(vA.ThumbnailUrl), "本组 id=A 图片无效时不得借用旁组 id=B 图片：" + vA.ThumbnailUrl);
            Check(!ParserResponseAdapter.ResolveFallbackThumbnailMap(parsed.MediaItems).ContainsKey(ParserResponseAdapter.GetResultGroupKey(vA)),
                "二次解析时本组图无效仍不得借旁组图");
            Console.WriteLine($"INFO VideoCoverFallback case=own_group_invalid_adj_valid vGroup={ParserResponseAdapter.GetResultGroupKey(vA)} vCover=<none>");
        }

        using (JsonDocument doc = JsonDocument.Parse("""
        {
          "title": "本组图无效且存在无ID图",
          "videos": [{ "id": "A", "url": "https://media.example.invalid/inv2-a.mp4" }],
          "images": [
            { "id": "A", "url": "https://media.example.invalid/inv2-clip.webm", "quality": "4K" },
            { "url": "https://media.example.invalid/untagged-other.jpg", "quality": "原图" }
          ]
        }
        """))
        {
            ParserParseResult parsed = ParserResponseAdapter.Parse(doc.RootElement);
            ParserMediaItem vA = parsed.MediaItems.Single(item => item.Type == "视频");
            Check(string.IsNullOrEmpty(vA.ThumbnailUrl), "本组 id=A 已声明无效图时也不得借用无 ID 图片：" + vA.ThumbnailUrl);
        }

        using (JsonDocument doc = JsonDocument.Parse("""
        {
          "title": "多个显式视频ID与无ID图",
          "videos": [
            { "id": "A", "url": "https://media.example.invalid/two-a.mp4" },
            { "id": "B", "url": "https://media.example.invalid/two-b.mp4" }
          ],
          "images": [{ "url": "https://media.example.invalid/ambiguous.jpg", "quality": "原图" }]
        }
        """))
        {
            ParserParseResult parsed = ParserResponseAdapter.Parse(doc.RootElement);
            Check(parsed.MediaItems.Where(item => item.Type == "视频").All(item => string.IsNullOrEmpty(item.ThumbnailUrl)),
                "存在多个显式视频身份时不得猜测借用无 ID 图片");
        }

        // 6d) 返工反例②：视频 id 依次为 a、id:a、id:a，图片 id=a —— 不撞键、保持 2 个视频组（选中下载目标数=2），且仅 a 借到图
        using (JsonDocument doc = JsonDocument.Parse("""
        {
          "title": "业务前缀碰撞回归",
          "videos": [
            { "id": "a", "name": "视频A", "url": "https://media.example.invalid/col-a.mp4", "quality": "1080p" },
            { "id": "id:a", "name": "视频ID冒号A", "url": "https://media.example.invalid/col-ida-1080.mp4", "quality": "1080p" },
            { "id": "id:a", "name": "视频ID冒号A", "url": "https://media.example.invalid/col-ida-720.mp4", "quality": "720p" }
          ],
          "images": [
            { "id": "a", "url": "https://media.example.invalid/col-img-a.jpg", "quality": "原图" }
          ]
        }
        """))
        {
            ParserParseResult parsed = ParserResponseAdapter.Parse(doc.RootElement);
            ParserMediaItem vA = parsed.MediaItems.Single(item => item.Url.EndsWith("col-a.mp4", StringComparison.Ordinal));
            ParserMediaItem vIdA1080 = parsed.MediaItems.Single(item => item.Url.EndsWith("col-ida-1080.mp4", StringComparison.Ordinal));
            ParserMediaItem vIdA720 = parsed.MediaItems.Single(item => item.Url.EndsWith("col-ida-720.mp4", StringComparison.Ordinal));
            string[] videoGroupKeys = parsed.MediaItems
                .Where(item => item.Type == "视频")
                .Select(ParserResponseAdapter.GetResultGroupKey)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            Check(vA.GroupKey == "videos:0" && vIdA1080.GroupKey == "videos:id:a" && vIdA720.GroupKey == "videos:id:a",
                $"业务 id=a 与 id=id:a 不得撞键：a={vA.GroupKey}, id:a1={vIdA1080.GroupKey}, id:a2={vIdA720.GroupKey}");
            Check(videoGroupKeys.Length == 2
                && videoGroupKeys.Contains("视频:videos:0", StringComparer.Ordinal)
                && videoGroupKeys.Contains("视频:videos:id:a", StringComparer.Ordinal),
                "真实视频分组键必须保持 2 组（视频下载目标数=2），实际：" + string.Join(", ", videoGroupKeys));
            Check(vA.ThumbnailUrl == "https://media.example.invalid/col-img-a.jpg", "id=a 视频取得 id=a 图片封面：" + vA.ThumbnailUrl);
            Check(string.IsNullOrEmpty(vIdA1080.ThumbnailUrl) && string.IsNullOrEmpty(vIdA720.ThumbnailUrl),
                "id=id:a 视频组不得串借 id=a 图片封面");
            Check(!ParserResponseAdapter.ResolveFallbackThumbnailMap(parsed.MediaItems).ContainsKey("视频:videos:id:a"),
                "二次按 BuildResultGroups 路径解析时视频组 videos:id:a 仍不得串借 id=a 图片");
            Console.WriteLine($"INFO VideoCoverFallback case=id_prefix_collision videoGroups={videoGroupKeys.Length} keys={string.Join("|", videoGroupKeys)} vACover={vA.ThumbnailUrl} vIdACover=<none>");
        }

        // 反向核验：图片 id=id:a 时，仅视频 id=id:a 借到图，视频 id=a 不串图，仍保持 2 个视频组
        using (JsonDocument doc = JsonDocument.Parse("""
        {
          "title": "业务前缀碰撞反向回归",
          "videos": [
            { "id": "a", "url": "https://media.example.invalid/rev-a.mp4", "quality": "1080p" },
            { "id": "id:a", "url": "https://media.example.invalid/rev-ida-1080.mp4", "quality": "1080p" },
            { "id": "id:a", "url": "https://media.example.invalid/rev-ida-720.mp4", "quality": "720p" }
          ],
          "images": [
            { "id": "id:a", "url": "https://media.example.invalid/rev-img-ida.jpg", "quality": "原图" }
          ]
        }
        """))
        {
            ParserParseResult parsed = ParserResponseAdapter.Parse(doc.RootElement);
            ParserMediaItem vA = parsed.MediaItems.Single(item => item.Url.EndsWith("rev-a.mp4", StringComparison.Ordinal));
            ParserMediaItem vIdA1080 = parsed.MediaItems.Single(item => item.Url.EndsWith("rev-ida-1080.mp4", StringComparison.Ordinal));
            ParserMediaItem vIdA720 = parsed.MediaItems.Single(item => item.Url.EndsWith("rev-ida-720.mp4", StringComparison.Ordinal));
            int videoGroupCount = parsed.MediaItems.Where(item => item.Type == "视频").Select(ParserResponseAdapter.GetResultGroupKey).Distinct(StringComparer.Ordinal).Count();
            Check(videoGroupCount == 2, "反向碰撞场景仍保持 2 个视频组");
            Check(string.IsNullOrEmpty(vA.ThumbnailUrl), "反向碰撞场景 id=a 不得串借 id=id:a 图片");
            Check(vIdA1080.ThumbnailUrl == "https://media.example.invalid/rev-img-ida.jpg"
                && vIdA720.ThumbnailUrl == "https://media.example.invalid/rev-img-ida.jpg",
                "反向碰撞场景 id=id:a 两档清晰度均取得 id=id:a 图片封面");
        }

        // 6e) 同名不同档回归：同组两档无封面取同组高清图；其中一档已有有效封面则不换
        using (JsonDocument doc = JsonDocument.Parse("""
        {
          "title": "同名不同档无封面",
          "videos": [
            { "id": "same-name", "name": "主视频", "url": "https://media.example.invalid/sn-1080.mp4", "quality": "1080p" },
            { "id": "same-name", "name": "主视频", "url": "https://media.example.invalid/sn-720.mp4", "quality": "720p" }
          ],
          "images": [
            { "id": "same-name", "url": "https://media.example.invalid/sn-low.jpg", "quality": "480p" },
            { "id": "same-name", "url": "https://media.example.invalid/sn-hd.jpg", "quality": "原图" }
          ]
        }
        """))
        {
            ParserParseResult parsed = ParserResponseAdapter.Parse(doc.RootElement);
            ParserMediaItem[] vids = parsed.MediaItems.Where(item => item.Type == "视频").ToArray();
            Check(vids.Select(ParserResponseAdapter.GetResultGroupKey).Distinct(StringComparer.Ordinal).Single() == "视频:videos:same-name",
                "同名不同档归入同一视频组");
            Check(vids.All(item => item.ThumbnailUrl == "https://media.example.invalid/sn-hd.jpg"),
                "同名不同档均取本组最高清图片原图");
            Console.WriteLine("INFO VideoCoverFallback case=same_name_multi_quality group=视频:videos:same-name display=https://media.example.invalid/sn-hd.jpg");
        }

        // 7) 纯图片与纯视频保持原样
        using (JsonDocument doc = JsonDocument.Parse("""{"title":"纯图","images":[{"url":"https://media.example.invalid/only.jpg","thumbnail":"https://media.example.invalid/only-thumb.jpg"}]}"""))
        {
            ParserParseResult parsed = ParserResponseAdapter.Parse(doc.RootElement);
            ParserMediaItem img = parsed.MediaItems.Single();
            Check(img.Type == "图片" && img.ThumbnailUrl == "https://media.example.invalid/only-thumb.jpg", "纯图片保留既有缩略图不变");
        }
        using (JsonDocument doc = JsonDocument.Parse("""{"title":"纯视频","videos":[{"url":"https://media.example.invalid/only.mp4"}]}"""))
        {
            ParserParseResult parsed = ParserResponseAdapter.Parse(doc.RootElement);
            ParserMediaItem vid = parsed.MediaItems.Single();
            Check(vid.Type == "视频" && string.IsNullOrEmpty(vid.ThumbnailUrl), "纯视频无封面保持为空");
        }

        // 8) 不跨条目串图 + 旧历史记录回归（无 ID 正例、显式不同组反例、字面 id:a 不剥离前缀）
        var entry1 = new ParserHistoryEntry
        {
            Id = "entry-1",
            MediaItems = new List<ParserMediaItem>
            {
                new() { GroupKey = "videos:0", Type = "视频", Url = "https://media.example.invalid/e1.mp4", ThumbnailUrl = string.Empty }
            }
        };
        var entry2 = new ParserHistoryEntry
        {
            Id = "entry-2",
            MediaItems = new List<ParserMediaItem>
            {
                new() { GroupKey = "images:0", Type = "图片", Url = "https://media.example.invalid/e2.jpg", ThumbnailUrl = "https://media.example.invalid/e2.jpg" }
            }
        };
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(entry1.MediaItems).Count == 0
            && ParserResponseAdapter.ResolveFallbackThumbnailMap(entry2.MediaItems).Count == 0,
            "不同解析条目之间不得串图借封面");

        // 旧历史无归属字段（只有 videos:0/images:0 序号）：按裁决宁可无封面不许串图，不得再借图
        var legacyEntry = new ParserHistoryEntry
        {
            Id = "entry-legacy",
            MediaItems = new List<ParserMediaItem>
            {
                new() { GroupKey = "videos:0", Type = "视频", Url = "https://media.example.invalid/legacy.mp4", ThumbnailUrl = string.Empty },
                new() { GroupKey = "images:0", Type = "图片", Quality = "原图", Url = "https://media.example.invalid/legacy-orig.jpg", ThumbnailUrl = "https://media.example.invalid/legacy-small.jpg" }
            }
        };
        Dictionary<string, string> legacyMap = ParserResponseAdapter.ResolveFallbackThumbnailMap(legacyEntry.MediaItems);
        Check(!legacyMap.ContainsKey("视频:videos:0"),
            "旧历史只有 videos:0/images:0 序号且无归属字段时不得借图");
        Console.WriteLine($"INFO VideoCoverFallback case=legacy_history entry={legacyEntry.Id} display=<none>");

        // 旧历史 videos:A / images:A 缺持久化字段时，不凭跨集合名称猜测重配
        var legacySameNamedNoScope = new List<ParserMediaItem>
        {
            new() { GroupKey = "videos:A", Type = "视频", Url = "https://media.example.invalid/old-same-a.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "images:A", Type = "图片", Url = "https://media.example.invalid/old-same-a.jpg", ThumbnailUrl = "https://media.example.invalid/old-same-a.jpg" }
        };
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(legacySameNamedNoScope).Count == 0,
            "旧历史 videos:A 与 images:A 缺少持久化归属字段时不得跨集合猜借");

        // 新记录持久化往返：A/B 显式异组、a/id:a 碰撞、A 图无效、无 ID 根集合正例与矛盾字段拦截
        using (JsonDocument doc = JsonDocument.Parse("""
        {
          "title": "持久化异组AB",
          "videos": [{ "id": "A", "url": "https://media.example.invalid/pers-a.mp4" }],
          "images": [{ "id": "B", "url": "https://media.example.invalid/pers-b.jpg", "quality": "原图" }]
        }
        """))
        {
            ParserParseResult parsed = ParserResponseAdapter.Parse(doc.RootElement);
            string json = JsonSerializer.Serialize(parsed.MediaItems);
            List<ParserMediaItem> reloaded = JsonSerializer.Deserialize<List<ParserMediaItem>>(json)!;
            ParserMediaItem vA = reloaded.Single(item => item.Type == "视频");
            Check(vA.CoverGroupScope == ParserResponseAdapter.CoverScopeRootId && vA.CoverGroupId == "A",
                "序列化往返保留视频显式封面归属 A");
            Check(!ParserResponseAdapter.ResolveFallbackThumbnailMap(reloaded).ContainsKey(ParserResponseAdapter.GetResultGroupKey(vA)),
                "持久化重载后视频 A 仍不得借用图片 B");
        }

        using (JsonDocument doc = JsonDocument.Parse("""
        {
          "title": "持久化无ID根集合正例",
          "videos": [{ "url": "https://media.example.invalid/pers-root.mp4" }],
          "images": [
            { "url": "https://media.example.invalid/pers-root-low.jpg", "quality": "360p" },
            { "url": "https://media.example.invalid/pers-root-hd.jpg", "quality": "1080p" }
          ]
        }
        """))
        {
            ParserParseResult parsed = ParserResponseAdapter.Parse(doc.RootElement);
            string json = JsonSerializer.Serialize(parsed.MediaItems);
            List<ParserMediaItem> reloaded = JsonSerializer.Deserialize<List<ParserMediaItem>>(json)!;
            ParserMediaItem vRoot = reloaded.Single(item => item.Type == "视频");
            vRoot.ThumbnailUrl = string.Empty;
            Dictionary<string, string> reloadedFallback = ParserResponseAdapter.ResolveFallbackThumbnailMap(reloaded);
            Check(vRoot.CoverGroupScope == ParserResponseAdapter.CoverScopeRoot && vRoot.CoverGroupId is null,
                "序列化往返保留新记录未标号根集合标记");
            Check(reloadedFallback.GetValueOrDefault(ParserResponseAdapter.GetResultGroupKey(vRoot)) == "https://media.example.invalid/pers-root-hd.jpg",
                "明确同一根集合无 ID 新记录重载后仍回退到高清图片");
        }

        var corruptScopeItems = new List<ParserMediaItem>
        {
            new() { GroupKey = "videos:0", CoverGroupScope = ParserResponseAdapter.CoverScopeRoot, CoverGroupId = "A", Type = "视频", Url = "https://media.example.invalid/corrupt.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "images:0", CoverGroupScope = ParserResponseAdapter.CoverScopeRoot, Type = "图片", Url = "https://media.example.invalid/corrupt.jpg", ThumbnailUrl = "https://media.example.invalid/corrupt.jpg" }
        };
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(corruptScopeItems).Count == 0,
            "CoverGroupScope 与 CoverGroupId 矛盾时按归属不明拒绝借图");

        var legacyRawJson = """[{"Id":"v1","GroupKey":"videos:0","Type":"视频","Url":"https://media.example.invalid/old0.mp4","ThumbnailUrl":""},{"Id":"i1","GroupKey":"images:0","Type":"图片","Url":"https://media.example.invalid/old0.jpg","ThumbnailUrl":"https://media.example.invalid/old0.jpg"}]""";
        List<ParserMediaItem> legacyDeserialized = JsonSerializer.Deserialize<List<ParserMediaItem>>(legacyRawJson)!;
        Check(legacyDeserialized.All(item => item.CoverGroupScope is null && item.CoverGroupId is null),
            "缺字段旧记录反序列化后不伪造归属字段");
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(legacyDeserialized).Count == 0,
            "缺字段旧记录反序列化后不借图");
        string reserializedLegacy = JsonSerializer.Serialize(legacyDeserialized);
        Check(!reserializedLegacy.Contains("CoverGroupScope", StringComparison.Ordinal)
            && !reserializedLegacy.Contains("CoverGroupId", StringComparison.Ordinal),
            "缺字段旧记录再次序列化不写入空归属字段");

        var legacyDisjoint = new List<ParserMediaItem>
        {
            new() { GroupKey = "videos:A", Type = "视频", Url = "https://media.example.invalid/old-a.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "images:B", Type = "图片", Url = "https://media.example.invalid/old-b.jpg", ThumbnailUrl = "https://media.example.invalid/old-b.jpg" }
        };
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(legacyDisjoint).Count == 0,
            "旧历史显式不同组 videos:A 与 images:B 不得互借");

        var legacyLiteralIdPrefix = new List<ParserMediaItem>
        {
            new() { GroupKey = "videos:id:a", Type = "视频", Url = "https://media.example.invalid/old-ida.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "videos:0", Type = "视频", Url = "https://media.example.invalid/old-a0.mp4", ThumbnailUrl = "https://media.example.invalid/old-a0.jpg" },
            new() { GroupKey = "images:0", Type = "图片", Url = "https://media.example.invalid/old-a0.jpg", ThumbnailUrl = "https://media.example.invalid/old-a0.jpg" }
        };
        Check(!ParserResponseAdapter.ResolveFallbackThumbnailMap(legacyLiteralIdPrefix).ContainsKey("视频:videos:id:a"),
            "旧历史字面 videos:id:a 不得剥离 id: 前缀并借用 images:0");

        var legacyInvalidOwnGroup = new List<ParserMediaItem>
        {
            new() { GroupKey = "g1", Type = "视频", Url = "https://media.example.invalid/lg1.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "g1", Type = "图片", Url = "https://media.example.invalid/lg1.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "g2", Type = "图片", Url = "https://media.example.invalid/lg2.jpg", ThumbnailUrl = "https://media.example.invalid/lg2.jpg" }
        };
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(legacyInvalidOwnGroup).Count == 0,
            "旧历史本组 g1 图无效且旁组 g2 有图时不得借用 g2");

        // 9) 返工契约回归：相同非索引 GroupKey（如 extra:gallery）不得绕过归属检查
        var legacyExtraBothMissing = new List<ParserMediaItem>
        {
            new() { GroupKey = "extra:gallery", Type = "视频", Url = "https://media.example.invalid/ex-old-v.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "extra:gallery", Type = "图片", Quality = "原图", Url = "https://media.example.invalid/ex-old-i.jpg", ThumbnailUrl = "https://media.example.invalid/ex-old-i.jpg" }
        };
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(legacyExtraBothMissing).Count == 0,
            "旧记录 extra:gallery 双方均无归属字段时不得按同键借图");

        var conflictRootIdAVideoNonRootImg = new List<ParserMediaItem>
        {
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeRoot, CoverGroupId = "A", Type = "视频", Url = "https://media.example.invalid/ex-c1-v.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "图片", Quality = "原图", Url = "https://media.example.invalid/ex-c1-i.jpg", ThumbnailUrl = "https://media.example.invalid/ex-c1-i.jpg" }
        };
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(conflictRootIdAVideoNonRootImg).Count == 0,
            "视频 scope=root 且 ID=A 冲突时不得凭相同 extra:gallery 键借图");

        var conflictRootIdAVideoMissingImg = new List<ParserMediaItem>
        {
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeRoot, CoverGroupId = "A", Type = "视频", Url = "https://media.example.invalid/ex-c2-v.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "extra:gallery", Type = "图片", Quality = "原图", Url = "https://media.example.invalid/ex-c2-i.jpg", ThumbnailUrl = "https://media.example.invalid/ex-c2-i.jpg" }
        };
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(conflictRootIdAVideoMissingImg).Count == 0,
            "视频 scope=root+A 冲突且图片无归属时不得借图");

        var imageOnlyMissingScope = new List<ParserMediaItem>
        {
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "视频", Url = "https://media.example.invalid/ex-i1-v.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "extra:gallery", Type = "图片", Quality = "原图", Url = "https://media.example.invalid/ex-i1-i.jpg", ThumbnailUrl = "https://media.example.invalid/ex-i1-i.jpg" }
        };
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(imageOnlyMissingScope).Count == 0,
            "仅图片缺失归属标识时不得进入精确键表被借用");

        var imageConflictRootIdA = new List<ParserMediaItem>
        {
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "视频", Url = "https://media.example.invalid/ex-i2-v.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeRoot, CoverGroupId = "A", Type = "图片", Quality = "原图", Url = "https://media.example.invalid/ex-i2-i.jpg", ThumbnailUrl = "https://media.example.invalid/ex-i2-i.jpg" }
        };
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(imageConflictRootIdA).Count == 0,
            "仅图片 scope=root+A 冲突时不得被借用");

        var videoOnlyMissingScope = new List<ParserMediaItem>
        {
            new() { GroupKey = "extra:gallery", Type = "视频", Url = "https://media.example.invalid/ex-v1-v.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "图片", Quality = "原图", Url = "https://media.example.invalid/ex-v1-i.jpg", ThumbnailUrl = "https://media.example.invalid/ex-v1-i.jpg" }
        };
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(videoOnlyMissingScope).Count == 0,
            "仅视频缺失归属标识时不得借用非根图片");

        var mixedVideoOwnership = new List<ParserMediaItem>
        {
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "视频", Url = "https://media.example.invalid/ex-mv-1.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "extra:gallery", Type = "视频", Url = "https://media.example.invalid/ex-mv-2.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "图片", Quality = "原图", Url = "https://media.example.invalid/ex-mv-i.jpg", ThumbnailUrl = "https://media.example.invalid/ex-mv-i.jpg" }
        };
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(mixedVideoOwnership).Count == 0,
            "同组视频变体混有缺失归属项时不得借图");

        var mixedVideoRootAndNonRoot = new List<ParserMediaItem>
        {
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "视频", Url = "https://media.example.invalid/ex-mvr-1.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeRoot, Type = "视频", Url = "https://media.example.invalid/ex-mvr-2.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "图片", Quality = "原图", Url = "https://media.example.invalid/ex-mvr-i.jpg", ThumbnailUrl = "https://media.example.invalid/ex-mvr-i.jpg" }
        };
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(mixedVideoRootAndNonRoot).Count == 0,
            "同组视频变体混有 root 与 nonroot 归属时不得借图");

        var mixedImageWithUnknown = new List<ParserMediaItem>
        {
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "视频", Url = "https://media.example.invalid/ex-mi1-v.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "图片", Quality = "720p", Url = "https://media.example.invalid/ex-mi1-known.jpg", ThumbnailUrl = "https://media.example.invalid/ex-mi1-known.jpg" },
            new() { GroupKey = "extra:gallery", Type = "图片", Quality = "原图", Url = "https://media.example.invalid/ex-mi1-unknown.jpg", ThumbnailUrl = "https://media.example.invalid/ex-mi1-unknown.jpg" }
        };
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(mixedImageWithUnknown).Count == 0,
            "同键图片混有未知归属项时整组按归属不明拒绝借图");

        var mixedImageWithRoot = new List<ParserMediaItem>
        {
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "视频", Url = "https://media.example.invalid/ex-mi2-v.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "图片", Quality = "720p", Url = "https://media.example.invalid/ex-mi2-nr.jpg", ThumbnailUrl = "https://media.example.invalid/ex-mi2-nr.jpg" },
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeRoot, Type = "图片", Quality = "原图", Url = "https://media.example.invalid/ex-mi2-root.jpg", ThumbnailUrl = "https://media.example.invalid/ex-mi2-root.jpg" }
        };
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(mixedImageWithRoot).Count == 0,
            "同键图片混有 nonroot 与 root 时整组拒绝借图");

        var mixedImageWithExplicitId = new List<ParserMediaItem>
        {
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "视频", Url = "https://media.example.invalid/ex-mi3-v.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "图片", Quality = "720p", Url = "https://media.example.invalid/ex-mi3-nr.jpg", ThumbnailUrl = "https://media.example.invalid/ex-mi3-nr.jpg" },
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeId, CoverGroupId = "X", Type = "图片", Quality = "原图", Url = "https://media.example.invalid/ex-mi3-id.jpg", ThumbnailUrl = "https://media.example.invalid/ex-mi3-id.jpg" }
        };
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(mixedImageWithExplicitId).Count == 0,
            "同键图片混有 nonroot 与显式 ID 时整组拒绝借图");

        var incompatibleScopes = new List<ParserMediaItem>
        {
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "视频", Url = "https://media.example.invalid/ex-inc-v.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeRoot, Type = "图片", Quality = "原图", Url = "https://media.example.invalid/ex-inc-i.jpg", ThumbnailUrl = "https://media.example.invalid/ex-inc-i.jpg" }
        };
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(incompatibleScopes).Count == 0,
            "视频 nonroot 与图片 root 即使同键也不得借图");

        var incompatibleScopesReverse = new List<ParserMediaItem>
        {
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeRoot, Type = "视频", Url = "https://media.example.invalid/ex-incr-v.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "图片", Quality = "原图", Url = "https://media.example.invalid/ex-incr-i.jpg", ThumbnailUrl = "https://media.example.invalid/ex-incr-i.jpg" }
        };
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(incompatibleScopesReverse).Count == 0,
            "视频 root 与图片 nonroot 即使同键也不得借图");

        var validNonRootWithUnrelatedUnknown = new List<ParserMediaItem>
        {
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "视频", Url = "https://media.example.invalid/ex-ok-v.mp4", ThumbnailUrl = string.Empty },
            new() { GroupKey = "extra:gallery", CoverGroupScope = ParserResponseAdapter.CoverScopeNonRoot, Type = "图片", Quality = "原图", Url = "https://media.example.invalid/ex-ok-i.jpg", ThumbnailUrl = "https://media.example.invalid/ex-ok-i.jpg" },
            new() { GroupKey = "legacy:0", Type = "图片", Quality = "原图", Url = "https://media.example.invalid/ex-other-unk.jpg", ThumbnailUrl = "https://media.example.invalid/ex-other-unk.jpg" }
        };
        Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(validNonRootWithUnrelatedUnknown).GetValueOrDefault("视频:extra:gallery") == "https://media.example.invalid/ex-ok-i.jpg",
            "其他键的未知图片不应破坏明确同组 nonroot 的正常借图");

        using (JsonDocument doc = JsonDocument.Parse("""
        {
          "title": "本组A图webm不同URL不被去重",
          "videos": [{ "id": "A", "url": "https://media.example.invalid/inv-webm-a.mp4" }],
          "images": [
            { "id": "A", "url": "https://media.example.invalid/inv-webm-a-clip.webm", "quality": "4K" },
            { "id": "B", "url": "https://media.example.invalid/inv-webm-b.jpg", "quality": "原图" }
          ]
        }
        """))
        {
            ParserParseResult parsed = ParserResponseAdapter.Parse(doc.RootElement);
            Check(parsed.MediaItems.Count(item => item.Type == "图片") == 2,
                "A组无效图片使用不同 .webm URL 时不得被去重，必须真实保留两条图片项");
            ParserMediaItem vA = parsed.MediaItems.Single(item => item.Type == "视频");
            Check(string.IsNullOrEmpty(vA.ThumbnailUrl),
                "A组 .webm 无效图未被去重时视频 A 仍不得借用旁组 B 图：" + vA.ThumbnailUrl);
            Check(ParserResponseAdapter.ResolveFallbackThumbnailMap(parsed.MediaItems).Count == 0,
                "二次解析时 A组 .webm 仍阻断向旁组 B 借图");
        }

        using (JsonDocument doc = JsonDocument.Parse("""
        {
          "title": "根集合与非根集合共存正例",
          "videos": [{ "url": "https://media.example.invalid/mix-root-v.mp4", "quality": "1080p" }],
          "images": [{ "url": "https://media.example.invalid/mix-root-i.jpg", "quality": "原图" }],
          "gallery": [
            { "url": "https://media.example.invalid/mix-ext-v.mp4", "name": "扩展视频" },
            { "url": "https://media.example.invalid/mix-ext-i.jpg", "quality": "原图", "name": "扩展图" }
          ]
        }
        """))
        {
            ParserParseResult parsed = ParserResponseAdapter.Parse(doc.RootElement);
            ParserMediaItem rootV = parsed.MediaItems.Single(item => item.Url.EndsWith("mix-root-v.mp4", StringComparison.Ordinal));
            ParserMediaItem extV = parsed.MediaItems.Single(item => item.Url.EndsWith("mix-ext-v.mp4", StringComparison.Ordinal));
            Check(rootV.ThumbnailUrl == "https://media.example.invalid/mix-root-i.jpg", "共存时根集合视频取根集合图片");
            Check(extV.ThumbnailUrl == "https://media.example.invalid/mix-ext-i.jpg", "共存时非根 gallery 视频取同组 gallery 图片");
        }
        // 注：AssetParserSelfTest.csproj 仅引用 MediaTools.Services，不引用 WinUI；
        // AssetParserQueueCoordinator.BuildResultGroups / ParserResultGroup.ThumbnailUrl / AssetParserPage.xaml.cs:438-441 自动下载目标数=2 及卡片真实渲染，待末段合并候选联调执行（夹具见 evidence/field-1220/cover/integration-fixture.json）。
    }

    private static void ToolCatalog()
    {
        IReadOnlyList<MediaToolDefinition> tools = MediaDependencies.Catalog;
        Check(tools.Count == 6
            && new[] { "ffmpeg", "ffprobe", "orientation-model", "mpv", "onnx-runtime", "parse-video" }
                .All(id => tools.Any(tool => string.Equals(tool.Id, id, StringComparison.OrdinalIgnoreCase))),
            "工具卡清单包含独立视频工具、MPV、方向模型、推理库与 parse-video 解析器（共 6 项）");
        Check(tools.All(tool => !string.IsNullOrWhiteSpace(tool.Version) && Uri.IsWellFormedUriString(tool.DownloadUrl, UriKind.Absolute)
            && Uri.IsWellFormedUriString(tool.OfficialUrl, UriKind.Absolute) && tool.FileSha256.Length == 64), "每项工具均有版本、地址、官网和 SHA-256");
        Check(tools.Single(tool => tool.Id == "ffmpeg").ByteRangeLength > 0
            && tools.Single(tool => tool.Id == "ffprobe").ByteRangeLength > 0, "ffmpeg 与 ffprobe 使用独立文件范围");
        MediaToolDefinition pvTool = tools.Single(tool => tool.Id == "parse-video");
        Check(pvTool.VersionArguments == "--version" && pvTool.VersionPrefix == "parse-video "
            && pvTool.OfficialUrl == "https://github.com/wujunwei928/parse-video",
            "parse-video 清单配置完整（--version 校验、官方源码地址与版本前缀）");
    }

    private static void ParseVideoSourceAndAdapter()
    {
        Check(ParserSource.Default == "parse-video", "默认解析源为 parse-video");
        Check(ParserSource.Normalize("flyparse") == "flyparse" && ParserSource.Normalize("FLYPARSE") == "flyparse", "flyparse 规范化正确");
        Check(ParserSource.Normalize("parse-video") == "parse-video" && ParserSource.Normalize("") == "parse-video"
            && ParserSource.Normalize("unknown") == "parse-video", "未知值回退 parse-video");

        Check(ParserSource.IsWeChatChannelsUrl("https://channels.weixin.qq.com/web/pages/feed?oid=1&nid=2"), "识别 channels.weixin.qq.com 为微信视频号");
        Check(ParserSource.IsWeChatChannelsUrl("https://finder.video.qq.com/251/20302/stodownload"), "识别 finder.video.qq.com 为微信视频号");
        Check(ParserSource.IsWeChatChannelsUrl("https://mp.weixin.qq.com/s/abcdef"), "识别 mp.weixin.qq.com 为微信生态链接");
        Check(!ParserSource.IsWeChatChannelsUrl("https://v.douyin.com/e2BospmBhXc/"), "抖音链接不被误判为微信视频号");
        Check(!ParserSource.IsWeChatChannelsUrl("https://v.qq.com/x/cover/abc.html"), "腾讯视频 v.qq.com 不被误判为微信视频号");
        Check(!ParserSource.IsWeChatChannelsUrl("https://kg.qq.com/node/play?s=abc"), "全民K歌 kg.qq.com 不被误判为微信视频号");

        ParserParseResult videoRes = ParseVideoJsonAdapter.Parse("""
        {
          "author": { "uid": "u1", "name": "测试作者", "avatar": "https://img.example.invalid/a.jpg" },
          "title": "抖音无水印实测",
          "video_url": "https://vod.example.invalid/clip.mp4",
          "music_url": "https://audio.example.invalid/bgm.mp3",
          "cover_url": "https://img.example.invalid/cover.jpg",
          "images": []
        }
        """);
        Check(videoRes.Title == "抖音无水印实测" && videoRes.Text == "抖音无水印实测", "parse-video 视频结果保留标题与文案");
        Check(videoRes.MediaItems.Count == 2
            && videoRes.MediaItems.Any(i => i.Type == "视频" && i.Url == "https://vod.example.invalid/clip.mp4" && i.ThumbnailUrl == "https://img.example.invalid/cover.jpg")
            && videoRes.MediaItems.Any(i => i.Type == "音频" && i.Url == "https://audio.example.invalid/bgm.mp3"),
            "parse-video 视频与背景音频正确映射并挂接封面");
        Check(videoRes.AdditionalInfo.Contains("测试作者", StringComparison.Ordinal) && videoRes.AdditionalInfo.Contains("parse-video", StringComparison.Ordinal),
            "parse-video 附加信息记录作者与解析源");

        ParserParseResult galleryRes = ParseVideoJsonAdapter.Parse("""
        {
          "author": { "uid": "u2", "name": "图集作者" },
          "title": "小红书实况图集",
          "video_url": "",
          "music_url": "",
          "cover_url": "",
          "images": [
            { "url": "https://img.example.invalid/p1.jpg", "live_photo_url": "https://vod.example.invalid/live1.mov" },
            { "url": "https://img.example.invalid/p2.png", "live_photo_url": "" }
          ]
        }
        """);
        Check(galleryRes.MediaItems.Count(i => i.Type == "图片") == 2 && galleryRes.MediaItems.Count(i => i.Type == "视频") == 1,
            "parse-video 图集与 LivePhoto 视频同时映射");
    }

    private static async Task ParseVideoCliAndArchiveToolDownloadAsync(string root)
    {
        // 1) 选 parse-video 解微信视频号：直接明确提示不支持微信、换 flyparse（甚至在二进制未配置时也能立即提示）
        var noBinClient = new ParseVideoCliClient(() => null);
        string? wechatError = null;
        try { await noBinClient.ParseAsync("https://channels.weixin.qq.com/web/pages/feed?oid=1&nid=2"); }
        catch (ParserApiException ex) { wechatError = ex.Message; }
        Check(wechatError is not null && wechatError.Contains("不支持微信", StringComparison.Ordinal) && wechatError.Contains("flyparse", StringComparison.OrdinalIgnoreCase),
            "parse-video 解微信视频号时明确提示不支持微信并引导切换 flyparse：" + wechatError);

        // 2) 缺少 parse-video 二进制时抛出 ParserToolMissingException
        bool missingCaught = false;
        try { await noBinClient.ParseAsync("https://v.douyin.com/e2BospmBhXc/"); }
        catch (ParserToolMissingException ex) { missingCaught = ex.ToolId == "parse-video"; }
        Check(missingCaught, "缺少 parse-video 工具时抛出 ParserToolMissingException");

        // 3) executable + entryPath 压缩包独立下载与 SHA-256 校验（同工具下载一套链）
        byte[] fakeExe = Encoding.UTF8.GetBytes("mock-parse-video-binary-payload-v1");
        string fakeExeSha = Convert.ToHexString(SHA256.HashData(fakeExe));
        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                ZipArchiveEntry entry = zip.CreateEntry("parse-video.exe");
                using Stream es = entry.Open();
                es.Write(fakeExe, 0, fakeExe.Length);
            }
            zipBytes = ms.ToArray();
        }
        string zipSha = Convert.ToHexString(SHA256.HashData(zipBytes));
        using var zipHandler = new FixtureHandler((req, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) }));
        using var zipHttp = new HttpClient(zipHandler);
        var fakeTool = new MediaToolDefinition
        {
            Id = "parse-video",
            DisplayName = "parse-video（测试）",
            Kind = "executable",
            Version = "0.0.2-test",
            FileName = "parse-video.exe",
            DownloadUrl = "https://tools.test.invalid/parse-video.zip",
            PackageSha256 = zipSha,
            EntryPath = "parse-video.exe",
            FileSha256 = fakeExeSha,
            OfficialUrl = "https://github.com/wujunwei928/parse-video",
            LatestVersionUrl = "https://github.com/wujunwei928/parse-video/releases.atom",
            VersionArguments = "--version",
            VersionPrefix = "parse-video "
        };
        string extracted = await MediaDependencies.DownloadToolAsync(fakeTool, Path.Combine(root, "pv-tool-cache"), null, CancellationToken.None, zipHttp);
        Check(File.Exists(extracted) && File.ReadAllBytes(extracted).SequenceEqual(fakeExe),
            "parse-video 走工具下载链解压与 SHA-256 校验通过");

        // 4) AllowFlyparseProxy = false 时，下载失败绝不静默切到 parse.flyinglife.cn 代理
        bool hitFlyparseProxy = false;
        using var noProxyHandler = new FixtureHandler((req, _) =>
        {
            if (req.RequestUri!.Host.Contains("flyinglife", StringComparison.OrdinalIgnoreCase)) hitFlyparseProxy = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        });
        using var noProxyHttp = new HttpClient(noProxyHandler);
        using var noProxyMgr = new ParserDownloadManager(Path.Combine(root, "pv-dl-partials"), noProxyHttp);
        var failedTcs = new TaskCompletionSource<ParserDownloadUpdateEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        noProxyMgr.Changed += (_, u) => { if (u.Status == ParserDownloadStatus.Failed) failedTcs.TrySetResult(u); };
        noProxyMgr.Enqueue(new ParserDownloadRequest
        {
            EntryId = "pv-entry",
            ItemId = "pv-item",
            Url = "https://vod.example.invalid/403.mp4",
            Title = "直链拒绝",
            ItemName = "视频",
            Type = "视频",
            Format = "mp4",
            DownloadDirectory = Path.Combine(root, "pv-dl-out"),
            AllowFlyparseProxy = false
        });
        Task done = await Task.WhenAny(failedTcs.Task, Task.Delay(TimeSpan.FromSeconds(15)));
        Check(done == failedTcs.Task && !hitFlyparseProxy, "parse-video 下载失败时不静默回落 flyparse 代理");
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
        Check(MediaParserApiClient.DefaultHomePageUri == new Uri("https://parse.flyinglife.cn/")
            && client.HomePageUri == new Uri("https://parser.test.invalid/"),
            "解析客户端正确派生网站主页地址供登录弹框打开");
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

    private static async Task ApiFirstLoginAsync()
    {
        var auth = new MemoryAuthStore { Data = new ParserAuthData { Email = "fixture@example.invalid", Password = "fixture-password-only" } };
        int loginCount = 0;
        using var handler = new FixtureHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("login.php", StringComparison.Ordinal))
            {
                loginCount++;
                return Task.FromResult(JsonResponse("""{"code":0,"data":{"session_id":"first-login-session"}}"""));
            }
            request.Headers.TryGetValues("X-Session-Id", out IEnumerable<string>? session);
            Check(session?.Single() == "first-login-session", "首次登录后解析使用保存的新会话");
            return Task.FromResult(JsonResponse("""{"code":200,"data":{"title":"首登后解析","images":[]}}"""));
        });
        using var http = new HttpClient(handler);
        using var client = new MediaParserApiClient(auth, http, new Uri("https://parser.test.invalid/api/"));
        await client.AuthenticateAsync();
        Check(auth.Data.SessionId == "first-login-session", "显式登录后保存本地会话");
        ParserParseResult result = await client.ParseAsync("https://source.example.invalid/after-login");
        Check(loginCount == 1 && result.Title == "首登后解析", "首次登录后自动解析且不重复登录");
    }

    private static async Task ApiVideoFailureFallbackAndMergeAsync()
    {
        int primaryCalls = 0;
        int imageFallbackCalls = 0;
        var auth = new MemoryAuthStore { Data = new ParserAuthData { Email = "test@example.invalid", Password = "fixture-only", SessionId = "cached-session" } };
        using var handler = new FixtureHandler(async (request, token) =>
        {
            string body = await request.Content!.ReadAsStringAsync(token);
            using JsonDocument doc = JsonDocument.Parse(body);
            string url = doc.RootElement.GetProperty("url").GetString()!;
            bool isImageMode = doc.RootElement.TryGetProperty("mode", out JsonElement modeEl) && modeEl.GetString() == "image";
            if (url.EndsWith("/fail-video", StringComparison.Ordinal))
            {
                if (!isImageMode)
                {
                    primaryCalls++;
                    return JsonResponse("""{"code":500,"message":"视频解析失败"}""");
                }
                imageFallbackCalls++;
                return JsonResponse("""{"code":200,"data":{"title":"降级图集","images":[{"url":"https://media.example.invalid/img1.jpg"}]}}""");
            }
            if (url.EndsWith("/images-only", StringComparison.Ordinal))
                return JsonResponse("""{"code":200,"data":{"title":"纯图结果","images":[{"url":"https://media.example.invalid/only.png"}]}}""");
            return JsonResponse("""{"code":200,"data":{"title":"混合结果","videos":[{"url":"https://media.example.invalid/v.mp4","quality":"1080p"}],"images":[{"url":"https://media.example.invalid/i.jpg"}]}}""");
        });
        using var http = new HttpClient(handler);
        using var client = new MediaParserApiClient(auth, http, new Uri("https://parser.test.invalid/api/"));

        ParserParseResult fallbackResult = await client.ParseAsync("https://source.example.invalid/fail-video");
        Check(primaryCalls == 1 && imageFallbackCalls == 1 && fallbackResult.UsedImageFallback && fallbackResult.MediaItems.Count == 1
            && fallbackResult.MediaItems[0].Type == "图片", "视频接口失败时自动改调图片接口并返回图片结果");

        ParserParseResult imagesOnly = await client.ParseAsync("https://source.example.invalid/images-only");
        Check(imagesOnly.UsedImageFallback && imagesOnly.MediaItems.Count == 1 && imagesOnly.MediaItems[0].Type == "图片",
            "仅返回图片时标记已改用图片结果");

        ParserParseResult merged = await client.ParseAsync("https://source.example.invalid/mixed");
        Check(!merged.UsedImageFallback && merged.MediaItems.Count(item => item.Type == "视频") == 1
            && merged.MediaItems.Count(item => item.Type == "图片") == 1, "视频与图片结果合并保留在同一列表");
    }

    private static async Task ApiParseTimeoutAndCancelAsync()
    {
        var auth = new MemoryAuthStore { Data = new ParserAuthData { Email = "test@example.invalid", Password = "fixture-only", SessionId = "cached-session" } };
        using var handler = new FixtureHandler(async (request, token) =>
        {
            string body = await request.Content!.ReadAsStringAsync(token);
            using JsonDocument payload = JsonDocument.Parse(body);
            string url = payload.RootElement.GetProperty("url").GetString()!;
            if (url.EndsWith("/slow", StringComparison.Ordinal) || url.EndsWith("/cancel", StringComparison.Ordinal))
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return JsonResponse("""{"code":200,"data":{"title":"超时后可重试","images":[]}}""");
        });
        using var http = new HttpClient(handler);
        using var client = new MediaParserApiClient(auth, http, new Uri("https://parser.test.invalid/api/"),
            parseTimeout: TimeSpan.FromMilliseconds(120));
        using var defaultClient = new MediaParserApiClient(auth, http, new Uri("https://parser.test.invalid/api/"));
        Check(defaultClient.ParseTimeout <= TimeSpan.FromSeconds(10), "解析默认超时上限不超过十秒");
        var timer = Stopwatch.StartNew();
        bool timedOut = false;
        try { await client.ParseAsync("https://source.example.invalid/slow"); }
        catch (ParserApiException error)
        { timedOut = error.Message.Contains("超时", StringComparison.Ordinal) && error.Message.Contains("上限", StringComparison.Ordinal); }
        Check(timedOut && timer.Elapsed < TimeSpan.FromSeconds(3), "解析拿结果阶段按短总上限判定超时并释放任务");
        ParserParseResult afterTimeout = await client.ParseAsync("https://source.example.invalid/ok");
        Check(afterTimeout.Title == "超时后可重试", "解析超时后同一客户端无需重启即可换链接重试");

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
        timer.Restart();
        bool cancelled = false;
        try { await client.ParseAsync("https://source.example.invalid/cancel", cancellation.Token); }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled && timer.Elapsed < TimeSpan.FromSeconds(3), "停止令牌立即取消解析请求");
        ParserParseResult afterCancel = await client.ParseAsync("https://source.example.invalid/ok");
        Check(afterCancel.Title == "超时后可重试", "停止解析后立即释放解析 gate 可换新链接");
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

    private static void AuthFallbackAndLegacyPriority(string root)
    {
        // 1) 目录不存在自建
        string freshDir = Path.Combine(root, "auth-fresh", "nested");
        var freshStore = new DpapiParserAuthStore(freshDir);
        freshStore.SaveCredentials("fresh@example.invalid", "pw-123456");
        Check(File.Exists(Path.Combine(freshDir, "auth.dpapi")), "账号目录不存在时自动创建并落盘");
        Check(freshStore.Load().Email == "fresh@example.invalid", "新建目录账号往返读取一致");

        // 2) 主位置不可写自动 fallback 到备用目录
        string blocker = Path.Combine(root, "auth-primary-blocker");
        File.WriteAllText(blocker, "模拟主目录不可写");
        string fallbackDir = Path.Combine(root, "auth-fallback");
        var fbStore = new DpapiParserAuthStore(blocker, fallbackDir);
        fbStore.SaveCredentials("fb@example.invalid", "pw-fallback");
        Check(fbStore.FallbackUsed, "主账号目录不可写时标记已切换备用目录");
        Check(!string.IsNullOrWhiteSpace(fbStore.FallbackNotice) && fbStore.FallbackNotice!.Contains(Path.GetFullPath(fallbackDir), StringComparison.OrdinalIgnoreCase),
            "账号 fallback 提示包含实际备用路径");
        Check(fbStore.ActivePath.StartsWith(Path.GetFullPath(fallbackDir), StringComparison.OrdinalIgnoreCase), "账号落盘到备用目录");
        Check(new DpapiParserAuthStore(blocker, fallbackDir).Load().Email == "fb@example.invalid", "重启后 Load 识别 fallback 账号");

        // 3) 旧位置优先于备用目录
        string legacyDir = Path.Combine(root, "auth-legacy-prio");
        string secondaryDir = Path.Combine(root, "auth-secondary-prio");
        new DpapiParserAuthStore(legacyDir).SaveCredentials("legacy@example.invalid", "pw-legacy");
        new DpapiParserAuthStore(secondaryDir).SaveCredentials("secondary@example.invalid", "pw-secondary");
        var prioStore = new DpapiParserAuthStore(legacyDir, secondaryDir);
        Check(prioStore.Load().Email == "legacy@example.invalid", "Load 优先读取旧位置账号");

        // 4) 全失败返回中文人话带实际路径，不含英文 Access denied 原文
        string blocker2 = Path.Combine(root, "auth-second-blocker");
        File.WriteAllText(blocker2, "模拟备用目录也不可写");
        var deadStore = new DpapiParserAuthStore(blocker, blocker2);
        string? errMsg = null;
        try { deadStore.SaveCredentials("x@example.invalid", "pw"); }
        catch (IOException ex) { errMsg = ex.Message; }
        Check(errMsg is not null && errMsg.Contains(Path.GetFullPath(blocker), StringComparison.OrdinalIgnoreCase)
            && errMsg.Contains(Path.GetFullPath(blocker2), StringComparison.OrdinalIgnoreCase)
            && !errMsg.Contains("Access to the path", StringComparison.OrdinalIgnoreCase),
            "账号全路径失败抛出中文人话并含所有实际路径");
    }

    private static void StorageErrorAndAppPathsTest(string root)
    {
        // AggregateException 包裹 UnauthorizedAccessException 必须识别为权限问题，绝不误报磁盘空间/文件占用
        var wrapped = new IOException(
            "outer",
            new AggregateException(
                new UnauthorizedAccessException("Access to the path 'C:\\fake\\Roaming' is denied."),
                new UnauthorizedAccessException("Access to the path 'C:\\fake\\Local' is denied.")));
        string formatted = global::MediaTools.Core.AppPaths.FormatStorageError("写入本机解析数据", @"C:\fake\Roaming\history.json", wrapped);
        Check(formatted.Contains("没有写入或访问权限", StringComparison.Ordinal)
            && formatted.Contains(@"C:\fake\Roaming\history.json", StringComparison.Ordinal)
            && !formatted.Contains("磁盘空间", StringComparison.Ordinal)
            && !formatted.Contains("文件占用", StringComparison.Ordinal)
            && !formatted.Contains("Access to the path", StringComparison.OrdinalIgnoreCase),
            "IOException 包裹 UnauthorizedAccessException 准确翻译为权限问题并带路径");

        // ProbeDirectoryWritable 干净不存在目录自动创建并探活通过；阻塞文件返回 false
        string probeDir = Path.Combine(root, "probe-clean", "sub");
        Check(global::MediaTools.Core.AppPaths.ProbeDirectoryWritable(probeDir, out Exception? probeErr) && probeErr is null,
            "探活自动创建干净目录并确认可写");
        string probeBlocker = Path.Combine(root, "probe-blocker-file");
        File.WriteAllText(probeBlocker, "x");
        Check(!global::MediaTools.Core.AppPaths.ProbeDirectoryWritable(probeBlocker, out Exception? blockErr) && blockErr is not null,
            "探活对不可写路径返回 false 并带异常");
    }

    private static void OrientationLegacyCacheReuseTest(string root)
    {
        byte[] fakeModel = Encoding.UTF8.GetBytes("fake-onnx-model-bytes-for-reuse-test");
        string fakeHash = Convert.ToHexString(SHA256.HashData(fakeModel));
        var modelTool = new MediaToolDefinition
        {
            Id = "orientation-model",
            DisplayName = "方向识别模型",
            Kind = "model",
            Version = "v2",
            FileName = "orientation-v2.onnx",
            AlternateFileNames = new[] { "orientation.onnx" },
            DownloadUrl = "https://invalid.example/should-not-download",
            PackageSha256 = fakeHash,
            FileSha256 = fakeHash,
            OfficialUrl = "https://invalid.example/",
            LatestVersionUrl = "https://invalid.example/latest"
        };

        // 1) 旧落点 Dependencies\orientation-v2.onnx 存在 → FindExistingInCache 直接命中
        string legacyCache = Path.Combine(root, "deps-legacy");
        Directory.CreateDirectory(legacyCache);
        string legacyFile = Path.Combine(legacyCache, "orientation-v2.onnx");
        File.WriteAllBytes(legacyFile, fakeModel);
        string? hitLegacy = MediaDependencies.FindExistingInCache(modelTool, legacyCache);
        Check(string.Equals(hitLegacy, legacyFile, StringComparison.OrdinalIgnoreCase), "旧落点 orientation-v2.onnx 直接命中");

        // 2) DownloadToolAsync 命中旧落点且哈希匹配 → 直接返回旧落点，不建 orientation-model\v2 目录、不发 HTTP 请求
        string? downloaded = MediaDependencies.DownloadToolAsync(modelTool, legacyCache, null, CancellationToken.None).GetAwaiter().GetResult();
        Check(string.Equals(downloaded, legacyFile, StringComparison.OrdinalIgnoreCase), "DownloadToolAsync 复用旧落点不重下");
        Check(!Directory.Exists(Path.Combine(legacyCache, "orientation-model", "v2")),
            "复用旧落点时不创建 orientation-model\\v2 子目录");

        // 3) 清单路径 Dependencies\orientation-model\v2\orientation-v2.onnx 也能命中
        string manifestCache = Path.Combine(root, "deps-manifest");
        string manifestDir = Path.Combine(manifestCache, "orientation-model", "v2");
        Directory.CreateDirectory(manifestDir);
        string manifestFile = Path.Combine(manifestDir, "orientation-v2.onnx");
        File.WriteAllBytes(manifestFile, fakeModel);
        string? hitManifest = MediaDependencies.FindExistingInCache(modelTool, manifestCache);
        Check(string.Equals(hitManifest, manifestFile, StringComparison.OrdinalIgnoreCase), "清单路径 orientation-model\\v2 也能命中");
    }

    private static async Task LocalHistoryAllFailedMessageAsync(string root)
    {
        string blocker1 = Path.Combine(root, "hist-blocker-1");
        string blocker2 = Path.Combine(root, "hist-blocker-2");
        File.WriteAllText(blocker1, "blocker1");
        File.WriteAllText(blocker2, "blocker2");
        var store = new ParserLocalStore(blocker1, blocker2);
        string? message = null;
        try { await store.SaveAsync(new ParserLocalData()); }
        catch (IOException ex) { message = store.FormatFailureMessage(ex); }
        Check(message is not null
            && message.Contains(Path.GetFullPath(blocker1), StringComparison.OrdinalIgnoreCase)
            && message.Contains(Path.GetFullPath(blocker2), StringComparison.OrdinalIgnoreCase)
            && !message.Contains("请检查磁盘空间或文件占用", StringComparison.Ordinal)
            && !message.Contains("Access to the path", StringComparison.OrdinalIgnoreCase),
            "解析历史双路径全失败报真实中文原因与实际路径，不甩磁盘空间/文件占用");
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

    private static async Task AutoDownloadOptionsAndThumbnailCacheAsync(string root)
    {
        // 1) 自动模式四项多选持久化 + 旧配置兼容默认值
        string optionsDir = Path.Combine(root, "auto-options");
        var store = new ParserLocalStore(optionsDir);
        Directory.CreateDirectory(optionsDir);
        File.WriteAllText(Path.Combine(optionsDir, "history.json"),
            """{"Options":{"DownloadDirectory":"D:\\dl","DownloadMode":"automatic","OpenFolderAfterDownload":false},"History":[]}""");
        ParserLocalData legacyLoaded = await store.LoadAsync();
        Check(legacyLoaded.Options.AutoDownloadAudio && legacyLoaded.Options.AutoDownloadVideo
            && legacyLoaded.Options.AutoDownloadImage && !legacyLoaded.Options.AutoDownloadText,
            "旧配置缺少自动多选字段时默认勾选音/视/图、不默认下文案");

        legacyLoaded.Options.AutoDownloadAudio = false;
        legacyLoaded.Options.AutoDownloadVideo = true;
        legacyLoaded.Options.AutoDownloadImage = false;
        legacyLoaded.Options.AutoDownloadText = true;
        legacyLoaded.History.Add(new ParserHistoryEntry
        {
            OriginalLink = "https://example.invalid/p1",
            Title = "缩略图元数据持久化",
            ThumbnailUrl = "https://media.example.invalid/thumb-land.png",
            ThumbnailCacheFile = "abc123.png",
            ThumbnailPixelWidth = 1920,
            ThumbnailPixelHeight = 1080
        });
        await store.SaveAsync(legacyLoaded);
        ParserLocalData reloaded = await store.LoadAsync();
        Check(!reloaded.Options.AutoDownloadAudio && reloaded.Options.AutoDownloadVideo
            && !reloaded.Options.AutoDownloadImage && reloaded.Options.AutoDownloadText,
            "自动模式音频/视频/图片/文案四项勾选持久化并准确恢复");
        Check(reloaded.Options.FormatAutoTargetsSummary() == "视频 · 文案",
            "自动下载目标摘要准确：" + reloaded.Options.FormatAutoTargetsSummary());
        Check(reloaded.History.Single().ThumbnailCacheFile == "abc123.png"
            && reloaded.History.Single().ThumbnailPixelWidth == 1920
            && reloaded.History.Single().ThumbnailPixelHeight == 1080,
            "历史条目缩略图缓存文件名与原始尺寸持久化");

        // 2) 横竖方无图统一卡高适配排版分流计算
        ParserHistoryLayoutMetrics land = ParserHistoryThumbnailLayout.Compute(1920, 1080, hasThumbnail: true);
        ParserHistoryLayoutMetrics port = ParserHistoryThumbnailLayout.Compute(1080, 1920, hasThumbnail: true);
        ParserHistoryLayoutMetrics sq = ParserHistoryThumbnailLayout.Compute(1080, 1080, hasThumbnail: true);
        ParserHistoryLayoutMetrics none = ParserHistoryThumbnailLayout.Compute(0, 0, hasThumbnail: false);
        Check(land.Orientation == ParserHistoryOrientation.Landscape && land.InlineThumbWidth == 120d && land.InlineThumbHeight == 96d && land.InlineTitleMaxLines == 2 && land.OrientationLabel == "横版",
            "横版历史缩略图采用 120x96 固定区不裁主体且标题两行截断");
        Check(port.Orientation == ParserHistoryOrientation.Portrait && port.InlineThumbWidth == 64d && port.InlineThumbHeight == 96d && port.InlineTitleMaxLines == 2 && port.OrientationLabel == "竖版",
            "竖版历史缩略图采用 64x96 立式区与统一卡高适配，不一刀切压扁");
        Check(sq.Orientation == ParserHistoryOrientation.Square && sq.InlineThumbWidth == 96d && sq.InlineThumbHeight == 96d && sq.InlineTitleMaxLines == 2 && sq.OrientationLabel == "方版",
            "方版历史缩略图采用 96x96 固定区");
        Check(none.Orientation == ParserHistoryOrientation.None && none.InlineThumbWidth == 48d && none.InlineThumbHeight == 48d && none.InlineTitleMaxLines == 2 && none.OrientationLabel == string.Empty,
            "无图历史条目采用紧凑 48x48 图标占位不留大片空白");

        // 3) 真实磁盘缩略图缓存：尺寸解析 + 去重复用 + 占用统计 + 一键清理
        byte[] landPng = BuildMinimalPngHeader(1920, 1080);
        byte[] portPng = BuildMinimalPngHeader(1080, 1920);
        Check(ParserThumbnailCache.TryReadImageDimensions(landPng, out int lw, out int lh, out string lext) && lw == 1920 && lh == 1080 && lext == ".png",
            "PNG 头部宽高解析准确（1920x1080）");
        Check(ParserThumbnailCache.TryReadImageDimensions(portPng, out int pw, out int ph, out string pext) && pw == 1080 && ph == 1920 && pext == ".png",
            "PNG 头部宽高解析准确（1080x1920）");

        int httpHits = 0;
        using var thumbHandler = new FixtureHandler((req, _) =>
        {
            Interlocked.Increment(ref httpHits);
            byte[] body = req.RequestUri!.AbsolutePath.Contains("port", StringComparison.Ordinal) ? portPng : landPng;
            var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
            res.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return Task.FromResult(res);
        });
        using var thumbHttp = new HttpClient(thumbHandler);
        string cacheDir = Path.Combine(root, "thumb-cache");
        using var cache = new ParserThumbnailCache(cacheDir, thumbHttp);
        Check(cache.GetUsage().FileCount == 0 && cache.GetUsage().TotalBytes == 0, "空缓存目录占用为 0 B");

        ParserCachedThumbnailInfo? cachedLand = await cache.EnsureCachedAsync("https://cdn.example.invalid/cover-land.png");
        ParserCachedThumbnailInfo? cachedLandAgain = await cache.EnsureCachedAsync("https://cdn.example.invalid/cover-land.png");
        ParserCachedThumbnailInfo? cachedPort = await cache.EnsureCachedAsync("https://cdn.example.invalid/cover-port.png");
        Check(cachedLand is not null && cachedLandAgain is not null && cachedPort is not null, "横竖两张缩略图均成功写入磁盘缓存");
        Check(httpHits == 2, "同 URL 缩略图直接复用本地缓存，不重复联网：" + httpHits);
        Check(cachedLand!.Value.PixelWidth == 1920 && cachedLand.Value.PixelHeight == 1080
            && cachedPort!.Value.PixelWidth == 1080 && cachedPort.Value.PixelHeight == 1920,
            "缓存落盘同时得出准确横竖像素尺寸");

        ParserThumbnailCacheUsage usage = cache.GetUsage();
        Check(usage.FileCount == 2 && usage.TotalBytes == landPng.Length + portPng.Length,
            $"缩略图缓存统计准确：{usage.FileCount} 张，{usage.TotalBytes} B");
        Check(ParserThumbnailCache.FormatBytes(0) == "0 B"
            && ParserThumbnailCache.FormatBytes(2048) == "2 KB"
            && ParserThumbnailCache.FormatBytes(1572864) == "1.5 MB",
            "缓存大小格式化准确");

        bool clearedEventFired = false;
        EventHandler onCleared = (_, _) => clearedEventFired = true;
        ParserThumbnailCache.CacheCleared += onCleared;
        try
        {
            ParserThumbnailCacheClearResult cleared = cache.Clear();
            Check(cleared.DeletedFiles == 2 && cleared.FailedFiles == 0 && cleared.FreedBytes == usage.TotalBytes,
                "一键清理彻底删除全部缓存文件并统计释放字节");
            Check(clearedEventFired, "一键清理触发 CacheCleared 通知供解析页刷新");
            Check(cache.GetUsage().FileCount == 0 && cache.GetUsage().TotalBytes == 0, "清理后缓存占用归零");
        }
        finally
        {
            ParserThumbnailCache.CacheCleared -= onCleared;
        }
    }

    private static byte[] BuildMinimalPngHeader(int width, int height)
    {
        var bytes = new byte[33];
        byte[] sig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        Buffer.BlockCopy(sig, 0, bytes, 0, sig.Length);
        bytes[11] = 13;
        bytes[12] = (byte)'I'; bytes[13] = (byte)'H'; bytes[14] = (byte)'D'; bytes[15] = (byte)'R';
        bytes[16] = (byte)((width >> 24) & 0xFF);
        bytes[17] = (byte)((width >> 16) & 0xFF);
        bytes[18] = (byte)((width >> 8) & 0xFF);
        bytes[19] = (byte)(width & 0xFF);
        bytes[20] = (byte)((height >> 24) & 0xFF);
        bytes[21] = (byte)((height >> 16) & 0xFF);
        bytes[22] = (byte)((height >> 8) & 0xFF);
        bytes[23] = (byte)(height & 0xFF);
        bytes[24] = 8; bytes[25] = 2;
        return bytes;
    }

    private static async Task LocalHistoryFallbackAsync(string root)
    {
        string blocker = Path.Combine(root, "history-primary-is-a-file");
        File.WriteAllText(blocker, "阻止在此位置创建目录");
        string fallback = Path.Combine(root, "history-local-fallback");
        var store = new ParserLocalStore(blocker, fallback);
        var data = new ParserLocalData
        {
            History = new List<ParserHistoryEntry> { new() { Title = "备用路径历史", Status = "解析完成" } }
        };
        await store.SaveAsync(data);
        Check(store.FallbackError is IOException, "历史备用路径记录了主目录异常");
        Check(store.HistoryPath.StartsWith(Path.GetFullPath(fallback), StringComparison.OrdinalIgnoreCase), "主目录不可用时写入本机备用路径");
        ParserLocalData loaded = await store.LoadAsync();
        Check(loaded.History.Single().Title == "备用路径历史", "重启读取备用路径中的历史记录");

        string readOnlyDirectory = Path.Combine(root, "readonly-history");
        Directory.CreateDirectory(readOnlyDirectory);
        string historyFile = Path.Combine(readOnlyDirectory, "history.json");
        File.WriteAllText(historyFile, "{}");
        File.SetAttributes(historyFile, FileAttributes.ReadOnly);
        var readOnlyStore = new ParserLocalStore(readOnlyDirectory);
        await readOnlyStore.SaveAsync(data);
        Check((File.GetAttributes(historyFile) & FileAttributes.ReadOnly) == 0, "清除应用历史文件的只读标记后继续原子保存");
        Check((await readOnlyStore.LoadAsync()).History.Single().Title == "备用路径历史", "只读历史文件更新后可以重载");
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

    private static async Task IndependentToolDownloadAsync(string root)
    {
        byte[] payload = Enumerable.Range(0, 120000).Select(value => (byte)(value % 239)).ToArray();
        byte[] compressed;
        using (var encoded = new MemoryStream())
        {
            using (var deflater = new DeflateStream(encoded, CompressionLevel.Optimal, true))
                await deflater.WriteAsync(payload);
            compressed = encoded.ToArray();
        }
        const long offset = 32;
        const long archiveLength = 500000;
        int headRequests = 0;
        int rangeRequests = 0;
        using var handler = new FixtureHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Head)
            {
                headRequests++;
                var head = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Array.Empty<byte>()), RequestMessage = request };
                head.Content.Headers.ContentLength = archiveLength;
                return Task.FromResult(head);
            }
            RangeHeaderValue? range = request.Headers.Range;
            Check(range?.Ranges.Single().From == offset && range.Ranges.Single().To == offset + compressed.Length - 1,
                "单工具下载只请求清单指定的文件范围");
            rangeRequests++;
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(compressed),
                RequestMessage = request
            };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + compressed.Length - 1, archiveLength);
            return Task.FromResult(response);
        });
        using var http = new HttpClient(handler);
        var tool = new MediaToolDefinition
        {
            Id = "selected-only",
            DisplayName = "单项测试工具",
            Kind = "range-entry",
            Version = "1.0",
            FileName = "selected.exe",
            DownloadUrl = "https://tools.test.invalid/package.zip",
            ByteRangeOffset = offset,
            ByteRangeLength = compressed.Length,
            CompressionMethod = 8,
            FileSha256 = Convert.ToHexString(SHA256.HashData(payload)),
            OfficialUrl = "https://tools.test.invalid/",
            LatestVersionUrl = "https://tools.test.invalid/latest"
        };
        string path = await MediaDependencies.DownloadToolAsync(tool, Path.Combine(root, "single-tool-cache"), null,
            CancellationToken.None, http);
        Check(File.ReadAllBytes(path).SequenceEqual(payload), "单项工具解压后的 SHA-256 对应清单文件");
        Check(headRequests == 1 && rangeRequests == 1, "单项下载不请求同包中的其它工具");
    }

    private static async Task RealSingleToolDownloadAsync(string root, string id)
    {
        if (id is not ("ffmpeg" or "ffprobe")) throw new ArgumentException("真实范围下载仅接受 ffmpeg 或 ffprobe。", nameof(id));
        string cache = Path.Combine(root, "real-single-tool-download");
        try
        {
            string path = await MediaDependencies.DownloadToolAsync(id, cache, null, CancellationToken.None);
            string version = await Task.Run(() => MediaDependencies.ValidateTool(id, path));
            string sibling = id == "ffmpeg" ? "ffprobe.exe" : "ffmpeg.exe";
            Check(File.Exists(path) && !File.Exists(Path.Combine(Path.GetDirectoryName(path)!, sibling)), "真实下载只落下所选单项工具");
            Console.WriteLine($"PASS real single-tool download: {id} · {version} · {new FileInfo(path).Length} bytes");
        }
        finally
        {
            if (Directory.Exists(cache)) Directory.Delete(cache, true);
        }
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

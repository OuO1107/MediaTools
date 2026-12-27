#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.AssetParser;

public sealed class ParserToolMissingException : ParserApiException
{
    public string ToolId { get; }

    public ParserToolMissingException(string toolId, string message) : base(message)
    {
        ToolId = toolId;
    }
}

/// <summary>调用内置/独立可更新的 wujunwei928/parse-video 可执行文件执行本地媒体解析。</summary>
public sealed class ParseVideoCliClient
{
    private static readonly TimeSpan DefaultParseTimeout = TimeSpan.FromSeconds(35);
    private readonly Func<string?> _resolveExecutable;
    private readonly TimeSpan _parseTimeout;

    public ParseVideoCliClient(Func<string?>? resolveExecutable = null, TimeSpan? parseTimeout = null)
    {
        _resolveExecutable = resolveExecutable ?? (() => MediaDependencies.FindTool("parse-video"));
        _parseTimeout = parseTimeout ?? DefaultParseTimeout;
        if (_parseTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(parseTimeout));
    }

    public async Task<ParserParseResult> ParseAsync(string url, CancellationToken cancellationToken = default)
    {
        string normalized = (url ?? string.Empty).Trim();
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out Uri? sourceUri)
            || (sourceUri.Scheme != Uri.UriSchemeHttp && sourceUri.Scheme != Uri.UriSchemeHttps))
            throw new ParserApiException("请输入以 http:// 或 https:// 开头的有效链接。");

        if (ParserSource.IsWeChatChannelsUrl(normalized))
            throw new ParserApiException(ParserSource.WeChatUnsupportedMessage);

        string? executable = _resolveExecutable();
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
            throw new ParserToolMissingException("parse-video",
                "未找到 parse-video 解析工具。请前往「设置 → 外部工具」下载或指定 parse-video.exe，或切换解析源为 flyparse。");

        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("parse");
        start.ArgumentList.Add("--format");
        start.ArgumentList.Add("json");
        start.ArgumentList.Add(normalized);

        using Process process = Process.Start(start)
            ?? throw new ParserApiException("无法启动 parse-video 解析进程。");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_parseTimeout);

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();

        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            if (cancellationToken.IsCancellationRequested) throw;
            throw new ParserApiException($"parse-video 解析超时（上限 {_parseTimeout.TotalSeconds:0.#} 秒），请稍后重试或更换链接。");
        }

        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);

        if (process.ExitCode != 0)
            throw new ParserApiException(FormatCliError(stderr, stdout, process.ExitCode));

        string jsonPayload = ExtractJsonObject(stdout);
        if (string.IsNullOrWhiteSpace(jsonPayload))
            throw new ParserApiException(FormatCliError(stderr, stdout, process.ExitCode));

        return ParseVideoJsonAdapter.Parse(jsonPayload);
    }

    private static string ExtractJsonObject(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return string.Empty;
        string trimmed = stdout.Trim();
        int firstBrace = trimmed.IndexOf('{');
        int lastBrace = trimmed.LastIndexOf('}');
        if (firstBrace >= 0 && lastBrace > firstBrace)
            return trimmed[firstBrace..(lastBrace + 1)];
        return trimmed;
    }

    private static string FormatCliError(string stderr, string stdout, int exitCode)
    {
        string combined = string.Join("\n", new[] { stderr, stdout }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (combined.Contains("does not match a supported platform", StringComparison.OrdinalIgnoreCase))
            return "parse-video 暂不支持该平台链接，可尝试切换解析源为 flyparse。";
        if (combined.Contains("PARSE_VIDEO_DOUYIN_COOKIE", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("cookie", StringComparison.OrdinalIgnoreCase))
            return "该链接需要平台登录态校验，parse-video 匿名解析受限，可换用 App 分享短链或切换解析源为 flyparse。";
        if (combined.Contains("context deadline exceeded", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("timeout", StringComparison.OrdinalIgnoreCase))
            return "parse-video 请求目标平台超时，请稍后重试。";

        string firstLine = combined
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(line => !line.StartsWith("Usage:", StringComparison.OrdinalIgnoreCase)
                && !line.StartsWith("Flags:", StringComparison.OrdinalIgnoreCase)
                && !line.StartsWith("Global Flags:", StringComparison.OrdinalIgnoreCase)
                && !line.StartsWith("-", StringComparison.Ordinal))
            ?? string.Empty;

        if (firstLine.StartsWith("Error:", StringComparison.OrdinalIgnoreCase))
            firstLine = firstLine["Error:".Length..].Trim();
        if (firstLine.StartsWith("解析失败:", StringComparison.Ordinal) || firstLine.StartsWith("解析失败：", StringComparison.Ordinal))
            return firstLine;

        return string.IsNullOrWhiteSpace(firstLine)
            ? $"parse-video 解析失败（退出码 {exitCode}）。"
            : "parse-video 解析失败：" + (firstLine.Length > 180 ? firstLine[..180] : firstLine);
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}

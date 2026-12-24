#nullable enable
using System;
using System.IO;
using System.Text;
using System.Threading;
using MediaTools.Core;
using MediaTools.Core.Logging;
using MediaTools.WinUI.Settings;

namespace MediaTools.WinUI.Mcp;

/// <summary>无界面 --mcp 模式宿主：绑定标准输入/输出（UTF-8 无 BOM），共用本机配置家，不启动任何 UI。</summary>
internal static class McpServerHost
{
    public static bool IsMcpArgumentPresent(string[]? args)
    {
        if (args is null || args.Length == 0) return false;
        foreach (string arg in args)
        {
            if (string.Equals(arg, "--mcp", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static int RunStdio(string[] args)
    {
        string configDir = ResolveConfigDirectory(args);
        try
        {
            Directory.CreateDirectory(configDir);
        }
        catch { /* 配置目录创建失败由后续配置加载如实汇报 */ }

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            using var stdinStream = Console.OpenStandardInput();
            using var stdoutStream = Console.OpenStandardOutput();
            using var reader = new StreamReader(stdinStream, utf8NoBom, detectEncodingFromByteOrderMarks: true, bufferSize: 8192, leaveOpen: true);
            using var writer = new StreamWriter(stdoutStream, utf8NoBom, bufferSize: 8192, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };

            var executor = new McpToolExecutor(configDir);
            var session = new McpServerSession(configDir, executor.ExecuteAsync);
            session.RunAsync(reader, writer, cts.Token).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex)
        {
            AppLog.Error("MCP", "MCP stdio 宿主运行失败：" + ex.Message, ex);
            try { Console.Error.WriteLine("MediaTools MCP error: " + ex.Message); }
            catch { }
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            AppLog.Flush();
        }
    }

    internal static string ResolveConfigDirectory(string[]? args)
    {
        if (args is not null)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--config-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length
                    && !string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    return Path.GetFullPath(args[i + 1]);
                }
                if (args[i].StartsWith("--config-dir=", StringComparison.OrdinalIgnoreCase))
                {
                    string val = args[i]["--config-dir=".Length..].Trim('"');
                    if (!string.IsNullOrWhiteSpace(val)) return Path.GetFullPath(val);
                }
            }
        }

        if (AppPaths.IsTestIsolationEnabled)
            return Path.Combine(AppPaths.TestRoot, "Local", "MediaTools.WinUI");

        string preferred = AppPaths.AppFolder;
        if (AppPaths.ProbeDirectoryWritable(preferred, out _))
            return preferred;

        foreach (string root in AppPaths.GetDataFolderCandidates())
        {
            if (AppPaths.ProbeDirectoryWritable(root, out _))
                return root;
        }
        return preferred;
    }
}

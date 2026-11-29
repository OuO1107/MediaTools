#nullable enable

using System;
using System.IO;
using System.Threading.Tasks;
using MediaTools.WinUI;

internal static class StartupProbeSmoke
{
    private static int Main(string[] args)
    {
        StartupTrace.Install();
        if (args.Length == 1 && args[0] == "fatal")
            throw new InvalidOperationException("SMOKE_FATAL");

        int calls = 0;
        int value = StartupTrace.Create("smoke.value", () => { calls++; return 37; });
        StartupTrace.Run("smoke.action", () => calls++);
        if (calls != 2 || value != 37) throw new InvalidOperationException("工厂执行次数或返回值改变。");

        var expected = new InvalidOperationException("SMOKE_OUTER", new IOException("SMOKE_INNER"));
        try
        {
            StartupTrace.Create<int>("smoke.throw", () => throw expected);
            throw new InvalidOperationException("探针吞掉了异常。");
        }
        catch (Exception actual) when (ReferenceEquals(actual, expected))
        {
            StartupTrace.Mark("smoke.same-exception");
        }

        Parallel.For(0, 24, index => StartupTrace.Mark("smoke.parallel." + index));
        StartupTrace.Mark("smoke.complete");
        Console.WriteLine("PASS_LOGGER_ONLY：返回值、原异常重抛、并发标记均不改变受测语义；不是 WinUI 复现。");
        return 0;
    }
}

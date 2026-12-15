#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MediaTools.Windows.BossKey;

internal static class BossKeyLaunchSelfTest
{
    private static int _count;
    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("断言失败：" + label);
        _count++; Console.WriteLine("PASS " + label);
    }
    private static void Reject<T>(Action action, string label) where T : Exception
    {
        try { action(); } catch (T) { Check(true, label); return; }
        throw new InvalidOperationException("未拒绝：" + label);
    }
    private static BossKeyLaunchParameters Parameters(int pid = 123) => new(
        "mediatools.bosskey." + Guid.NewGuid().ToString("N"), pid, 638900000000000000, 4294967297);

    public static async Task<int> Main(string[] args)
    {
        string root = args[0]; Directory.CreateDirectory(root);
        BossKeyLaunchParameters first = Parameters();
        string[] legacy = { first.PipeName, "123", "638900000000000000", "4294967297" };
        Check(BossKeyLaunchParameters.TryParseArguments(legacy, out var parsed) && parsed == first,
            "原四位置参数保持原值，64位HWND不截断");
        foreach (string[] invalid in new[] {
            Array.Empty<string>(), new[] { "--params-file" }, new[] { "--params-file", "a", "extra" },
            new[] { "bad-pipe", "123", "1", "1" }, new[] { first.PipeName, "0", "1", "1" },
            new[] { first.PipeName, "-1", "1", "1" }, new[] { first.PipeName, "123", "-1", "1" },
            new[] { first.PipeName, "123", "1", "0" }, new[] { first.PipeName, "+123", "1", "1" },
            new[] { first.PipeName, "123", "1", "1", "extra" } })
            Check(!BossKeyLaunchParameters.TryParseArguments(invalid, out _), "拒绝缺参/多参/非法旧参数：" + string.Join(" ", invalid));
        Check(BossKeyLaunchParameters.TryParseArguments(new[] { first.PipeName, "123", "0", "1" }, out _),
            "旧模式ticks零值仍交给既有身份核验，不新增身份语义");
        Reject<InvalidOperationException>(() => first.WriteAtomic(null), "隔离目录不可用拒绝写入，不回退其他目录");
        string directory = Path.Combine(root, "隔离目录 with spaces");
        Check(!Directory.Exists(directory), "运行时参数写前不创建目录");
        string path = first.WriteAtomic(directory);
        Check(path == Path.Combine(directory, "bosskey-launch.json"), "固定文件名，与传入bosskey设置目录一致");
        Check(BossKeyLaunchParameters.TryParseArguments(new[] { "--params-file", path }, out parsed) && parsed == first,
            "params-file含空格中文路径往返");
        using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(path)))
            Check(document.RootElement.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(
                new[] { "mainHwnd", "mainPid", "mainStartTicksUtc", "pipeName" }), "JSON恰好四项camelCase，不新增持久设置或协议字段");
        Check(!File.Exists(Path.Combine(directory, "bosskey.json")), "启动参数不创建或改写bosskey偏好文件");
        File.WriteAllText(Path.Combine(directory, "bosskey.json"), "preserve-preferences");
        BossKeyLaunchParameters second = Parameters(456); second.WriteAtomic(directory);
        Check(BossKeyLaunchParameters.Read(path) == second, "本次完整覆写上次启动参数");
        Check(File.ReadAllText(Path.Combine(directory, "bosskey.json")) == "preserve-preferences", "已有偏好文件字节不变");
        Check(Directory.GetFiles(directory, "*.tmp").Length == 0, "原子替换成功无临时残留");
        // 模拟控制器持有交接锁到本次读取结束，不与下一轮写入重叠。
        for (int i = 0; i < 60; i++)
        {
            using var lease = BossKeyLaunchParameters.AcquireHandoff(directory);
            var expected = i % 2 == 0 ? first : second;
            expected.WriteAtomic(directory);
            var reader = Task.Run(() => BossKeyLaunchParameters.Read(path));
            var competing = Task.Run(() => {
                try { using var unexpected = BossKeyLaunchParameters.AcquireHandoff(directory); return true; }
                catch (IOException) { return false; }
            });
            if (await reader != expected || await competing) throw new InvalidOperationException("交接快照或并发互斥失败");
        }
        Check(Directory.GetFiles(directory, "*.tmp").Length == 0, "60 轮交接均读取完整快照，并发控制器不能覆盖");
        using (FileStream handoff = BossKeyLaunchParameters.AcquireHandoff(directory))
            Reject<IOException>(() => BossKeyLaunchParameters.AcquireHandoff(directory).Dispose(), "交接未完成时第二个GUI不能占用同目录参数交接锁");
        using (FileStream handoff = BossKeyLaunchParameters.AcquireHandoff(directory))
            Check(handoff.CanRead, "首个交接释放后可再次取得运行态锁，不增加自启设置");
        if (args.Length > 1)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Check(!BossKeyLaunchParameters.TryParseArguments(new[] { "--params-file", args[1] }, out _), "阻塞参数流不能让agent永久驻留");
            Check(watch.Elapsed < TimeSpan.FromSeconds(8), "参数文件打开与读取等待有界");
        }
        string blocker = Path.Combine(root, "blocked"); File.WriteAllText(blocker, "not-directory");
        Reject<IOException>(() => first.WriteAtomic(blocker), "目录被文件占用时明确失败");
        string blockedTarget = Path.Combine(root, "blocked-target"); Directory.CreateDirectory(Path.Combine(blockedTarget, "bosskey-launch.json"));
        bool replaceRejected = false;
        try { first.WriteAtomic(blockedTarget); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { replaceRejected = true; }
        Check(replaceRejected && Directory.Exists(Path.Combine(blockedTarget, "bosskey-launch.json")), "拒绝覆盖目录并向调用方传播文件系统错误");
        Check(Directory.GetFiles(blockedTarget, "*.tmp").Length == 0, "替换失败清理本次临时文件");
        Check(!BossKeyLaunchParameters.TryParseArguments(new[] { "--params-file", Path.Combine(root, "absent.json") }, out _), "缺失参数文件拒绝");
        Check(!BossKeyLaunchParameters.TryParseArguments(new[] { "--params-file", directory }, out _), "目录不能冒充参数文件");
        string bad = Path.Combine(root, "bad.json");
        foreach (string document in new[] {
            "not-json", "null", "[]", "{}", "{\"pipeName\":\"x\"}",
            "{\"pipeName\":null,\"mainPid\":123,\"mainStartTicksUtc\":1,\"mainHwnd\":1}",
            "{\"pipeName\":\"" + first.PipeName + "\",\"mainPid\":\"123\",\"mainStartTicksUtc\":1,\"mainHwnd\":1}",
            "{\"pipeName\":\"" + first.PipeName + "\",\"mainPid\":123,\"mainStartTicksUtc\":1}",
            "{\"pipeName\":\"" + first.PipeName + "\",\"mainPid\":123,\"mainStartTicksUtc\":1,\"mainHwnd\":1,\"extra\":true}",
            "{\"pipeName\":\"" + first.PipeName + "\",\"mainPid\":2147483648,\"mainStartTicksUtc\":1,\"mainHwnd\":1}",
            "{\"pipeName\":\"" + first.PipeName + "\",\"mainPid\":123,\"mainStartTicksUtc\":-1,\"mainHwnd\":1}",
            "{\"pipeName\":\"" + first.PipeName + "\",\"mainPid\":123,\"mainStartTicksUtc\":1,\"mainHwnd\":-1}" })
        {
            File.WriteAllText(bad, document);
            Check(!BossKeyLaunchParameters.TryParseArguments(new[] { "--params-file", bad }, out _), "坏JSON/缺项/类型/范围/未知项拒绝");
            Check(File.ReadAllText(bad) == document, "agent只读参数文件不更正不消费");
        }
        File.WriteAllText(bad, new string(' ', 17000));
        Check(!BossKeyLaunchParameters.TryParseArguments(new[] { "--params-file", bad }, out _), "超限参数文件有界拒绝");
        Console.WriteLine($"启动参数夹具：{_count} assertions PASS；未调用Win32或计划任务。");
        return 0;
    }
}

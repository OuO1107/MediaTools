#nullable enable
using System;
using System.IO;
using System.Runtime.CompilerServices;

// 夹具故意在 Main/App 之前失败，用于验证钩子边界，不是原 WinUI 闪退。
internal static class EarlyHookFixture
{
    [ModuleInitializer]
    internal static void BeforeMain()
    {
        if (Environment.GetEnvironmentVariable("MEDIATOOLS_HOOK_FIXTURE") == "red")
            throw new TypeLoadException("FIXTURE_PRE_MAIN_TYPELOAD");
    }

    private static int Main()
    {
        File.WriteAllText(Environment.GetEnvironmentVariable("MEDIATOOLS_HOOK_MAIN_MARKER")!, "MAIN_REACHED");
        Console.WriteLine("FIXTURE_MAIN_REACHED");
        return 0;
    }
}

#nullable enable
using System;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;

// .NET 启动钩子约定：无命名空间，类型名与方法签名保持固定。
internal static class StartupHook
{
    private const string Prefix = "[DEBUG-tid-xc-winui-startcrashfix-1129]";
    private const int FirstChanceLimit = 64;
    private const int AssemblyLimit = 128;
    private static readonly object Gate = new();
    private static DateTime _deadline;
    private static string? _fileName;
    private static int _installed;
    private static int _assemblyCount;
    private static int _exceptionCount;
    [ThreadStatic] private static bool _writing;

    public static void Initialize()
    {
        try
        {
            string? entry = Assembly.GetEntryAssembly()?.GetName().Name;
            // 钩子环境会被子进程继承；非目标程序集不订阅、不写日志。
            if (entry is not ("MediaTools.WinUI" or "EarlyHookFixture")) return;
            if (Interlocked.Exchange(ref _installed, 1) != 0) return;
            _deadline = DateTime.UtcNow.AddSeconds(30);
            Write("Hook.Initialize entry=" + entry, null);
            AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
            AppDomain.CurrentDomain.UnhandledException += (_, args) => Write(
                "Hook.UnhandledException IsTerminating=" + args.IsTerminating,
                args.ExceptionObject as Exception);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Write(
                "Hook.ProcessExit managed_code=" + Environment.ExitCode, null);
            // 启动时已有依赖一并记清；不主动加载任何业务或 WinUI 类型。
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                RecordAssembly("already-loaded", assembly);
            Write("Hook.handlers-ready", null);
        }
        catch (Exception error)
        {
            // 诊断安装失败也不能改变被测程序的原始结果。
            Write("Hook.install-failed", error);
        }
    }

    private static void OnFirstChance(object? sender, FirstChanceExceptionEventArgs args)
    {
        if (_writing || DateTime.UtcNow > _deadline) return;
        int count = Interlocked.Increment(ref _exceptionCount);
        if (count <= FirstChanceLimit) Write("Hook.FirstChance #" + count, args.Exception);
        else if (count == FirstChanceLimit + 1) Write("Hook.FirstChance.limit-reached", null);
    }

    private static void OnAssemblyLoad(object? sender, AssemblyLoadEventArgs args) =>
        RecordAssembly("load", args.LoadedAssembly);

    private static void RecordAssembly(string stage, Assembly assembly)
    {
        try
        {
            if (_writing || DateTime.UtcNow > _deadline) return;
            int count = Interlocked.Increment(ref _assemblyCount);
            if (count <= AssemblyLimit)
            {
                AssemblyName name = assembly.GetName();
                Write("Hook.Assembly." + stage + " #" + count + " " + name.Name + " version=" + name.Version, null);
            }
            else if (count == AssemblyLimit + 1)
            {
                Write("Hook.Assembly.limit-reached", null);
            }
        }
        catch (Exception error) { Write("Hook.Assembly.read-failed", error); }
    }

    private static void Write(string stage, Exception? error)
    {
        if (_writing) return;
        _writing = true;
        try
        {
            lock (Gate)
            {
                _fileName ??= "startup-preapp-" + DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8))
                    .ToString("yyyyMMdd-HHmmss.fffffff") + "-p" + Environment.ProcessId + ".log";
                string text = Prefix + " " + DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("O")
                    + " pid=" + Environment.ProcessId + " thread=" + Environment.CurrentManagedThreadId
                    + " " + stage + Environment.NewLine;
                if (error is not null)
                {
                    text += error.GetType().FullName + " HRESULT=0x"
                        + error.HResult.ToString("X8") + Environment.NewLine + error + Environment.NewLine;
                }
                try
                {
                    string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    if (string.IsNullOrWhiteSpace(local)) throw new IOException("LocalApplicationData 为空。");
                    Append(Path.Combine(local, "MediaTools.WinUI", "StartupDiagnostics"), text);
                }
                catch (Exception fileError)
                {
                    Append(Path.Combine(Path.GetTempPath(), "MediaTools.WinUI-StartupDiagnostics"),
                        Prefix + " primary-sink-failed HRESULT=0x" + fileError.HResult.ToString("X8")
                        + Environment.NewLine + text);
                }
            }
        }
        catch
        {
            // 两处都不可写时不再递归记录，不能让诊断制造另一种闪退。
        }
        finally { _writing = false; }
    }

    private static void Append(string directory, string text)
    {
        Directory.CreateDirectory(directory);
        File.AppendAllText(Path.Combine(directory, _fileName!), text, Encoding.UTF8);
    }
}

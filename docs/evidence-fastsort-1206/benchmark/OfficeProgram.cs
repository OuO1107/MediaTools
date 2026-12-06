using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;

// prepare <素材清单> <独立运行目录>；run <程序集> <独立运行目录> [Workers]。
// 原素材只读；准备不计时。每版在独立进程中直接调用其真实 SorterService.Run。
if (args[0] == "prepare")
{
    string run = Path.GetFullPath(args[2]);
    string root = Path.Combine(run, "photos");
    Directory.CreateDirectory(root);
    var files = File.ReadAllLines(args[1]).Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
    var rows = new List<object>();
    long bytes = 0;
    for (int i = 0; i < files.Length; i++)
    {
        string target = Path.Combine(root, $"{i:D6}{Path.GetExtension(files[i])}");
        File.Copy(files[i], target, false);
        long length = new FileInfo(target).Length;
        bytes += length;
        rows.Add(new { Original = files[i], Staged = target, Length = length });
    }
    File.WriteAllText(Path.Combine(run, "fixture.json"), JsonSerializer.Serialize(new
    {
        CreatedAt = DateTimeOffset.Now, Host = Environment.MachineName, TestFiles = rows.Count,
        TotalBytes = bytes, RepeatedSeeds = false, PreparationExcluded = true,
        Note = "指定目录逐个物理文件只读复制后编号；保留实际扩展名，未生成或循环复制图片。",
        Files = rows
    }, JsonOptions()));
    Console.WriteLine($"准备完成：{rows.Count} 文件，{bytes} 字节。{root}");
    return;
}
if (args[0] != "run") throw new ArgumentException("仅支持 prepare / run。");
string assemblyPath = Path.GetFullPath(args[1]);
string runPath = Path.GetFullPath(args[2]);
string inputRoot = Path.Combine(runPath, "photos");
int workers = args.Length > 3 ? int.Parse(args[3]) : 32;
AssemblyLoadContext.Default.Resolving += (_, name) =>
{
    string candidate = Path.Combine(Path.GetDirectoryName(assemblyPath)!, name.Name + ".dll");
    return File.Exists(candidate) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate) : null;
};
Assembly assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
Type serviceType = assembly.GetType("MediaTools.Modules.Sorter.SorterService", true)!;
object service = Activator.CreateInstance(serviceType)!;
MethodInfo method = serviceType.GetMethods().Single(m => m.Name == "Run");
var parameters = method.GetParameters();
object options = Activator.CreateInstance(parameters[1].ParameterType)!;
Set(options, "GroupMode", 1);
Set(options, "OrientationMode", 0);
Set(options, "Workers", workers);
Set(options, "DeleteOriginalsAfterVerify", false);
object?[] values = new object?[parameters.Length];
values[0] = inputRoot;
values[1] = options;
var logs = new List<string>();
for (int i = 2; i < parameters.Length; i++)
{
    if (parameters[i].ParameterType == typeof(Action<string>))
        values[i] = (Action<string>)(value => { lock (logs) logs.Add(value); });
    else if (parameters[i].ParameterType == typeof(Func<bool>)) values[i] = (Func<bool>)(() => false);
}
using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(runPath, "fixture.json")));
var before = Native.ReadIo();
var cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
var started = DateTimeOffset.Now;
var timer = Stopwatch.StartNew();
object? result = null;
Exception? failure = null;
try { result = method.Invoke(service, values); }
catch (Exception error) { failure = error is TargetInvocationException invocation ? invocation.InnerException ?? error : error; }
timer.Stop();
var cpuElapsed = Process.GetCurrentProcess().TotalProcessorTime - cpuBefore;
var after = Native.ReadIo();
var fileRows = result?.GetType().GetProperty("Files")?.GetValue(result) as IEnumerable;
var errors = new List<object>();
if (fileRows is not null)
    foreach (object file in fileRows)
        if (file.GetType().GetProperty("Error")?.GetValue(file) is string error && error.Length > 0)
            errors.Add(new { Path = file.GetType().GetProperty("Path")!.GetValue(file), Error = error });
int classified = Directory.EnumerateFiles(inputRoot, "*", SearchOption.AllDirectories)
    .Count(path => Path.GetRelativePath(inputRoot, path).Split(Path.DirectorySeparatorChar)[0] is string first
        && first != Path.GetRelativePath(inputRoot, path) && !first.StartsWith("_", StringComparison.Ordinal)
        && !first.EndsWith("原素材", StringComparison.Ordinal));
int archived = Directory.Exists(Path.Combine(inputRoot, "photos原素材"))
    ? Directory.EnumerateFiles(Path.Combine(inputRoot, "photos原素材"), "*", SearchOption.AllDirectories).Count() : 0;
var outcomes = (result?.GetType().GetProperty("Outcomes")?.GetValue(result) as IEnumerable)?.Cast<object>().ToArray() ?? Array.Empty<object>();
int MethodCount(string method) => outcomes.Count(item => item.GetType().GetProperty("MoveMethod")?.GetValue(item) as string == method);
var mediaExtensions = new HashSet<string>(new[] { ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".tif", ".tiff", ".heic", ".heif",
    ".dng", ".arw", ".cr2", ".cr3", ".nef", ".orf", ".rw2", ".raf", ".srw", ".pef", ".mp4", ".mov", ".mkv", ".avi", ".webm", ".mts",
    ".m2ts", ".wmv", ".mpg", ".mpeg", ".flv", ".ts", ".vob", ".rm", ".rmvb", ".3gp", ".m4v" }, StringComparer.OrdinalIgnoreCase);
var staged = fixture.RootElement.GetProperty("Files").EnumerateArray().Select(item => item.GetProperty("Staged").GetString()!).ToArray();
var actual = Directory.GetFiles(inputRoot, "*", SearchOption.AllDirectories);
bool success = failure is null && result?.GetType().GetProperty("Success")?.GetValue(result) is true;
var report = new
{
    MeasuredAt = started, Host = Environment.MachineName, Assembly = assemblyPath,
    AssemblyVersion = assembly.GetName().Version?.ToString(), Workers = workers,
    TestFiles = fixture.RootElement.GetProperty("TestFiles").GetInt32(),
    TotalBytes = fixture.RootElement.GetProperty("TotalBytes").GetInt64(),
    ElapsedMilliseconds = timer.Elapsed.TotalMilliseconds,
    CpuMilliseconds = cpuElapsed.TotalMilliseconds,
    ReadOperations = after.ReadOperationCount - before.ReadOperationCount,
    WriteOperations = after.WriteOperationCount - before.WriteOperationCount,
    ReadBytes = after.ReadTransferCount - before.ReadTransferCount,
    WriteBytes = after.WriteTransferCount - before.WriteTransferCount,
    Success = success, Failure = failure?.ToString() ?? "", Result = result is null ? null : Snapshot(result),
    ClassifiedFiles = classified, ArchivedFiles = archived,
    RenameFiles = MethodCount("Rename"), CopyDeleteFiles = MethodCount("CopyDelete"),
    RetainedCopies = outcomes.Count(item => item.GetType().GetProperty("RetainedCopy")?.GetValue(item) is true),
    SourceMediaRemaining = staged.Count(path => mediaExtensions.Contains(Path.GetExtension(path)) && File.Exists(path)),
    FinalMediaCount = actual.Count(path => mediaExtensions.Contains(Path.GetExtension(path))),
    AttachmentsRemaining = staged.Count(path => !mediaExtensions.Contains(Path.GetExtension(path)) && File.Exists(path)),
    TemporaryFiles = actual.Count(path => Path.GetFileName(path).StartsWith(".后缀整理-", StringComparison.Ordinal)),
    Errors = errors, Logs = logs,
    Root = inputRoot, CachePolicy = "未清空系统缓存；素材准备紧接实测，不能称为冷盘速度；不含 UI 启动。"
};
File.WriteAllText(Path.Combine(runPath, "timing.json"), JsonSerializer.Serialize(report, JsonOptions()));
File.WriteAllLines(Path.Combine(runPath, "service-output.txt"), logs);
Console.WriteLine(JsonSerializer.Serialize(new { report.ElapsedMilliseconds, report.Success, report.ClassifiedFiles,
    report.ArchivedFiles, report.ReadBytes, report.WriteBytes, Evidence = Path.Combine(runPath, "timing.json") }));
Environment.ExitCode = success ? 0 : 1;

static void Set(object target, string name, object value) => target.GetType().GetProperty(name)!.SetValue(target, value);
static Dictionary<string, object?> Snapshot(object target) => target.GetType().GetProperties()
    .Where(p => p.PropertyType.IsPrimitive || p.PropertyType == typeof(string))
    .ToDictionary(p => p.Name, p => p.GetValue(target));
static JsonSerializerOptions JsonOptions() => new() { WriteIndented = true };

static class Native
{
    public static IoCounters ReadIo()
    {
        if (!GetProcessIoCounters(Process.GetCurrentProcess().Handle, out IoCounters value))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return value;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);
}
[StructLayout(LayoutKind.Sequential)]
struct IoCounters
{
    public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
    public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
}

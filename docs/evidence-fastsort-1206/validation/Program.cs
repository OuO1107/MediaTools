using System.Security.Cryptography;
using System.Text.Json;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;
using MediaTools.WinUI.Ingest;

// 使用真实整理和收卡服务；所有文件动作只发生在调用者指定的新夹具目录。
string work = Path.GetFullPath(args[0]);
if (Directory.Exists(work)) throw new IOException("夹具目录已存在，拒绝覆盖：" + work);
Directory.CreateDirectory(work);
var checks = new List<object>();
int assertions = 0;
void Check(bool condition, string message)
{
    assertions++;
    if (!condition) throw new Exception(message);
}
string Root(string name) { string path = Path.Combine(work, name); Directory.CreateDirectory(path); return path; }
void Seed(string root, string name, string data = "此文件故意不是有效媒体，禁止探测内容。")
{
    string path = Path.Combine(root, name);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, data);
}
static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
var options = new SorterOptions { GroupMode = 1, Workers = 32, OrientationMode = 1 };
ExtensionSortResult Run(string root, IReadOnlyCollection<string>? only = null, Func<bool>? cancel = null,
    Action<SortProgress>? progress = null, Action<string>? log = null) => (ExtensionSortResult)new SorterService()
        .Run(root, options, null!, null!, progress!, log!, cancel!, only!);
async Task Case(string name, Func<Task> action)
{
    int before = assertions;
    try { await action(); checks.Add(new { Name = name, Success = true, Assertions = assertions - before }); }
    catch (Exception error) { checks.Add(new { Name = name, Success = false, Error = error.ToString() }); }
}

await Case("无效媒体、大小写后缀、旧准确模式、无工具与新批次无撤销", () =>
{
    string root = Root("suffix");
    Seed(root, "a.JPG"); Seed(root, "b.ARW"); Seed(root, "nested/c.MP4"); Seed(root, "extra.xml");
    var sorter = new SorterService();
    var scan = sorter.Scan(root, options, null!, null!, null!);
    Check(scan.TotalFiles == 3 && scan.Message.Length == 0, "正常扫描必须沿用页面的成功协议");
    var result = (ExtensionSortResult)sorter.Run(root, options, null!, null!, null!, null!, null!);
    Check(result.Success && result.Copied == 3, "无效内容仍应仅按后缀复制三项");
    Check(result.Files.Single(file => file.IsVideo).Category == MediaOrientation.Unknown, "视频不得伪装成已识别横竖或图片");
    Check(result.Files.All(file => file.Width == 0 && file.FfprobeProcesses == 0 && file.ProbeSource == "extension-only"), "不可调用媒体识别");
    Check(sorter.LastPythonLaunchAttempts == 0 && sorter.LastManifestPath.Length == 0 && result.ManifestPath.Length == 0, "不得登记新撤销");
    Check(!Directory.Exists(Path.Combine(root, "_orientation_sort_batches")), "不可创建旧撤销批次");
    Check(File.Exists(Path.Combine(root, "suffixmp4", "nested", "c.MP4")), "视频必须进入小写后缀目录");
    Check(result.Outcomes.All(item => item.Copied && File.Exists(item.Target) && File.Exists(item.Archive)), "副本及原素材归置必须实际存在");
    Check(File.Exists(Path.Combine(root, "extra.xml")), "非媒体应留在原位");
    using var record = JsonDocument.Parse(File.ReadAllText(result.LocationRecordPath));
    Check(!record.RootElement.GetProperty("UndoSupported").GetBoolean() && !File.ReadAllText(result.LocationRecordPath).Contains("Sha256"), "新记录不得伪造指纹或撤销能力");
    var undo = new SortUndoService().Undo(result.LocationRecordPath, null, null);
    Check(!undo.Success && undo.Message.Contains("不提供撤销"), "撤销器应明确拒绝新结果");
    var again = Run(root);
    Check(again.Success && again.Copied == 0 && again.Files.Count == 0, "重复运行不可递归整理产物");
    return Task.CompletedTask;
});

await Case("空白名单、限定白名单、目标冲突不覆盖", () =>
{
    string root = Root("only"); Seed(root, "one.jpg"); Seed(root, "two.mov");
    Check(Run(root, Array.Empty<string>()).Copied == 0 && File.Exists(Path.Combine(root, "one.jpg")), "空白名单不能整理全量");
    var result = Run(root, new[] { Path.Combine(root, "two.mov") });
    Check(result.Success && result.Copied == 1 && File.Exists(Path.Combine(root, "one.jpg")), "只整理本轮明确源文件");
    Seed(root, "onlyjpg/one.jpg", "已有文件");
    string target = Path.Combine(root, "onlyjpg", "one.jpg"); string before = Hash(target);
    var conflict = Run(root);
    Check(!conflict.Success && conflict.Outcomes.Single().Error.Contains("目标已存在"), "冲突必须列出具体项");
    Check(Hash(target) == before && File.Exists(Path.Combine(root, "one.jpg")), "冲突不可覆盖、归置或删除源文件");
    Check(File.ReadAllText(conflict.ReportPath).Contains("one.jpg"), "CSV应列出失败文件");
    return Task.CompletedTask;
});

await Case("被占用源、缺失源、归置失败与取消", () =>
{
    string root = Root("failure"); Seed(root, "locked.jpg"); Seed(root, "good.mov");
    using (var held = new FileStream(Path.Combine(root, "locked.jpg"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        var result = Run(root);
        Check(!result.Success && result.Copied == 1 && result.Outcomes.Single(item => item.Source.EndsWith("locked.jpg")).Error.Length > 0, "一个文件失败不能静默或阻止其他文件");
    Check(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories).Length == 0, "复制失败须清理临时副本");
    }
    var missing = Run(root, new[] { Path.Combine(root, "absent.mp4") });
    Check(!missing.Success && missing.Outcomes.Single().Error.Length > 0, "明确白名单中的缺失文件须报错");
    string archiveRoot = Root("archive-conflict"); Seed(archiveRoot, "a.jpg"); Seed(archiveRoot, "archive-conflict原素材/a.jpg", "归置冲突");
    var archive = Run(archiveRoot);
    Check(!archive.Success && archive.Copied == 1 && archive.Outcomes.Single().Error.Length > 0 && File.Exists(Path.Combine(archiveRoot, "a.jpg")), "归置失败时分类结果与失败原因均保留");
    string cancelledRoot = Root("cancel"); Seed(cancelledRoot, "a.jpg");
    var cancelled = Run(cancelledRoot, cancel: () => true);
    Check(!cancelled.Success && cancelled.Copied == 0 && File.Exists(Path.Combine(cancelledRoot, "a.jpg")), "预先取消不得复制");
    string callbackRoot = Root("callbacks"); Seed(callbackRoot, "a.jpg");
    var callback = Run(callbackRoot, progress: value => { if (value.Percent > 0) throw new Exception("显示失败"); }, log: _ => throw new Exception("日志失败"));
    Check(callback.Success && File.Exists(callback.LocationRecordPath), "显示回调失败不能丢失已执行结果");
    return Task.CompletedTask;
});

await Case("真实收卡、自动整理、最终位置与重开记录", async () =>
{
    string source = Root("ingest-source"), destination = Root("ingest-destination");
    Seed(source, "a.ARW"); Seed(source, "b.MP4"); Seed(source, "c.XML");
    var expected = Directory.GetFiles(source).ToDictionary(path => Path.GetFileName(path)!, Hash);
    var service = new CardIngestService(destination, readSourceIdentity: _ => "固定夹具卷",
        dataDirectory: Root("ingest-data"));
    string day = service.GetDestination(DateTimeOffset.Now);
    var session = await service.StartAsync(source, day, _ => { }, CancellationToken.None);
    Check(session.AllCopied && session.CopiedCount == 2 && session.SkippedXml == 1, "应按已有选项拷入两项，跳过XML");
    await new IngestBatchProcessor(service).CompleteAsync(session, options, _ => { }, CancellationToken.None);
    Check(session.VerificationState == IngestVerificationState.Skipped && !session.AllVerified, "完成不能伪称校验通过");
    Check(session.Files.All(file => file.SortHandled && file.SortError.Length == 0 && file.FinalPaths.Count == 2 && file.FinalPaths.All(File.Exists)), "照片和视频都必须有真实分类和归置落点");
    Check(session.Files.All(file => file.SourceSha256.Length == 0 && file.DestinationSha256.Length == 0), "不得填充SHA");
    Check(Directory.GetFiles(source).All(path => Hash(path) == expected[Path.GetFileName(path)]), "源卡夹具不可修改");
    var loaded = await service.LoadManifestAsync(session.ManifestPaths.Single());
    Check(loaded.VerificationState == IngestVerificationState.Skipped && loaded.Files.All(file => file.FinalPaths.Count == 2 && file.FinalPaths.All(File.Exists)), "重开记录仍须显示两处落点和未校验");
    Check(IngestTaskCoordinator.Shared.RecentManifest.Length == 0, "后台整理不得注册撤销清单");
    File.Delete(session.Files[0].Source);
    await service.VerifyAsync(session, _ => throw new Exception("不得读取源卡"), CancellationToken.None);
    Check(session.VerificationState == IngestVerificationState.Skipped && !session.AllVerified, "兼容入口不读取原卡，也不转为通过");
});

await Case("手动整理共享协调器与收卡位置同步", async () =>
{
    string source = Root("manual-source"), destination = Root("manual-destination");
    Seed(source, "manual.MP4");
    var service = new CardIngestService(destination, readSourceIdentity: _ => "固定夹具卷", dataDirectory: Root("manual-data"));
    var session = await service.StartAsync(source, service.GetDestination(DateTimeOffset.Now), _ => { }, CancellationToken.None,
        options: new IngestOptions(CopyAndSort: false));
    var coordinator = new IngestTaskCoordinator(); coordinator.Register(service, session);
    var result = await coordinator.SortAsync(session.Directories.Single(), options, null, _ => { }, _ => { }, CancellationToken.None);
    Check(result.Success && session.Files.Single().FinalPaths.Count == 2 && session.Files.Single().FinalPaths.All(File.Exists), "手动整理视频后不能仍指向已移走的旧落点");
    Check(session.Files.Single().SortHandled && session.ManifestError.Length == 0 && session.SortProjectionError.Length == 0, "手动动作须被收卡记录接纳");
    var loaded = await service.LoadManifestAsync(session.ManifestPaths.Single());
    Check(loaded.Files.Single().FinalPaths.All(File.Exists) && loaded.VerificationState == IngestVerificationState.Skipped, "重开手动结果须稳定");
});

await Case("显式拷入附件不会反复请求继续整理", async () =>
{
    string source = Root("attachments-source"), destination = Root("attachments-destination");
    Seed(source, "a.XML"); Seed(source, "info.txt");
    var service = new CardIngestService(destination, readSourceIdentity: _ => "固定夹具卷", dataDirectory: Root("attachments-data"));
    var session = await service.StartAsync(source, service.GetDestination(DateTimeOffset.Now), _ => { }, CancellationToken.None,
        options: new IngestOptions(CopyXml: true));
    await new IngestBatchProcessor(service, new IngestTaskCoordinator()).CompleteAsync(session, options, _ => { }, CancellationToken.None);
    Check(session.AllCopied && session.Files.All(file => file.SortHandled && File.Exists(file.CopyDestination)), "附件应保留原位，并记录本轮不参与分类");
    Check(session.SortManifestPaths.Count == 0 && session.SortStatus.Contains("附件保留原位"), "无需产生空分类记录或继续整理入口");
});

await Case("收卡逐文件冲突与占用错误", async () =>
{
    string source = Root("copy-fail-source"), destination = Root("copy-fail-destination");
    Seed(source, "lock.jpg"); Seed(source, "same.jpg"); Seed(source, "good.mp4");
    var service = new CardIngestService(destination, readSourceIdentity: _ => "固定夹具卷", dataDirectory: Root("copy-fail-data"));
    string day = service.GetDestination(DateTimeOffset.Now); Directory.CreateDirectory(day); Seed(day, "same.jpg", "已有同名文件");
    using var held = new FileStream(Path.Combine(source, "lock.jpg"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    var session = await service.StartAsync(source, day, _ => { }, CancellationToken.None);
    Check(session.Files.Single(file => file.RelativePath == "lock.jpg").State == IngestState.Failed, "占用项须失败");
    Check(session.Files.Single(file => file.RelativePath == "same.jpg").State == IngestState.Conflict && File.ReadAllText(Path.Combine(day, "same.jpg")) == "已有同名文件", "同名目标不能覆盖");
    Check(session.Files.Single(file => file.RelativePath == "good.mp4").IsCopied && !session.AllCopied, "其余文件完成且总状态不能假报全成功");
    Check(session.Files.Where(file => !file.IsCopied).All(file => file.Error.Length > 0), "全部未完成项须有错误原因");
});

await Case("历史清单仍可读取并撤销", () =>
{
    string root = Root("historical"); Seed(root, "a.jpg");
    string target = Path.Combine(root, "old-classified", "a.jpg"); string manifest;
    using (var session = SortManifestSession.Create(root))
    { session.CopyFile(Path.Combine(root, "a.jpg"), target); session.Finish(true); manifest = session.ManifestPath; }
    var undo = new SortUndoService().Undo(manifest, null, null);
    Check(undo.Success && File.Exists(Path.Combine(root, "a.jpg")) && !File.Exists(target), "旧可撤销批次须维持正常行为");
    return Task.CompletedTask;
});

bool success = checks.All(check => check.GetType().GetProperty("Success")!.GetValue(check) is true);
string output = Path.Combine(work, "validation.json");
File.WriteAllText(output, JsonSerializer.Serialize(new { At = DateTimeOffset.Now, Host = Environment.MachineName,
    Success = success, Assertions = assertions, Cases = checks, Root = work }, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine(File.ReadAllText(output));
Environment.ExitCode = success ? 0 : 1;

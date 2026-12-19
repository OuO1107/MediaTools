#nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.WinUI.Ingest;

internal static class Stage3IngestSelfTest
{
    private static int _checks;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        _checks++;
        Console.WriteLine("PASS " + message);
    }

    private static IngestSession CopiedSession(bool sort = false)
    {
        var session = new IngestSession
        {
            CopyFinished = true, EnumerationComplete = true, Options = new IngestOptions(CopyAndSort: sort),
            VerificationState = IngestVerificationState.Passed
        };
        session.ManifestPaths.Add(Path.Combine(Path.GetTempPath(), "stage3-test-manifest.json"));
        session.Files.Add(new IngestFile { State = IngestState.Verified });
        return session;
    }

    private static async Task<int> Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        string fixture = Path.Combine(Environment.CurrentDirectory, ".git", "studio-phase3", "ingest-selftest", "fixtures", Guid.NewGuid().ToString("N"));
        string destinationRoot = Path.Combine(fixture, "output");
        string source = Path.Combine(fixture, "source");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(destinationRoot);
        var clock = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.FromHours(8));
        var service = new CardIngestService(destinationRoot, () => clock, _ => "stage3-fixture-volume",
            dataDirectory: Path.Combine(fixture, "app-data"));
        string automatic = service.GetDestination(clock);
        var plain = ProjectSuffixPath.Resolve(automatic, null, null);
        Check(plain.FinalPath == automatic && plain.ExplicitDestination is null, "空后缀保留原有自动日期目的地");
        Check(ProjectSuffixPath.Resolve(automatic, null, " \t ").FinalPath == automatic, "空白后缀不追加分隔符");
        Check(ProjectSuffixPath.Sanitize("  婚礼跟拍 . ") == "婚礼跟拍", "清理后缀首尾空白和句点");
        Check(ProjectSuffixPath.Sanitize("婚礼<>:\"/\\|?*跟拍\nA\0") == "婚礼_跟拍_A", "Windows 非法字符与控制字符合法化");
        Check(ProjectSuffixPath.Sanitize("..\\..//") == string.Empty, "路径穿越文本不能生成额外目录层级");
        Check(ProjectSuffixPath.Sanitize("... ") == string.Empty, "全句点后缀清理为空");
        var project = ProjectSuffixPath.Resolve(automatic, null, " 婚礼/跟拍 ");
        Check(project.FinalPath == automatic + "_婚礼_跟拍" && project.ExplicitDestination == project.FinalPath,
            "后缀最终路径同时进入服务显式目的地参数");
        Check(Path.GetDirectoryName(project.FinalPath) == Path.GetDirectoryName(automatic), "后缀只改变最后一级文件夹");
        string custom = Path.Combine(fixture, "custom");
        string month = clock.ToString("yyMM", CultureInfo.InvariantCulture);
        string dayName = clock.ToString("yyMMdd", CultureInfo.InvariantCulture);
        string datedCustom = Path.Combine(custom, month, dayName);
        var selected = ProjectSuffixPath.Resolve(automatic, custom + Path.DirectorySeparatorChar, "商业:TVC");
        Check(selected.FinalPath == datedCustom + "_商业_TVC" && selected.ExplicitDestination == selected.FinalPath,
            "自选目的地内先建当天日期夹，再追加合法后缀");
        Check(ProjectSuffixPath.Resolve(automatic, custom, "").FinalPath == datedCustom
            && ProjectSuffixPath.Resolve(automatic, custom, "").ExplicitDestination == datedCustom,
            "自选目的地空后缀也落在所选文件夹内的当天日期夹");
        Check(ProjectSuffixPath.Resolve(automatic, selected.FinalPath, "商业:TVC").FinalPath == selected.FinalPath,
            "已带日期和项目后缀的自选目的地重复解析不叠加后缀");
        Check(ProjectSuffixPath.Resolve(automatic, datedCustom, "商业:TVC").FinalPath == selected.FinalPath,
            "自选日期夹解析与自动日期口径一致");
        string volumeRoot = Path.GetPathRoot(automatic)!;
        var volumeTarget = ProjectSuffixPath.Resolve(automatic, volumeRoot, "项目");
        Check(volumeTarget.FinalPath == Path.Combine(volumeRoot, month, dayName + "_项目")
            && Path.IsPathFullyQualified(volumeTarget.FinalPath),
            "盘根目的地也在所选盘根内创建日期夹，保持绝对路径");
        string plainAutomatic = Path.Combine(fixture, "output");
        foreach (string reserved in new[] { "CON", "nul.txt", "COM1", "LPT²" })
            Check(ProjectSuffixPath.Resolve(plainAutomatic, volumeRoot, reserved).FinalPath
                == Path.Combine(volumeRoot, "_" + reserved),
                "无日期口径的盘根目的地避开 Windows 保留名称：" + reserved);
        Check(ProjectSuffixPath.Resolve(automatic, null, "CON").FinalPath == automatic + "_CON", "日期目录追加保留名称不多加分隔符");
        bool rejectedRelative = false;
        try { ProjectSuffixPath.Resolve(automatic, "relative-path", "项目"); }
        catch (ArgumentException) { rejectedRelative = true; }
        Check(rejectedRelative, "相对目的地明确拒绝");
        bool rejectedLong = false;
        try { ProjectSuffixPath.Resolve(automatic, custom, new string('长', 260)); }
        catch (ArgumentException) { rejectedLong = true; }
        Check(rejectedLong, "过长文件夹名称明确拒绝");

        var result = CopiedSession();
        Check(IngestResultPresentation.IsSuccessful(result), "完整复制且真实校验通过时允许成功");
        result.VerificationState = IngestVerificationState.NotStarted;
        Check(IngestResultPresentation.IsSuccessful(result) && !result.AllVerified, "完整纯拷允许成功，未执行校验不得显示通过");
        result.VerificationState = IngestVerificationState.Passed;
        result.Files[0].State = IngestState.Corrupt;
        Check(result.AllCopied && !IngestResultPresentation.IsSuccessful(result) && IngestResultPresentation.HasProblem(result.Files[0]),
            "同法复现并拦住旧 AllCopied=True 的历史坏项误报");
        Check(result.Files[0].CanRetry, "校验坏项提供备份后单项重拷入口");
        foreach (IngestState state in new[] { IngestState.Pending, IngestState.Copying, IngestState.Conflict,
            IngestState.Failed, IngestState.Cancelled, IngestState.Unsupported })
        {
            result.Files[0].State = state;
            bool terminalProblem = state is not (IngestState.Pending or IngestState.Copying);
            Check(IngestResultPresentation.HasProblem(result.Files[0]) == terminalProblem
                && !IngestResultPresentation.IsSuccessful(result), "所有未完成状态阻止成功，只有终态错误列为问题：" + state);
        }
        result = CopiedSession();
        result.Files[0].Error = "复制错误";
        Check(!IngestResultPresentation.IsSuccessful(result), "已有副本但逐项错误仍阻止成功");
        result.Files[0].Error = "";
        result.Files[0].SortError = "整理错误";
        Check(!IngestResultPresentation.IsSuccessful(result), "整理坏项阻止成功");
        result = CopiedSession(); result.EnumerationComplete = false;
        Check(!IngestResultPresentation.IsSuccessful(result), "枚举不全不能成功");
        result = CopiedSession(); result.CopyFinished = false;
        Check(!IngestResultPresentation.IsSuccessful(result), "复制未结束不能成功");
        result = CopiedSession(); result.Cancelled = true;
        Check(!IngestResultPresentation.IsSuccessful(result), "取消批次不能成功");
        result = CopiedSession(); result.SourceChanged = true;
        Check(!IngestResultPresentation.IsSuccessful(result), "源卡身份变化不能成功");
        result = CopiedSession(); result.ManifestError = "记账失败";
        Check(!IngestResultPresentation.IsSuccessful(result), "记账错误不能成功");
        result = CopiedSession(); result.Error = "批次错误";
        Check(!IngestResultPresentation.IsSuccessful(result), "批次级错误不能成功");
        result = CopiedSession(); result.SortProjectionError = "位置投影失败";
        Check(!IngestResultPresentation.IsSuccessful(result), "最终位置错误不能成功");
        result = CopiedSession(); result.VerificationState = IngestVerificationState.Failed;
        Check(!IngestResultPresentation.IsSuccessful(result), "历史校验失败不能成功");
        result = CopiedSession(sort: true);
        Check(IngestResultPresentation.CanContinueSorting(result) && !IngestResultPresentation.IsSuccessful(result), "待整理项目保留继续整理并阻止最终成功");
        result.Files[0].SortHandled = true;
        Check(!IngestResultPresentation.CanContinueSorting(result) && IngestResultPresentation.IsSuccessful(result), "整理完才显示最终成功");
        result.Files[0].State = IngestState.Corrupt; result.Files[0].SortHandled = false;
        Check(!IngestResultPresentation.CanContinueSorting(result), "历史坏副本不送入继续整理");

        string original = Path.Combine(source, "C0001.MP4");
        byte[] payload = Encoding.UTF8.GetBytes("STAGE3_COPY_FIXTURE_原卡保持不变");
        await File.WriteAllBytesAsync(original, payload);
        IngestSession copied = await service.StartAsync(source, project.FinalPath, _ => { }, CancellationToken.None,
            project.ExplicitDestination, new IngestOptions(CopyAndSort: false));
        Check(IngestResultPresentation.IsSuccessful(copied) && !copied.AllVerified
            && copied.VerificationState == IngestVerificationState.NotStarted, "纯拷成功，校验仍未开始");
        await service.VerifyAsync(copied, _ => { }, CancellationToken.None);
        Check(copied.AllCopied && IngestResultPresentation.IsSuccessful(copied), "真实服务完成后缀目录复制");
        Check(copied.ExplicitDestination == project.FinalPath && copied.Directories.Single() == project.FinalPath, "Start 的后缀目的地写入 Session 与实际目录");
        Check(copied.Files.Single().Destination == Path.Combine(project.FinalPath, "C0001.MP4"), "实际文件确实落在预览后缀目录");
        Check((await File.ReadAllBytesAsync(original)).SequenceEqual(payload)
            && (await File.ReadAllBytesAsync(copied.Files.Single().Destination)).SequenceEqual(payload), "真实复制输出一致且原卡未变");
        Check(IngestResultPresentation.ActualDestination(copied, automatic) == project.FinalPath,
            "去整理目标来自批次实际目录，不回落到未加后缀的预览");
        IngestSession? loaded = await service.LoadLatestAsync();
        Check(loaded is not null && loaded.ExplicitDestination == project.FinalPath
            && IngestResultPresentation.ActualDestination(loaded, null) == project.FinalPath, "重载记录保留后缀目标");
        IngestSession conflict = await service.StartAsync(source, project.FinalPath, _ => { }, CancellationToken.None,
            project.ExplicitDestination, new IngestOptions(CopyAndSort: false));
        Check(conflict.Files.Single().State == IngestState.Conflict && conflict.Files.Single().CanRetry
            && !IngestResultPresentation.IsSuccessful(conflict), "真实同名冲突显示坏项并保留逐项重拷资格");
        await service.RetryAsync(conflict, conflict.Files.Single(), _ => { }, CancellationToken.None);
        Check(conflict.Files.Single().State == IngestState.Conflict
            && (await File.ReadAllBytesAsync(copied.Files.Single().Destination)).SequenceEqual(payload), "逐项重拷仍拒绝覆盖既有目标");

        string retrySource = Path.Combine(fixture, "retry-source");
        Directory.CreateDirectory(retrySource);
        await File.WriteAllBytesAsync(Path.Combine(retrySource, "retry.MP4"), payload);
        bool failNextRead = true;
        var retryService = new CardIngestService(destinationRoot, () => clock, _ => "stage3-retry-volume", path =>
        {
            if (failNextRead) { failNextRead = false; throw new IOException("夹具模拟一次读取失败"); }
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }, dataDirectory: Path.Combine(fixture, "retry-app-data"));
        var retryTarget = ProjectSuffixPath.Resolve(automatic, null, "重拷项目");
        IngestSession retry = await retryService.StartAsync(retrySource, retryTarget.FinalPath, _ => { }, CancellationToken.None,
            retryTarget.ExplicitDestination, new IngestOptions(CopyAndSort: false));
        Check(retry.Files.Single().CanRetry && !IngestResultPresentation.IsSuccessful(retry), "真实读取失败形成可重拷坏项");
        await retryService.RetryAsync(retry, retry.Files.Single(), _ => { }, CancellationToken.None);
        await retryService.VerifyAsync(retry, _ => { }, CancellationToken.None);
        Check(IngestResultPresentation.IsSuccessful(retry) && retry.Files.Single().Destination == Path.Combine(retryTarget.FinalPath, "retry.MP4"),
            "逐项重拷恢复成功并保持原批次后缀路径");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        IngestSession stopped = await service.StartAsync(source, selected.FinalPath, _ => { }, cancelled.Token,
            selected.ExplicitDestination, new IngestOptions(CopyAndSort: false));
        Check(stopped.Cancelled && !IngestResultPresentation.IsSuccessful(stopped), "真实取消不能显示完成");
        Console.WriteLine("FIXTURE " + fixture);
        Console.WriteLine("PASS_STAGE3_INGEST checks=" + _checks);
        return 0;
    }
}

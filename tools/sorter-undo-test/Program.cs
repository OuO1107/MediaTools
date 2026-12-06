#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaTools.Core.Platform;
using MediaTools.Core.Settings;
using MediaTools.Modules.Sorter;

namespace SorterUndoTest
{
    internal static class Program
    {
        // 已知向量，不从产品的哈希实现推导期望值。
        private const string AbcSha256 = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = true };
        private static readonly List<string> Output = new List<string>();
        private static readonly List<CaseResult> Results = new List<CaseResult>();

        private static int Main(string[] args)
        {
            string project = LocateProject();
            string evidenceBase = Path.Combine(project, "evidence");
            ToolOptions tools = new ToolOptions();
            for (int index = 0; index < args.Length; index += 2)
            {
                if (index + 1 >= args.Length) return Usage();
                switch (args[index])
                {
                    case "--evidence": evidenceBase = Path.GetFullPath(args[index + 1]); break;
                    case "--python": tools.PythonPath = Path.GetFullPath(args[index + 1]); break;
                    case "--ffprobe": tools.FfprobePath = Path.GetFullPath(args[index + 1]); break;
                    case "--ffmpeg": tools.FfmpegPath = Path.GetFullPath(args[index + 1]); break;
                    default: return Usage();
                }
            }
            RequireInsideProject(project, evidenceBase);
            string repository = System.IO.Directory.GetParent(project)?.Parent?.FullName
                ?? throw new InvalidOperationException("测试工程缺少仓库父目录。");
            string script = Path.Combine(repository, "src", "MediaTools.Modules", "Scripts", "sort_selected_folder_by_orientation.py");
            ToolStatus python = ToolLocator.LocatePython(tools, false);
            ToolStatus ffprobe = ToolLocator.LocateFfprobe(tools, false);
            ToolStatus ffmpeg = ToolLocator.LocateFfmpeg(tools, false);
            string evidence = Path.Combine(evidenceBase,
                DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(evidence);
            Emit("开始：" + DateTimeOffset.Now.ToString("O") + "；全部素材为新建合成文件。");
            Emit("证据目录：" + evidence);

            Run(evidence, "native-default-archive", c =>
            {
                string source = c.File("clip.png");
                SortResult sort = c.RunNative(false);
                Require(sort.Success && sort.Copied == 1, "原生整理必须新增一份分类副本。");
                string target = c.Category("clip.png");
                string archive = c.Archive("clip.png");
                Require(!File.Exists(source), "默认整理必须归置原件。");
                AssertFile(target); AssertFile(archive);
                JsonObject manifest = ReadManifest(c.Manifest);
                AssertProtocol(manifest, c.Manifest, c.Root, 2);
                Require(manifest["Entries"].Required()[0].Required()["Kind"].Required().GetValue<string>() == "Copy"
                    && manifest["Entries"].Required()[1].Required()["Kind"].Required().GetValue<string>() == "Archive", "默认记录必须为 Copy + Archive。");
                SortUndoResult undo = c.Undo();
                Require(undo.Success && undo.RestoredCount == 1, "默认撤销必须恢复一个原件。");
                AssertFile(source);
                Require(!File.Exists(target) && !File.Exists(archive), "本轮分类副本和归置件应消除。");
                Require(Directory.Exists(ParentDirectory(target)) && Directory.Exists(ParentDirectory(archive)), "不清理分类或归置目录。");
                Require(File.Exists(c.Manifest), "批次记录必须保留。");
            });

            Run(evidence, "native-retained-source-copy-only", c =>
            {
                string source = c.File("clip.png");
                SortResult sort = c.RunNative(true);
                Require(sort.Success, "快速模式开删除开关仍按旧语义执行。");
                AssertFile(source); AssertFile(c.Category("clip.png"));
                Require(ReadManifest(c.Manifest)["Entries"].Required().AsArray().Count == 1, "不得顺手让快速模式删除原件。");
                SortUndoResult undo = c.Undo();
                Require(undo.Success && undo.RestoredCount == 0, "源保留的逆操作只删除本轮副本。");
                AssertFile(source);
                Require(!File.Exists(c.Category("clip.png")), "本轮分类副本应删除。");
            });

            Run(evidence, "python-protocol-copy-delete-restore", c =>
            {
                string source = c.File("clip.bin");
                string target = Path.Combine(c.Root, "classified", "clip.bin");
                using (SortManifestSession session = SortManifestSession.Create(c.Root))
                {
                    c.Manifest = session.ManifestPath;
                    session.CopyFile(source, target);
                    JsonObject manifest = ReadManifest(c.Manifest);
                    JsonObject deletion = Entry(2, "Delete", source, target, "Pending");
                    manifest["Entries"].Required().AsArray().Add(deletion);
                    WriteManifest(c.Manifest, manifest);
                    File.Delete(source);
                    deletion["State"] = "Applied";
                    WriteManifest(c.Manifest, manifest);
                    session.Reload();
                    session.Finish(true);
                }
                AssertProtocol(ReadManifest(c.Manifest), c.Manifest, c.Root, 2);
                SortUndoResult undo = c.Undo();
                Require(undo.Success && undo.RestoredCount == 1, "Delete 逆操作必须先复制分类件恢复原件。");
                AssertFile(source);
                Require(!File.Exists(target), "Copy 逆操作最后清理本轮分类副本。");
            });

            Run(evidence, "existing-copy-archive-only", c =>
            {
                string source = c.File("clip.png");
                string target = c.FileRelative(c.Category("clip.png"), "abc");
                SortResult sort = c.RunNative(false);
                Require(sort.Success && sort.Copied == 0 && sort.Skipped == 1, "已有一致副本应跳过复制。");
                JsonArray entries = ReadManifest(c.Manifest)["Entries"].Required().AsArray();
                Require(entries.Count == 1 && entries[0].Required()["Kind"].Required().GetValue<string>() == "Archive", "已有副本不得登记为本轮 Copy。");
                Require(c.Undo().Success, "Archive-only 应能撤销。");
                AssertFile(source); AssertFile(target);
            });

            Run(evidence, "existing-copy-retained-never-deleted", c =>
            {
                c.File("clip.png"); c.FileRelative(c.Category("clip.png"), "abc");
                Require(c.RunNative(true).Success, "已有副本整理应完成。");
                Require(ReadManifest(c.Manifest)["Entries"].Required().AsArray().Count == 0, "没有新文件动作就不应伪造 Copy。");
                Require(c.Undo().Success, "空批次也应可重复安全结束。");
                AssertFile(Path.Combine(c.Root, "clip.png")); AssertFile(c.Category("clip.png"));
            });

            Run(evidence, "source-name-conflict-zero-moves", c =>
            {
                c.CopyAndArchive(); c.File("clip.bin", "xyz");
                c.AssertRejectedUnchanged();
            });
            Run(evidence, "same-content-source-conflict-zero-moves", c =>
            {
                c.CopyAndArchive(); c.File("clip.bin");
                c.AssertRejectedUnchanged();
            });
            Run(evidence, "missing-archive-zero-moves", c =>
            {
                c.CopyAndArchive(); File.Delete(c.GenericArchive);
                c.AssertRejectedUnchanged();
            });
            Run(evidence, "missing-classified-zero-moves", c =>
            {
                c.CopyAndArchive(); File.Delete(c.GenericTarget);
                c.AssertRejectedUnchanged();
                Require(!File.Exists(Path.Combine(c.Root, "clip.bin")), "全量预检失败不能先逆移 Archive。");
            });
            Run(evidence, "same-length-content-change-zero-moves", c =>
            {
                c.CopyAndArchive(); File.WriteAllText(c.GenericTarget, "xyz", new UTF8Encoding(false));
                c.AssertRejectedUnchanged();
            });
            Run(evidence, "archive-content-change-zero-moves", c =>
            {
                c.CopyAndArchive(); File.WriteAllText(c.GenericArchive, "xyz", new UTF8Encoding(false));
                c.AssertRejectedUnchanged();
            });
            Run(evidence, "retained-source-content-change-zero-moves", c =>
            {
                c.CopyOnly(); File.WriteAllText(Path.Combine(c.Root, "clip.bin"), "xyz", new UTF8Encoding(false));
                c.AssertRejectedUnchanged(); AssertFile(c.GenericTarget);
            });
            Run(evidence, "retained-source-missing-zero-moves", c =>
            {
                c.CopyOnly(); File.Delete(Path.Combine(c.Root, "clip.bin"));
                c.AssertRejectedUnchanged(); AssertFile(c.GenericTarget);
            });
            Run(evidence, "corrupt-json-zero-moves", c =>
            {
                c.CopyAndArchive(); File.WriteAllText(c.Manifest, "{破损", new UTF8Encoding(false));
                c.AssertRejectedUnchanged();
            });
            Run(evidence, "unknown-version-zero-moves", c => c.RejectEdited(m => m["SchemaVersion"] = 2));
            Run(evidence, "missing-property-zero-moves", c => c.RejectEdited(m => m.Remove("CreatedAt")));
            Run(evidence, "created-at-without-offset-zero-moves", c => c.RejectEdited(m => m["CreatedAt"] = "2026-11-27T04:00:00"));
            Run(evidence, "bad-entry-id-zero-moves", c => c.RejectEdited(m => m["Entries"].Required()[1].Required()["Id"] = 1));
            Run(evidence, "bad-hash-zero-moves", c => c.RejectEdited(m => m["Entries"].Required()[0].Required()["Sha256"] = AbcSha256.ToUpperInvariant()));
            Run(evidence, "unknown-kind-zero-moves", c => c.RejectEdited(m => m["Entries"].Required()[0].Required()["Kind"] = "Move"));
            Run(evidence, "forward-pending-zero-moves", c => c.RejectEdited(m => m["Entries"].Required()[1].Required()["State"] = "Pending"));
            Run(evidence, "undo-pending-zero-moves", c => c.RejectEdited(m =>
            {
                m["State"] = "UndoStopped"; m["Entries"].Required()[1].Required()["UndoState"] = "Pending";
            }));
            Run(evidence, "undo-progress-not-suffix-zero-moves", c => c.RejectEdited(m =>
            {
                m["State"] = "UndoStopped"; m["Entries"].Required()[0].Required()["UndoState"] = "Applied";
            }));
            Run(evidence, "duplicate-json-property-zero-moves", c =>
            {
                c.CopyAndArchive();
                string json = File.ReadAllText(c.Manifest);
                File.WriteAllText(c.Manifest, json.Replace("\"SchemaVersion\": 1", "\"SchemaVersion\": 1, \"SchemaVersion\": 1", StringComparison.Ordinal));
                c.AssertRejectedUnchanged();
            });
            Run(evidence, "manifest-root-location-mismatch", c => c.RejectEdited(m => m["Root"] = c.Directory("other-root")));
            Run(evidence, "entry-path-escape-zero-moves", c =>
            {
                string outside = Path.Combine(c.CaseDirectory, "outside.bin");
                File.WriteAllText(outside, "abc", new UTF8Encoding(false));
                c.RejectEdited(m => m["Entries"].Required()[0].Required()["Target"] = outside);
                AssertFile(outside);
            });
            Run(evidence, "entry-path-relative-zero-moves", c => c.RejectEdited(m => m["Entries"].Required()[0].Required()["Source"] = "clip.bin"));
            Run(evidence, "entry-in-manifest-storage-zero-moves", c => c.RejectEdited(m => m["Entries"].Required()[0].Required()["Target"] = Path.Combine(ParentDirectory(c.Manifest), "clip.bin")));
            Run(evidence, "reparse-directory-zero-moves", c =>
            {
                c.CopyAndArchive();
                string originalDirectory = ParentDirectory(c.GenericArchive);
                string saved = originalDirectory + "-saved";
                Directory.Move(originalDirectory, saved);
                string external = c.Directory("external-synthetic");
                File.WriteAllText(Path.Combine(external, "clip.bin"), "abc", new UTF8Encoding(false));
                // 没有创建符号链接权限时明确失败，不把跳过安全场景当作通过。
                Directory.CreateSymbolicLink(originalDirectory, external);
                c.AssertRejectedUnchanged();
                AssertFile(Path.Combine(saved, "clip.bin")); AssertFile(Path.Combine(external, "clip.bin"));
            });
            Run(evidence, "repeat-undo-no-file-or-manifest-change", c =>
            {
                c.CopyAndArchive(); Require(c.Undo().Success, "首次撤销应成功。");
                Dictionary<string, string> before = Snapshot(c.Root);
                string manifestBefore = File.ReadAllText(c.Manifest);
                SortUndoResult repeat = c.Undo();
                Require(repeat.Success && repeat.RestoredCount == 0, "重复撤销应为空操作。");
                AssertSame(before, Snapshot(c.Root));
                Require(manifestBefore == File.ReadAllText(c.Manifest), "重复撤销不得改记录。");
            });
            Run(evidence, "cross-date-groups", c =>
            {
                c.File("240101/nested/a.png"); c.File("240102/nested/b.png");
                SortResult sort = c.RunNative(false, 2);
                Require(sort.Success && sort.Copied == 2, "跨组原生整理应复制两项。");
                Require(ReadManifest(c.Manifest)["Entries"].Required().AsArray().Count == 4, "跨组应共享同一批次四个动作。");
                Require(c.Undo().Success, "跨组应能完整撤销。");
                AssertFile(Path.Combine(c.Root, "240101", "nested", "a.png"));
                AssertFile(Path.Combine(c.Root, "240102", "nested", "b.png"));
            });
            Run(evidence, "cross-date-late-conflict-full-preflight", c =>
            {
                c.File("240101/a.png"); c.File("240102/b.png"); c.RunNative(false, 2);
                c.File("240101/a.png", "xyz");
                c.AssertRejectedUnchanged();
                Require(!File.Exists(Path.Combine(c.Root, "240102", "b.png")), "另一组也不能抢先恢复。");
            });
            Run(evidence, "cancel-before-any-step-zero-moves", c =>
            {
                c.CopyAndArchive(); c.AssertRejectedUnchanged(() => true);
            });
            Run(evidence, "cancel-after-confirmed-archive-resume", c =>
            {
                c.CopyAndArchive();
                bool cancelled = false;
                SortUndoResult partial = c.Undo(message =>
                {
                    if (message.Contains("（Archive）", StringComparison.Ordinal)) cancelled = true;
                }, () => cancelled);
                Require(!partial.Success && partial.RestoredCount == 1, "取消应准确返回已恢复一个原件。");
                AssertFile(Path.Combine(c.Root, "clip.bin")); AssertFile(c.GenericTarget);
                JsonObject stopped = ReadManifest(c.Manifest);
                Require(stopped["State"].Required().GetValue<string>() == "UndoStopped"
                    && stopped["Entries"].Required()[1].Required()["UndoState"].Required().GetValue<string>() == "Applied"
                    && stopped["Entries"].Required()[0].Required()["UndoState"].Required().GetValue<string>() == "None", "取消只保留已确认后缀。");
                SortUndoResult resumed = c.Undo();
                Require(resumed.Success && resumed.RestoredCount == 0, "续做不重复恢复原件。");
                AssertFile(Path.Combine(c.Root, "clip.bin")); Require(!File.Exists(c.GenericTarget), "续做应清掉本轮副本。");
            });
            Run(evidence, "concurrent-content-change-stops-partial", c =>
            {
                c.CopyAndArchive();
                SortUndoResult partial = c.Undo(message =>
                {
                    if (message.Contains("（Archive）", StringComparison.Ordinal))
                        File.WriteAllText(c.GenericTarget, "xyz", new UTF8Encoding(false));
                });
                Require(!partial.Success && partial.RestoredCount == 1, "执行中变化应报告部分完成。");
                AssertFile(Path.Combine(c.Root, "clip.bin"));
                Require(File.ReadAllText(c.GenericTarget) == "xyz", "不能删除执行中被改过的副本。");
                File.WriteAllText(c.GenericTarget, "abc", new UTF8Encoding(false));
                Require(c.Undo().Success, "修复内容后只续做尚未执行的 Copy。");
            });
            Run(evidence, "exclusive-session-lock", c =>
            {
                string source = c.File("clip.bin");
                using (SortManifestSession session = SortManifestSession.Create(c.Root))
                {
                    c.Manifest = session.ManifestPath; session.CopyFile(source, c.GenericTarget); session.Finish(true);
                    c.AssertRejectedUnchanged();
                }
                Require(c.Undo().Success, "释放整理锁后才能撤销。");
            });
            Run(evidence, "interrupted-confirmed-actions-undoable", c =>
            {
                string source = c.File("clip.bin");
                using (SortManifestSession session = SortManifestSession.Create(c.Root))
                {
                    c.Manifest = session.ManifestPath; session.CopyFile(source, c.GenericTarget);
                    session.MoveOriginal(source, c.GenericArchive); session.Finish(false);
                }
                Require(ReadManifest(c.Manifest)["State"].Required().GetValue<string>() == "Interrupted", "取消/失败应保留 Interrupted。");
                Require(c.Undo().Success, "确认过的中断批次应能撤销。");
            });
            Run(evidence, "not-applied-action-is-not-undone", c =>
            {
                c.CopyOnly();
                JsonObject manifest = ReadManifest(c.Manifest);
                manifest["Entries"].Required().AsArray().Add(Entry(2, "Delete", Path.Combine(c.Root, "clip.bin"), c.GenericTarget, "NotApplied"));
                WriteManifest(c.Manifest, manifest);
                Require(c.Undo().Success, "明确 NotApplied 的动作不能伪造逆操作。");
                AssertFile(Path.Combine(c.Root, "clip.bin")); Require(!File.Exists(c.GenericTarget), "Copy 应正常撤销。");
            });
            Run(evidence, "native-cancel-exposes-manifest-before-enumeration", c =>
            {
                c.File("clip.png");
                SorterService service = new SorterService(); SorterOptions options = new SorterOptions();
                bool cancelled = false;
                try { service.Run(c.Root, options, null, null, null, null, () => true); }
                catch (OperationCanceledException) { cancelled = true; }
                c.Manifest = service.LastManifestPath;
                Require(cancelled && File.Exists(c.Manifest) && options.LastManifestPath == c.Manifest, "异常也必须立即拿到本次路径。");
                Require(ReadManifest(c.Manifest)["State"].Required().GetValue<string>() == "Interrupted", "枚举取消应落 Interrupted。");
                AssertFile(Path.Combine(c.Root, "clip.png"));
            });
            Run(evidence, "atomic-save-failure-not-swallowed", c =>
            {
                c.File("clip.png");
                SorterService service = new SorterService();
                FileStream? blocker = null; bool failed = false;
                try
                {
                    service.Run(c.Root, new SorterOptions(), null, null, null, message =>
                    {
                        if (blocker == null && message.StartsWith("识别分流：", StringComparison.Ordinal))
                            blocker = new FileStream(service.LastManifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    }, null);
                }
                catch (SortManifestException) { failed = true; }
                finally { blocker?.Dispose(); }
                c.Manifest = service.LastManifestPath;
                Require(failed, "Windows 共享句柄阻止原子替换时必须向外中断，不能被旧复制 catch 吞掉。");
                Require(ReadManifest(c.Manifest)["Entries"].Required().AsArray().Count == 0, "Pending 保存失败不能执行复制。");
                AssertFile(Path.Combine(c.Root, "clip.png")); Require(!File.Exists(c.Category("clip.png")), "保存失败必须零搬运。");
            });
            Run(evidence, "logging-error-does-not-mask-failure", c =>
            {
                c.CopyAndArchive(); c.File("clip.bin", "xyz");
                SortUndoResult result = c.Undo(_ => throw new InvalidOperationException("日志故意失败"));
                Require(!result.Success && result.Message.Contains("冲突", StringComparison.Ordinal)
                    && !result.Message.Contains("日志故意失败", StringComparison.Ordinal), "日志异常不能盖掉同名冲突。");
            });
            Run(evidence, "batch-directory-excluded-from-enumeration", c =>
            {
                c.File("clip.png"); c.File("_orientation_sort_batches/old-synthetic/secret.png");
                SortResult sort = c.RunNative(true);
                Require(sort.Success && sort.Copied == 1 && sort.Files.Count == 1, "不得枚举批次记录子目录中的素材后缀文件。");
                AssertFile(Path.Combine(c.Root, "_orientation_sort_batches", "old-synthetic", "secret.png"));
            });
            Run(evidence, "latest-missing-and-undone-never-fallback", c =>
            {
                c.CopyOnly(); string older = c.Manifest;
                Require(c.Undo().Success, "旧批次先撤销。");
                string latest;
                using (SortManifestSession session = SortManifestSession.Create(c.Root))
                {
                    latest = session.ManifestPath; session.Finish(true);
                }
                Directory.SetCreationTimeUtc(ParentDirectory(older), DateTime.UtcNow.AddMinutes(-5));
                Directory.SetCreationTimeUtc(ParentDirectory(latest), DateTime.UtcNow);
                Require(SortUndoService.FindLatestManifest(c.Root) == latest, "同秒最新批次不能按随机 GUID 猜顺序。");
                Require(new SortUndoService().Undo(latest, null, null).Success, "最新空批次应可标记已撤销。");
                Require(SortUndoService.FindLatestManifest(c.Root) == latest, "最近记录已撤销不能退到更早记录。");
                File.Delete(latest);
                Require(SortUndoService.FindLatestManifest(c.Root) == latest, "最近记录缺失不能回退旧记录。");
                SortUndoResult missing = new SortUndoService().Undo(latest, null, null);
                Require(!missing.Success, "最近记录缺失必须停止。");
                c.Manifest = older;
                Require(c.Undo().Success, "已撤销批次再次撤销应为空操作。");
            });

            Run(evidence, "python-cli-manifest-to-csharp-undo", c =>
            {
                RequireTool(python, "Python");
                string source = c.File("clip.png");
                ProcessOutput executed = Execute(c, python.Path, new[]
                {
                    "-I", script, c.Root, "--execute", "--orientation-mode", "fast", "--group-mode", "selected", "--workers", "1"
                });
                Require(executed.ExitCode == 0, "真实 Python CLI 必须成功：" + executed.Stderr);
                c.Manifest = ManifestFromResult(executed.Stdout);
                AssertProtocol(ReadManifest(c.Manifest), c.Manifest, c.Root, 2);
                Require(!File.Exists(source), "Python 默认整理应归置原件。");
                Require(c.Undo().Success, "Python 生成的真实记录必须能由 C# 完整撤销。");
                AssertFile(source);
                Require(!File.Exists(c.Category("clip.png")), "Python 本轮分类副本应撤除。");
            });
            Run(evidence, "python-cli-delete-video-to-csharp-undo", c =>
            {
                RequireTool(python, "Python"); RequireTool(ffprobe, "ffprobe"); RequireTool(ffmpeg, "ffmpeg");
                string source = CreateVideo(c, ffmpeg);
                string originalHash = Hash(source); long originalLength = new FileInfo(source).Length;
                ProcessOutput executed = Execute(c, python.Path, new[]
                {
                    "-I", script, c.Root, "--execute", "--orientation-mode", "fast", "--group-mode", "selected",
                    "--workers", "1", "--ffprobe", ffprobe.Path, "--delete-originals-after-verify"
                });
                Require(executed.ExitCode == 0, "真实 Python 删除管线必须成功：" + executed.Stderr);
                c.Manifest = ManifestFromResult(executed.Stdout);
                JsonObject manifest = ReadManifest(c.Manifest);
                AssertProtocol(manifest, c.Manifest, c.Root, 2, originalHash, originalLength);
                Require(manifest["Entries"].Required()[1].Required()["Kind"].Required().GetValue<string>() == "Delete" && !File.Exists(source), "真实视频应产生 Copy + Delete。");
                Require(c.Undo().Success && Hash(source) == originalHash, "C# 必须从 Python 分类件无损恢复被删视频。");
                c.Details["OriginalVideoSha256"] = originalHash;
                c.Details["RestoredVideoSha256"] = Hash(source);
            });
            Run(evidence, "csharp-lock-blocks-python-lock", c =>
            {
                RequireTool(python, "Python");
                using (SortManifestSession session = SortManifestSession.Create(c.Root))
                {
                    c.Manifest = session.ManifestPath;
                    ProbePythonLock(c, python, script, c.Manifest + ".lock", true);
                    session.Finish(false);
                }
            });
            Run(evidence, "native-run-blocks-python-writer", c =>
            {
                RequireTool(python, "Python"); c.File("clip.png");
                SorterService service = new SorterService();
                bool probed = false;
                SortResult sort = service.Run(c.Root, new SorterOptions { OrientationMode = 0, GroupMode = 1 }, null, null, null, message =>
                {
                    if (probed || !message.StartsWith("识别分流：", StringComparison.Ordinal)) return;
                    c.Manifest = service.LastManifestPath;
                    string code = "import sys\nfrom pathlib import Path\nsys.path.insert(0,sys.argv[1])\nfrom sort_manifest import SortManifest\n"
                        + "try:\n manifest=SortManifest(Path(sys.argv[2]),Path(sys.argv[3]))\nexcept OSError:\n print('WRITER_BLOCKED',flush=True)\n raise SystemExit(23)\n"
                        + "manifest.close()\nprint('WRITER_ACQUIRED',flush=True)\n";
                    ProcessOutput attempt = Execute(c, python.Path,
                        new[] { "-I", "-B", "-c", code, ParentDirectory(script), c.Root, c.Manifest });
                    Require(attempt.ExitCode == 23 && attempt.Stdout.Contains("WRITER_BLOCKED", StringComparison.Ordinal),
                        "Native 持 writer 期间，真实 Python --manifest 写者必须立即被拒绝。");
                    probed = true;
                }, null);
                c.Manifest = service.LastManifestPath;
                Require(probed && sort.Success && sort.Copied == 1, "必须真实走过 Native 写者互斥探测及文件动作。");
                AssertProtocol(ReadManifest(c.Manifest), c.Manifest, c.Root, 2);
                Require(c.Undo().Success, "互斥探测不能破坏 Native 整理或撤销。");
            });
            Run(evidence, "python-lock-blocks-csharp-undo", c =>
            {
                RequireTool(python, "Python"); c.CopyOnly();
                string code = "import sys\nfrom pathlib import Path\nsys.path.insert(0,sys.argv[1])\nfrom sort_manifest import ManifestFileLock\n"
                    + "lock=ManifestFileLock(Path(sys.argv[2]))\nprint('LOCKED',flush=True)\nsys.stdin.readline()\nlock.close()\n";
                using (Process holder = StartProcess(python.Path, c.CaseDirectory,
                    new[] { "-I", "-c", code, ParentDirectory(script), c.Manifest + ".lock" }))
                {
                    try
                    {
                        System.Threading.Tasks.Task<string?> ready = holder.StandardOutput.ReadLineAsync();
                        Require(ready.Wait(TimeSpan.FromSeconds(15)) && ready.Result == "LOCKED", "Python 必须真实取得锁后再调用 C#。");
                        c.AssertRejectedUnchanged();
                    }
                    finally
                    {
                        if (!holder.HasExited) { holder.StandardInput.WriteLine(); holder.StandardInput.Close(); }
                        if (!holder.WaitForExit(15000)) { holder.Kill(true); holder.WaitForExit(); }
                        c.Details["PythonLockExitCode"] = holder.ExitCode;
                        c.Details["PythonLockStderr"] = holder.StandardError.ReadToEnd();
                    }
                    Require(holder.ExitCode == 0, "Python 锁持有程序必须正常退出。");
                }
                Require(c.Undo().Success, "Python 释放锁后 C# 撤销应成功。");
            });
            Run(evidence, "python-writer-blocks-csharp-undo", c =>
            {
                RequireTool(python, "Python"); c.CopyOnly();
                using (PythonLockHolder holder = new PythonLockHolder(c, python, script, c.Manifest + ".writer.lock", false))
                {
                    // 不持主锁，确保拒绝来自 writer，而不是被旧主锁测试提前挡住。
                    ProbePythonLock(c, python, script, c.Manifest + ".lock", false);
                    c.AssertRejectedUnchanged();
                    Require(c.Details["LastUndo"] is SortUndoResult rejected
                        && rejected.Message.Contains(".writer.lock", StringComparison.Ordinal), "撤销必须在读取清单前被 writer 拒绝。");
                }
                Require(c.Undo().Success, "Python 释放 writer 后应可完整撤销。");
            });
            Run(evidence, "undo-holds-writer-through-preflight-and-actions", c =>
            {
                RequireTool(python, "Python"); c.CopyAndArchive();
                bool beforePreflight = false, betweenActions = false;
                SortUndoResult undo = c.Undo(message =>
                {
                    if (!message.Contains("（Archive）", StringComparison.Ordinal)) return;
                    ProbePythonLock(c, python, script, c.Manifest + ".writer.lock", true);
                    betweenActions = true;
                }, () =>
                {
                    if (!beforePreflight)
                    {
                        ProbePythonLock(c, python, script, c.Manifest + ".writer.lock", true);
                        beforePreflight = true;
                    }
                    return false;
                });
                Require(undo.Success && beforePreflight && betweenActions, "writer 必须覆盖整批预检和逆动作间隙，而非只覆盖 Save。");
                ProbePythonLock(c, python, script, c.Manifest + ".writer.lock", false);
            });
            Run(evidence, "accurate-service-real-python-cli", c =>
            {
                RequireTool(python, "Python"); RequireTool(ffprobe, "ffprobe"); RequireTool(ffmpeg, "ffmpeg");
                c.File("clip.png"); CreateVideo(c, ffmpeg);
                Dictionary<string, string> before = Snapshot(c.Root);
                List<string> logs = new List<string>();
                SorterService service = new SorterService();
                SorterOptions options = new SorterOptions { OrientationMode = 1, GroupMode = 1, Workers = 1, AccurateSamples = 3 };
                bool beforeLaunch = false;
                SortResult sort = service.Run(c.Root, options, python, ffprobe, null, message =>
                {
                    logs.Add(message); Emit("  " + message);
                    if (!message.StartsWith("启动 Python 准确模式：", StringComparison.Ordinal)) return;
                    c.Manifest = service.LastManifestPath;
                    ProbePythonLock(c, python, script, c.Manifest + ".lock", true);
                    ProbePythonLock(c, python, script, c.Manifest + ".writer.lock", true);
                    beforeLaunch = true;
                }, null);
                c.Manifest = service.LastManifestPath;
                c.Details["AccurateLogs"] = logs; c.Details["IdentifyPythonLaunches"] = service.LastPythonLaunchAttempts;
                Require(sort.Success && sort.ManifestPath == c.Manifest && options.LastManifestPath == c.Manifest, "准确 Run 必须真实成功且索引一致。");
                Require(service.LastPythonLaunchAttempts > 0 && logs.Any(line => line.StartsWith("启动 Python 准确模式：", StringComparison.Ordinal)), "不能把原生回落冒充准确 CLI 互操作。");
                Require(beforeLaunch && sort.Copied >= 1, "交棒前父进程必须持双锁；交棒后真实准确 CLI 至少应整理合成图片。");
                ProbePythonLock(c, python, script, c.Manifest + ".writer.lock", false);
                ProbePythonLock(c, python, script, c.Manifest + ".lock", false);
                Require(c.Undo().Success, "准确 Run 的合成素材应能由公共撤销服务还原。");
                AssertSame(before, Snapshot(c.Root));
            });

            Run(evidence, "accurate-start-failure-reclaims-writer", c =>
            {
                RequireTool(ffprobe, "ffprobe"); c.File("clip.png");
                Dictionary<string, string> before = Snapshot(c.Root);
                SorterService service = new SorterService();
                ToolStatus missingPython = new ToolStatus { Found = true, Path = Path.Combine(c.CaseDirectory, "missing-python.exe") };
                Exception? failure = null;
                try
                {
                    service.Run(c.Root, new SorterOptions { OrientationMode = 1, GroupMode = 1 }, missingPython,
                        ffprobe, null, message => Emit("  " + message), null);
                }
                catch (Exception ex) { failure = ex; }
                c.Manifest = service.LastManifestPath;
                c.Details["ExpectedStartFailure"] = failure?.ToString();
                Require(failure != null && File.Exists(c.Manifest), "必须真实触发 Process.Start 失败，保留本次记录。");
                JsonObject manifest = ReadManifest(c.Manifest);
                Require(manifest["State"].Required().GetValue<string>() == "Interrupted" && manifest["Entries"].Required().AsArray().Count == 0,
                    "启动失败必须重取 writer，允许原有外层补记 Interrupted。");
                AssertSame(before, Snapshot(c.Root));
                RequireTool(python, "Python");
                ProbePythonLock(c, python, script, c.Manifest + ".writer.lock", false);
                Require(c.Undo().Success, "启动失败不能遗留主锁或 writer。");
            });
            Run(evidence, "accurate-writer-reacquire-failure-seals-catch-finish", c =>
            {
                RequireTool(python, "Python"); RequireTool(ffprobe, "ffprobe"); c.File("clip.png");
                SorterService service = new SorterService();
                List<string> logs = new List<string>();
                PythonLockHolder? holder = null;
                Exception? failure = null, observerFailure = null;
                string? persisted = null;
                try
                {
                    try
                    {
                        service.Run(c.Root, new SorterOptions { OrientationMode = 1, GroupMode = 1, Workers = 1 },
                            python, ffprobe, null, message =>
                            {
                                logs.Add(message);
                                if (holder != null || observerFailure != null || !message.StartsWith("Root: ", StringComparison.Ordinal)) return;
                                try
                                {
                                    c.Manifest = service.LastManifestPath;
                                    // 回调属于真实 Python stdout；等它释放 writer 后由第三个真实进程占住。
                                    // WaitForExit 会等此回调返回，所以父进程重取 writer 前占锁已经确定。
                                    holder = new PythonLockHolder(c, python, script, c.Manifest + ".writer.lock", true);
                                    persisted = File.ReadAllText(c.Manifest);
                                    c.Details["ManifestBeforeReacquireSha256"] = Hash(c.Manifest);
                                    ProbePythonLock(c, python, script, c.Manifest + ".lock", true);
                                }
                                catch (Exception ex) { observerFailure = ex; }
                            }, null);
                    }
                    catch (Exception ex) { failure = ex; }
                    c.Manifest = service.LastManifestPath;
                    c.Details["ExpectedReacquireFailure"] = failure?.ToString();
                    c.Details["ObserverFailure"] = observerFailure?.ToString();
                    c.Details["AccurateLogs"] = logs;
                    Require(observerFailure == null && holder != null && persisted != null,
                        "必须真实完成子进程交棒，并在父进程重取前取得 writer；回调错误不能冒充产品拒绝。");
                    Require(failure is SortManifestException && failure.Message.Contains("永久封闭", StringComparison.Ordinal),
                        "writer 冲突必须立即失败并永久封闭会话，不能排队或假报成功。");
                    Require(logs.Any(line => line.Contains("中断状态也未能保存：写者锁已失去，本会话已永久封闭", StringComparison.Ordinal)),
                        "外层 catch 的 Finish(false) 必须被永久封闭门禁拒绝。");
                    c.Details["ManifestAfterCatchSha256"] = Hash(c.Manifest);
                    Require(File.ReadAllText(c.Manifest) == persisted, "重取失败及 catch 补记不能覆盖 Python 已落盘记录。");
                    JsonObject completed = ReadManifest(c.Manifest);
                    Require(completed["State"].Required().GetValue<string>() == "Completed" && completed["Entries"].Required().AsArray().Count == 2,
                        "必须保留真实子进程的 Copy + Archive，而不是只验证空记录拒绝。");
                }
                finally { holder?.Dispose(); }
                Require(File.ReadAllText(c.Manifest) == persisted, "writer 释放也不能令封闭会话补写旧状态。");
                ProbePythonLock(c, python, script, c.Manifest + ".writer.lock", false);
                Require(c.Undo().Success, "封闭会话退出后，应由新的公共撤销服务读取真实记录并安全恢复。");
                AssertFile(Path.Combine(c.Root, "clip.png"));
            });

            int failures = Results.Count(r => !r.Success);
            Emit("结束：" + DateTimeOffset.Now.ToString("O") + "；通过 " + (Results.Count - failures) + " / " + Results.Count + "。失败 " + failures + "。");
            File.WriteAllText(Path.Combine(evidence, "results.json"), JsonSerializer.Serialize(new
            {
                SchemaVersion = 1, GeneratedAt = DateTimeOffset.Now, EvidenceDirectory = evidence,
                Command = Environment.CommandLine, Passed = Results.Count - failures, Failed = failures, Cases = Results
            }, JsonOptions), new UTF8Encoding(false));
            File.WriteAllLines(Path.Combine(evidence, "command-output.log"), Output, new UTF8Encoding(false));
            return failures == 0 ? 0 : 1;
        }

        private static void Run(string evidence, string name, Action<CaseContext> action)
        {
            CaseContext context = new CaseContext(Path.Combine(evidence, "cases", name));
            CaseResult result = new CaseResult { Name = name, Root = context.Root, StartedAt = DateTimeOffset.Now };
            Stopwatch timer = Stopwatch.StartNew();
            try
            {
                action(context); result.Success = true; result.Message = "通过";
            }
            catch (Exception ex) { result.Message = ex.ToString(); }
            result.ManifestPath = context.Manifest;
            result.ElapsedMilliseconds = timer.Elapsed.TotalMilliseconds;
            result.Details = context.Details;
            Results.Add(result);
            Emit((result.Success ? "通过 " : "失败 ") + name + "：" + result.Message);
        }

        private static int Usage()
        {
            Console.Error.WriteLine("用法：SorterUndoTest [--evidence 工程内证据目录] [--python 解释器绝对路径] [--ffprobe 工具绝对路径] [--ffmpeg 工具绝对路径]");
            return 2;
        }

        private static void RequireTool(ToolStatus tool, string name)
        {
            Require(tool != null && tool.Found && File.Exists(tool.Path), "真实互操作场景缺少 " + name + "；请通过对应参数指定，不允许用跳过冒充通过。");
        }

        private static Process StartProcess(string executable, string directory, IEnumerable<string> args)
        {
            ProcessStartInfo start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                StandardInputEncoding = new UTF8Encoding(false)
            };
            foreach (string argument in args) start.ArgumentList.Add(argument);
            return Process.Start(start) ?? throw new InvalidOperationException("进程未能启动：" + executable);
        }

        private static ProcessOutput Execute(CaseContext context, string executable, IEnumerable<string> args)
        {
            string[] arguments = args.ToArray();
            Emit("  执行真实工具：" + executable + " " + string.Join(" ", arguments));
            using (Process process = StartProcess(executable, context.CaseDirectory, arguments))
            {
                System.Threading.Tasks.Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                System.Threading.Tasks.Task<string> stderr = process.StandardError.ReadToEndAsync();
                process.StandardInput.Close();
                bool exited = process.WaitForExit(120000);
                if (!exited) { process.Kill(true); process.WaitForExit(); }
                ProcessOutput result = new ProcessOutput
                {
                    ExitCode = process.ExitCode, Stdout = stdout.GetAwaiter().GetResult(), Stderr = stderr.GetAwaiter().GetResult()
                };
                if (!context.Details.TryGetValue("Processes", out object? existing))
                    context.Details["Processes"] = existing = new List<object>();
                if (existing is not List<object> processes) throw new InvalidOperationException("进程证据列表无效。");
                processes.Add(new { Executable = executable, Arguments = arguments, TimedOut = !exited, result.ExitCode, result.Stdout, result.Stderr });
                Emit("  退出码：" + result.ExitCode + "；stdout：" + result.Stdout + "；stderr：" + result.Stderr);
                Require(exited, "真实工具超过 120 秒，已停止；详见进程输出证据。");
                return result;
            }
        }

        private static void ProbePythonLock(CaseContext context, ToolStatus python, string script, string path, bool expectedLocked)
        {
            string code = "import sys\nfrom pathlib import Path\nsys.path.insert(0,sys.argv[1])\nfrom sort_manifest import ManifestFileLock\n"
                + "try:\n lock=ManifestFileLock(Path(sys.argv[2]))\nexcept OSError:\n print('LOCK_BLOCKED',flush=True)\n raise SystemExit(23)\n"
                + "lock.close()\nprint('LOCK_ACQUIRED',flush=True)\n";
            ProcessOutput result = Execute(context, python.Path, new[] { "-I", "-B", "-c", code, ParentDirectory(script), path });
            Require(result.ExitCode == (expectedLocked ? 23 : 0)
                && result.Stdout.Contains(expectedLocked ? "LOCK_BLOCKED" : "LOCK_ACQUIRED", StringComparison.Ordinal),
                "真实 Python 锁探测与预期不符：" + path + "；预期占用=" + expectedLocked);
        }

        private sealed class PythonLockHolder : IDisposable
        {
            private readonly CaseContext _context;
            private readonly Process _process;
            private readonly System.Threading.Tasks.Task<string> _stderr;
            private readonly string[] _arguments;
            private readonly DateTimeOffset _startedAt = DateTimeOffset.Now;
            private bool _disposed;

            internal PythonLockHolder(CaseContext context, ToolStatus python, string script, string path, bool waitForRelease)
            {
                _context = context;
                // 只有测试竞争者轮询等待；产品 C#/Python 遇到 writer 冲突必须立即失败。
                string code = "import sys,time\nfrom pathlib import Path\nsys.path.insert(0,sys.argv[1])\nfrom sort_manifest import ManifestFileLock\n"
                    + "deadline=time.monotonic()+15\nwhile True:\n try:\n  lock=ManifestFileLock(Path(sys.argv[2]))\n  break\n"
                    + " except OSError:\n  if sys.argv[3]!='wait' or time.monotonic()>=deadline:\n   raise\n  time.sleep(0.01)\n"
                    + "print('LOCKED',flush=True)\nsys.stdin.readline()\nlock.close()\nprint('RELEASED',flush=True)\n";
                _arguments = new[] { "-I", "-B", "-c", code, ParentDirectory(script), path, waitForRelease ? "wait" : "once" };
                _process = StartProcess(python.Path, context.CaseDirectory, _arguments);
                _stderr = _process.StandardError.ReadToEndAsync();
                try
                {
                    System.Threading.Tasks.Task<string?> ready = _process.StandardOutput.ReadLineAsync();
                    Require(ready.Wait(TimeSpan.FromSeconds(20)) && ready.Result == "LOCKED", "真实 Python 写者必须确认持锁后才能继续。");
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                try
                {
                    if (!_process.HasExited) _process.StandardInput.WriteLine();
                    _process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // 子进程可能已先行退出并关闭 stdin；仍须等待退出并保留 stderr/退出码证据。
                }
                bool exited = _process.WaitForExit(15000);
                if (!exited) { _process.Kill(true); _process.WaitForExit(); }
                string stdout = _process.StandardOutput.ReadToEnd();
                string stderr = _stderr.GetAwaiter().GetResult();
                int exitCode = _process.ExitCode;
                _process.Dispose();
                if (!_context.Details.TryGetValue("PythonLockHolders", out object? existing))
                    _context.Details["PythonLockHolders"] = existing = new List<object>();
                if (existing is not List<object> holders) throw new InvalidOperationException("持锁进程证据列表无效。");
                holders.Add(new
                {
                    StartedAt = _startedAt, EndedAt = DateTimeOffset.Now, Arguments = _arguments,
                    TimedOut = !exited, ExitCode = exitCode, RemainingStdout = stdout, Stderr = stderr
                });
                Require(exited && exitCode == 0, "真实 Python 持锁进程未正常退出：" + stderr);
            }
        }

        private static string ManifestFromResult(string stdout)
        {
            string? line = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault(value => value.StartsWith("RESULT:", StringComparison.Ordinal));
            if (line == null) throw new InvalidOperationException("Python CLI 未返回 RESULT，不能猜测或回退旧批次。");
            string path = JsonNode.Parse(line.Substring(7)).Required()["manifest_path"].Required().GetValue<string>();
            Require(Path.IsPathFullyQualified(path) && File.Exists(path), "Python RESULT 必须返回本次真实记录。");
            return path;
        }

        private static string CreateVideo(CaseContext context, ToolStatus ffmpeg)
        {
            string path = Path.Combine(context.Root, "synthetic.mp4");
            ProcessOutput created = Execute(context, ffmpeg.Path, new[]
            {
                "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=blue:s=64x32:r=1:d=1",
                "-an", "-c:v", "mpeg4", "-pix_fmt", "yuv420p", "-n", path
            });
            Require(created.ExitCode == 0 && File.Exists(path) && new FileInfo(path).Length > 0, "必须用真实 ffmpeg 创建可探测的合成视频。");
            return path;
        }

        private sealed class ProcessOutput
        {
            public int ExitCode { get; set; }
            public string Stdout { get; set; } = string.Empty;
            public string Stderr { get; set; } = string.Empty;
        }

        private static string ParentDirectory(string path)
        {
            return Path.GetDirectoryName(path) ?? throw new InvalidOperationException("路径缺少父目录：" + path);
        }

        private static string LocateProject()
        {
            for (DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "SorterUndoTest.csproj"))) return dir.FullName;
            throw new InvalidOperationException("找不到 sorter-undo-test 工程目录，不允许在未知位置创建测试文件。");
        }

        private static void RequireInsideProject(string project, string path)
        {
            string relative = Path.GetRelativePath(project, path);
            if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
                throw new InvalidOperationException("证据目录必须位于 tools/sorter-undo-test 内，不允许操作真实素材。");
            for (string? current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
                if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("证据目录不能经过重解析点。");
        }

        private static void Emit(string text) { Output.Add(text); Console.WriteLine(text); }
        private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
        private static string Hash(string path)
        {
            using (FileStream input = File.OpenRead(path)) return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
        }
        private static void AssertFile(string path)
        {
            Require(File.Exists(path) && new FileInfo(path).Length == 3 && Hash(path) == AbcSha256, "文件内容不等于已知 abc 向量：" + path);
        }
        private static JsonNode Required(this JsonNode? node)
        {
            return node ?? throw new InvalidOperationException("必需的 JSON 节点缺失或为 null。");
        }
        private static JsonObject ReadManifest(string path) { return JsonNode.Parse(File.ReadAllText(path)).Required().AsObject(); }
        private static JsonObject Entry(int id, string kind, string source, string target, string state)
        {
            return new JsonObject
            {
                ["Id"] = id, ["Kind"] = kind, ["Source"] = source, ["Target"] = target,
                ["Sha256"] = AbcSha256, ["Length"] = 3L, ["State"] = state, ["UndoState"] = "None"
            };
        }
        private static void WriteManifest(string path, JsonObject manifest)
        {
            // 模拟另一协议参与方的写入，不引用产品内部模型或存储实现。
            string temporary = path + ".test-tmp-" + Guid.NewGuid().ToString("N");
            using (FileStream stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(manifest.ToJsonString(JsonOptions));
                stream.Write(bytes); stream.Flush(true);
            }
            File.Replace(temporary, path, null);
        }
        private static void AssertProtocol(JsonObject manifest, string path, string root, int count,
            string expectedHash = AbcSha256, long expectedLength = 3)
        {
            Require(manifest.Select(p => p.Key).OrderBy(p => p, StringComparer.Ordinal).SequenceEqual(
                new[] { "CreatedAt", "Entries", "Root", "RunId", "SchemaVersion", "State" }), "manifest 必须使用准确 PascalCase 属性。");
            Require(manifest["SchemaVersion"].Required().GetValue<int>() == 1, "SchemaVersion 必须为 1。");
            string id = manifest["RunId"].Required().GetValue<string>();
            Require(Guid.TryParseExact(id, "N", out _) && Path.GetFileName(ParentDirectory(path)).EndsWith("-" + id, StringComparison.Ordinal), "RunId 必须对应批次目录。");
            Require(manifest["Root"].Required().GetValue<string>() == root && Path.IsPathFullyQualified(root), "Root 必须为本次绝对根目录。");
            Require(DateTimeOffset.TryParse(manifest["CreatedAt"].Required().GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.None, out _), "CreatedAt 必须是带时区时间。");
            JsonArray entries = manifest["Entries"].Required().AsArray(); Require(entries.Count == count, "记录条目数不匹配。");
            for (int i = 0; i < entries.Count; i++)
            {
                JsonObject entry = entries[i].Required().AsObject();
                Require(entry.Select(p => p.Key).OrderBy(p => p, StringComparer.Ordinal).SequenceEqual(
                    new[] { "Id", "Kind", "Length", "Sha256", "Source", "State", "Target", "UndoState" }), "Entry 属性必须准确。");
                Require(entry["Id"].Required().GetValue<int>() == i + 1 && entry["Length"].Required().GetValue<long>() == expectedLength
                    && entry["Sha256"].Required().GetValue<string>() == expectedHash && entry["State"].Required().GetValue<string>() == "Applied"
                    && entry["UndoState"].Required().GetValue<string>() == "None", "Entry 必须递增并准确记录哈希与状态。");
                Require(Path.IsPathFullyQualified(entry["Source"].Required().GetValue<string>()) && Path.IsPathFullyQualified(entry["Target"].Required().GetValue<string>()), "Entry 路径必须绝对。");
            }
        }
        private static Dictionary<string, string> Snapshot(string root)
        {
            Dictionary<string, string> files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            EnumerationOptions options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
            foreach (string path in System.IO.Directory.EnumerateFiles(root, "*", options))
            {
                string relative = Path.GetRelativePath(root, path);
                if (relative.StartsWith("_orientation_sort_batches" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || relative.StartsWith("_orientation_sort_reports" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                files.Add(relative, Hash(path));
            }
            return files;
        }
        private static void AssertSame(Dictionary<string, string> before, Dictionary<string, string> after)
        {
            Require(before.Count == after.Count && before.All(p => after.TryGetValue(p.Key, out string? hash) && p.Value == hash), "拒绝/空操作前后文件路径与 SHA-256 必须完全一致。");
        }

        private sealed class CaseContext
        {
            internal string CaseDirectory { get; }
            internal string Root { get; }
            internal string Manifest { get; set; } = string.Empty;
            internal string GenericTarget => Path.Combine(Root, "classified", "clip.bin");
            internal string GenericArchive => Path.Combine(Root, "archive", "clip.bin");
            internal Dictionary<string, object?> Details { get; } = new Dictionary<string, object?>();
            internal CaseContext(string directory)
            {
                CaseDirectory = directory; Root = Path.Combine(directory, "media"); System.IO.Directory.CreateDirectory(Root);
            }
            internal string Directory(string relative)
            {
                string path = Path.Combine(CaseDirectory, relative); System.IO.Directory.CreateDirectory(path); return path;
            }
            internal string File(string relative, string content = "abc") { return FileRelative(Path.Combine(Root, relative), content); }
            internal string FileRelative(string absolute, string content)
            {
                System.IO.Directory.CreateDirectory(ParentDirectory(absolute));
                System.IO.File.WriteAllText(absolute, content, new UTF8Encoding(false));
                return absolute;
            }
            internal string Category(string relative) { return Path.Combine(Root, "mediapng", relative); }
            internal string Archive(string relative) { return Path.Combine(Root, "media原素材", relative); }
            internal SortResult RunNative(bool retained, int groupMode = 1)
            {
                SorterService service = new SorterService();
                SorterOptions options = new SorterOptions { OrientationMode = 0, GroupMode = groupMode, DeleteOriginalsAfterVerify = retained };
                SortResult result = service.Run(Root, options, null, null, null, message => Emit("  " + message), null);
                Manifest = result.ManifestPath;
                Require(Manifest == service.LastManifestPath && Manifest == options.LastManifestPath, "结果、服务、设置索引必须指向同一批次。");
                Details["SortMessage"] = result.Message;
                return result;
            }
            internal void CopyOnly()
            {
                string source = File("clip.bin");
                using (SortManifestSession session = SortManifestSession.Create(Root))
                {
                    Manifest = session.ManifestPath; session.CopyFile(source, GenericTarget); session.Finish(true);
                }
            }
            internal void CopyAndArchive()
            {
                string source = File("clip.bin");
                using (SortManifestSession session = SortManifestSession.Create(Root))
                {
                    Manifest = session.ManifestPath; session.CopyFile(source, GenericTarget);
                    session.MoveOriginal(source, GenericArchive); session.Finish(true);
                }
            }
            internal SortUndoResult Undo(Action<string>? observer = null, Func<bool>? cancelled = null)
            {
                SortUndoResult result = new SortUndoService().Undo(Manifest, message =>
                {
                    Emit("  " + message); observer?.Invoke(message);
                }, cancelled);
                Details["LastUndo"] = result;
                return result;
            }
            internal void AssertRejectedUnchanged(Func<bool>? cancelled = null)
            {
                Dictionary<string, string> before = Snapshot(Root);
                string manifestBefore = System.IO.File.ReadAllText(Manifest);
                SortUndoResult result = Undo(null, cancelled);
                Require(!result.Success && result.RestoredCount == 0, "预检拒绝必须恢复零件。");
                Dictionary<string, string> after = Snapshot(Root); AssertSame(before, after);
                Require(manifestBefore == System.IO.File.ReadAllText(Manifest), "预检拒绝不得改记录内容。");
                Details["BeforeSha256"] = before; Details["AfterSha256"] = after;
            }
            internal void RejectEdited(Action<JsonObject> edit)
            {
                CopyAndArchive(); JsonObject manifest = ReadManifest(Manifest); edit(manifest); WriteManifest(Manifest, manifest);
                AssertRejectedUnchanged();
            }
        }

        private sealed class CaseResult
        {
            public string Name { get; set; } = string.Empty;
            public bool Success { get; set; }
            public string Message { get; set; } = string.Empty;
            public string Root { get; set; } = string.Empty;
            public string ManifestPath { get; set; } = string.Empty;
            public DateTimeOffset StartedAt { get; set; }
            public double ElapsedMilliseconds { get; set; }
            public Dictionary<string, object?> Details { get; set; } = new Dictionary<string, object?>();
        }
    }
}

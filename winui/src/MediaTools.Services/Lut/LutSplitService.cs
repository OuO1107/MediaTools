#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using MediaTools.Services.Lut;
using MediaTools.Services.Ingest;
using Microsoft.Win32.SafeHandles;

namespace MediaTools.Modules.Lut
{
    public sealed record LutSplitRequest(
        string Action,
        string InputPath,
        string OutputPath = "",
        string Mode = "color",
        int ColorStrength = 100,
        int LightStrength = 100,
        int Protect = 0,
        bool SlogConservative = false,
        string ImagePath = "",
        bool Overwrite = false,
        LutExportOptions? ExportOptions = null);

    public sealed class LutSplitResult
    {
        public bool Success { get; init; }
        public bool Cancelled { get; init; }
        public string Message { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public int Size { get; init; }
        public int SourceSize { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public IReadOnlyList<string> Outputs { get; init; } = Array.Empty<string>();
        public IReadOnlyList<LutResampleVerification> Verifications { get; init; } = Array.Empty<LutResampleVerification>();
        public string Details { get; init; } = string.Empty;
    }

    /// <summary>LUT 本体服务与页面共用的进度事件。</summary>
    public struct LutProgress
    {
        public int Percent;
        public string Message;
    }

    public sealed record LutPreviewBatchInput(string ImagePath, string OutputDirectory);

    public sealed record LutPreviewBatchItemResult(
        int Index, bool Ok, bool Published, string? Error, int Width, int Height);

    public sealed record LutPreviewBatchResult(
        bool Success, bool Cancelled, bool TimedOut, string Message,
        IReadOnlyList<LutPreviewBatchItemResult> Items, double ElapsedMs);

    /// <summary>原生 C# LUT 解析、分离、导出和静态预览。</summary>
    public sealed class LutSplitService
    {
        private static readonly string[] Modes = { "color", "light", "original", "rebuild" };

        public LutSplitResult Run(LutSplitRequest request,
            Action<LutProgress>? progress = null, Func<bool>? isCancelled = null)
        {
            var lines = new Queue<string>();
            var timer = Stopwatch.StartNew();
            string? stagingDirectory = null;
            var staged = new List<string>();
            var owned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            void Log(string line)
            {
                string stamp = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
                lines.Enqueue(stamp + " " + (line.Length <= 2048 ? line : line.Substring(0, 2048) + "…"));
                while (lines.Count > 80) lines.Dequeue();
            }
            void Check()
            {
                if (isCancelled?.Invoke() == true) throw new OperationCanceledException("已取消 LUT 处理。");
                if (timer.Elapsed > TimeSpan.FromMinutes(5)) throw new TimeoutException("LUT 处理超过 5 分钟，已停止处理。");
            }
            int GetCancellationStatus()
            {
                if (isCancelled?.Invoke() == true) return 1;
                return timer.Elapsed > TimeSpan.FromMinutes(5) ? 2 : 0;
            }
            void Report(int percent, string message)
            {
                Log(message);
                try { progress?.Invoke(new LutProgress { Percent = percent, Message = message }); }
                catch (Exception error) when (percent == 100) { Log("完成通知失败：" + error.Message); }
            }
            LutSplitResult? result = null;
            try
            {
                ValidateRequest(request);
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT")))
                {
                    if (!global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(request.InputPath))
                        throw new IOException("隔离模式的 LUT 输入必须位于 TestRoot。");
                    if (request.Action == "preview"
                        && (!global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(request.ImagePath)
                            || !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(request.OutputPath)))
                        throw new IOException("隔离模式的预览素材及临时输出必须位于 TestRoot。");
                    if (request.Action == "export"
                        && !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(request.OutputPath))
                        throw new IOException("隔离模式的 LUT 导出必须位于 TestRoot。");
                }
                Check();
                string source = InputFile(request.InputPath);
                var sources = new List<string> { source };
                string[] modes = request.Mode == "all" ? Modes : new[] { request.Mode };
                var outputs = new List<string>();
                var verifications = new List<LutResampleVerification>();
                LutExportOptions effectiveOptions = request.ExportOptions ?? LutExportOptions.Legacy;
                int? peekedSourceSize = request.Action == "export" && request.Mode == "all" && request.ExportOptions?.TargetSize is not null
                    && CubeLut.TryReadGridSize(source, out int detectedSize)
                    ? detectedSize
                    : null;
                if (request.Action != "inspect")
                {
                    string output = ExpandPath(request.OutputPath);
                    if (request.Action == "preview")
                    {
                        sources.Add(InputFile(request.ImagePath));
                        outputs.Add(Path.Combine(output, "original.png"));
                        outputs.Add(Path.Combine(output, "preview.png"));
                    }
                    else if (request.Mode == "all")
                    {
                        foreach (string mode in modes)
                            outputs.Add(Path.Combine(output, SuggestedFileName(request.InputPath, mode,
                                request.ColorStrength, request.LightStrength, request.Protect,
                                request.ExportOptions?.TargetSize, peekedSourceSize)));
                    }
                    else outputs.Add(output);
                    PreflightOutputs(outputs, sources, request.Overwrite);
                }

                Report(5, "读取 LUT…");
                bool requireFloatFinite = request.Action != "export" || request.ExportOptions is null;
                HighPrecisionCubeLut loaded = CubeLut.LoadHighPrecisionChecked(source, Check, requireFloatFinite);
                if (request.Action == "export")
                    LutResampler.ValidateOptions(effectiveOptions, loaded.Size);
                int exportSize = request.Action == "export" ? (effectiveOptions.TargetSize ?? loaded.Size) : loaded.Size;
                int width = 0;
                int height = 0;
                CubeLut? mappedPreview = null;
                if (request.Action != "inspect")
                {
                    if (request.Action == "preview")
                    {
                        Report(20, "读取静态参考图片…");
                        mappedPreview = MapCube(loaded.ToCubeLut(), request, Check);
                    }
                    Check();
                    string parent = Path.GetDirectoryName(outputs[0])!;
                    if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT"))
                        && !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(parent))
                        throw new IOException("隔离模式的 LUT 产物目录越出 TestRoot。");
                    Directory.CreateDirectory(parent);
                    stagingDirectory = Path.Combine(parent, ".lut-split-" + Guid.NewGuid().ToString("N"));
                    if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT"))
                        && !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(stagingDirectory))
                        throw new IOException("隔离模式的 LUT 暂存目录越出 TestRoot。");
                    Directory.CreateDirectory(stagingDirectory);
                    for (int index = 0; index < outputs.Count; index++)
                    {
                        string path = Path.Combine(stagingDirectory, index.ToString(CultureInfo.InvariantCulture) + Path.GetExtension(outputs[index]));
                        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                        owned.Add(path, IngestFileIdentity.Read(file.SafeFileHandle));
                        staged.Add(path);
                    }
                    if (mappedPreview is not null)
                    {
                        LutPreviewBackendBatchResult rendered = RustBackendClient.ProcessLutPreviewBatch(
                            mappedPreview,
                            new[] { new LutPreviewBackendItem(0, sources[1], staged[0], staged[1]) },
                            GetCancellationStatus);
                        if (rendered.Cancelled) throw new OperationCanceledException(rendered.Error ?? "已取消 LUT 处理。");
                        if (rendered.TimedOut) throw new TimeoutException(rendered.Error ?? "LUT 处理超时。");
                        if (!rendered.Success) throw new InvalidOperationException(rendered.Error ?? "Rust 后端处理失败。");
                        if (rendered.Items.Count != 1 || !rendered.Items[0].Ok)
                            throw new InvalidOperationException(rendered.Items.Count == 0
                                ? "Rust 后端没有完成预览。"
                                : rendered.Items[0].Error ?? "Rust 后端没有完成预览。");
                        width = rendered.Items[0].Width;
                        height = rendered.Items[0].Height;
                        Report(85, "静态预览已生成");
                    }
                    else
                    {
                        for (int index = 0; index < modes.Length; index++)
                        {
                            LutResampleVerification verification = SaveCube(loaded, staged[index], owned[staged[index]],
                                request with { Mode = modes[index] }, effectiveOptions, Check, Log);
                            verifications.Add(verification);
                            Report(20 + 65 * (index + 1) / modes.Length, "已生成：" + ModeLabel(modes[index]));
                        }
                    }
                    Check();
                    PublishOutputs(staged, owned, outputs, sources, request.Overwrite, Check, Log);
                }
                Report(100, request.Action == "inspect" ? "LUT 检查完成" : request.Action == "preview" ? "静态预览完成" : "LUT 导出完成");
                string doneMessage = request.Action == "inspect"
                    ? "LUT 已加载。"
                    : request.Action == "preview"
                        ? "静态预览已更新。"
                        : request.ExportOptions is null
                            ? "已导出 " + outputs.Count + " 份 LUT。"
                            : exportSize != loaded.Size
                                ? $"已导出 {outputs.Count} 份 LUT（{loaded.Size}³→{exportSize}³，{LutResampler.FormatInterpolationName(effectiveOptions.Interpolation)}，{effectiveOptions.DecimalPlaces} 位小数）。"
                                : $"已导出 {outputs.Count} 份 LUT（{exportSize}³，{effectiveOptions.DecimalPlaces} 位小数）。";
                result = new LutSplitResult
                {
                    Success = true, Title = loaded.Title, Size = exportSize, SourceSize = loaded.Size, Outputs = outputs,
                    Verifications = verifications, Width = width, Height = height, Message = doneMessage
                };
            }
            catch (OperationCanceledException error)
            {
                Log(error.Message);
                result = Failure("已取消 LUT 处理。", cancelled: true);
            }
            catch (Exception error)
            {
                Log(error.GetType().Name + "：" + error.Message);
                result = Failure("LUT 处理失败：" + error.Message);
            }
            finally
            {
                foreach (string path in staged)
                {
                    try { if (File.Exists(path)) IngestFileIdentity.DeleteTemporary(path, owned[path]); }
                    catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                    { Log("暂存文件未清理：" + path + "；" + error.Message); }
                }
                if (stagingDirectory is not null)
                {
                    try { Directory.Delete(stagingDirectory); }
                    catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                    { Log("暂存目录未清理：" + stagingDirectory + "；" + error.Message); }
                }
            }
            return new LutSplitResult
            {
                Success = result!.Success, Cancelled = result.Cancelled, Message = result.Message,
                Title = result.Title, Size = result.Size, SourceSize = result.SourceSize, Outputs = result.Outputs,
                Verifications = result.Verifications, Width = result.Width, Height = result.Height,
                Details = string.Join(Environment.NewLine, lines)
            };
        }

        public LutPreviewBatchResult RunPreviewBatch(
            string cubePath,
            IReadOnlyList<LutPreviewBatchInput> items,
            string mode = "color",
            int colorStrength = 100,
            int lightStrength = 100,
            int protect = 0,
            bool slogConservative = false,
            bool overwrite = false,
            Func<bool>? isCancelled = null)
        {
            var timer = Stopwatch.StartNew();
            if (items is null) throw new ArgumentNullException(nameof(items));
            if (items.Count == 0)
                return new LutPreviewBatchResult(true, false, false, "批量为空。", Array.Empty<LutPreviewBatchItemResult>(), 0);

            var results = new LutPreviewBatchItemResult[items.Count];
            var staged = new List<string>(items.Count * 2);
            var owned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var outputPaths = new List<string>(items.Count * 2);
            var sourcePaths = new List<string>(items.Count + 1);
            var stagingDirectories = new List<string>(items.Count);
            void Check()
            {
                if (isCancelled?.Invoke() == true) throw new OperationCanceledException("已取消 LUT 处理。");
                if (timer.Elapsed > TimeSpan.FromMinutes(5)) throw new TimeoutException("LUT 处理超过 5 分钟，已停止处理。");
            }

            try
            {
                if (mode is not ("color" or "light" or "original" or "rebuild"))
                    throw new ArgumentException("未知 LUT 模式。", nameof(mode));
                if (colorStrength is < 0 or > 200 || lightStrength is < 0 or > 200 || protect is < 0 or > 100)
                    throw new ArgumentException("LUT 参数超出范围。");
                string sourceCube = InputFile(cubePath);
                sourcePaths.Add(sourceCube);
                bool isolated = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT"));
                var outputDirectories = new string[items.Count];
                for (int index = 0; index < items.Count; index++)
                {
                    ArgumentNullException.ThrowIfNull(items[index]);
                    string imagePath = InputFile(items[index].ImagePath);
                    sourcePaths.Add(imagePath);
                    string outputDirectory = ExpandPath(items[index].OutputDirectory);
                    if (isolated && (!global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(items[index].ImagePath)
                        || !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(outputDirectory)))
                        throw new IOException("隔离模式的 LUT 批量输入和输出必须位于 TestRoot。");
                    outputDirectories[index] = outputDirectory;
                    outputPaths.Add(Path.Combine(outputDirectory, "original.png"));
                    outputPaths.Add(Path.Combine(outputDirectory, "preview.png"));
                }
                PreflightOutputs(outputPaths, sourcePaths, overwrite);
                Check();

                ReportBatchProgress(isCancelled, timer);
                HighPrecisionCubeLut loaded = CubeLut.LoadHighPrecisionChecked(sourceCube, Check);
                CubeLut mappedPreview = MapCube(loaded.ToCubeLut(), new LutSplitRequest(
                    "preview", sourceCube, Mode: mode, ColorStrength: colorStrength,
                    LightStrength: lightStrength, Protect: protect, SlogConservative: slogConservative), Check);

                var backendItems = new LutPreviewBackendItem[items.Count];
                for (int index = 0; index < items.Count; index++)
                {
                    Check();
                    string stageDirectory = Path.Combine(
                        outputDirectories[index], ".lut-split-batch-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(stageDirectory);
                    stagingDirectories.Add(stageDirectory);
                    string original = Path.Combine(stageDirectory, "original.png");
                    string preview = Path.Combine(stageDirectory, "preview.png");
                    foreach (string path in new[] { original, preview })
                    {
                        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                        owned.Add(path, IngestFileIdentity.Read(file.SafeFileHandle));
                        staged.Add(path);
                    }
                    backendItems[index] = new LutPreviewBackendItem(index, sourcePaths[index + 1], original, preview);
                }

                LutPreviewBackendBatchResult rendered = RustBackendClient.ProcessLutPreviewBatch(
                    mappedPreview, backendItems, () =>
                    {
                        if (isCancelled?.Invoke() == true) return 1;
                        return timer.Elapsed > TimeSpan.FromMinutes(5) ? 2 : 0;
                    });
                for (int index = 0; index < rendered.Items.Count; index++)
                {
                    LutPreviewBackendResult item = rendered.Items[index];
                    results[index] = new LutPreviewBatchItemResult(
                        item.Index, item.Ok, false, item.Error, item.Width, item.Height);
                }
                if (rendered.Cancelled) throw new OperationCanceledException(rendered.Error ?? "已取消 LUT 处理。");
                if (rendered.TimedOut) throw new TimeoutException(rendered.Error ?? "LUT 处理超时。");
                bool hasFailedItem = false;
                for (int index = 0; index < results.Length; index++)
                    hasFailedItem |= !results[index].Ok;
                if (!rendered.Success || hasFailedItem)
                    return new LutPreviewBatchResult(false, false, false,
                        rendered.Error ?? "批量预览有失败项，整批未发布。", results, timer.Elapsed.TotalMilliseconds);

                Check();
                PublishOutputs(staged, owned, outputPaths, sourcePaths, overwrite, Check, static _ => { });
                for (int index = 0; index < results.Length; index++)
                    results[index] = results[index] with { Published = true };
                return new LutPreviewBatchResult(true, false, false, "批量预览完成。", results, timer.Elapsed.TotalMilliseconds);
            }
            catch (OperationCanceledException error)
            {
                FillUnfinishedBatchItems(results, error.Message);
                return new LutPreviewBatchResult(false, true, false, error.Message, results, timer.Elapsed.TotalMilliseconds);
            }
            catch (TimeoutException error)
            {
                FillUnfinishedBatchItems(results, error.Message);
                return new LutPreviewBatchResult(false, false, true, error.Message, results, timer.Elapsed.TotalMilliseconds);
            }
            catch (Exception error)
            {
                FillUnfinishedBatchItems(results, error.Message);
                return new LutPreviewBatchResult(false, false, false, error.Message, results, timer.Elapsed.TotalMilliseconds);
            }
            finally
            {
                foreach (string path in staged)
                {
                    try { if (File.Exists(path)) IngestFileIdentity.DeleteTemporary(path, owned[path]); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    { System.Diagnostics.Debug.WriteLine("LUT batch temporary file was retained: " + path + "; " + error.Message); }
                }
                foreach (string directory in stagingDirectories)
                {
                    try { if (Directory.Exists(directory)) Directory.Delete(directory); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    { System.Diagnostics.Debug.WriteLine("LUT batch staging directory was retained: " + directory + "; " + error.Message); }
                }
            }
        }

        private static void FillUnfinishedBatchItems(LutPreviewBatchItemResult[] results, string error)
        {
            for (int index = 0; index < results.Length; index++)
                results[index] ??= new LutPreviewBatchItemResult(index, false, false, error, 0, 0);
        }

        private static void ReportBatchProgress(Func<bool>? isCancelled, Stopwatch timer)
        {
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException("已取消 LUT 处理。");
            if (timer.Elapsed > TimeSpan.FromMinutes(5)) throw new TimeoutException("LUT 处理超过 5 分钟，已停止处理。");
        }

        private static void ValidateRequest(LutSplitRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (request.Action is not ("inspect" or "export" or "preview")) throw new ArgumentException("未知 LUT 操作。");
            if (request.Mode is not ("color" or "light" or "original" or "rebuild" or "all")) throw new ArgumentException("未知 LUT 模式。");
            if (request.Mode == "all" && request.Action == "preview") throw new ArgumentException("全部模式仅用于导出，预览请选择单一模式。");
            if (request.ColorStrength is < 0 or > 200 || request.LightStrength is < 0 or > 200 || request.Protect is < 0 or > 100)
                throw new ArgumentException("LUT 参数超出范围。");
            if (string.IsNullOrWhiteSpace(request.InputPath)) throw new ArgumentException("请先选择 .cube LUT。");
            if (request.Action != "inspect" && string.IsNullOrWhiteSpace(request.OutputPath)) throw new ArgumentException("请选择输出路径。");
            if (request.Action == "preview" && string.IsNullOrWhiteSpace(request.ImagePath)) throw new ArgumentException("请选择参考图片。");
            if (request.ExportOptions is not null) LutResampler.ValidateOptions(request.ExportOptions);
        }

        private static string ModeLabel(string mode) => mode switch
        {
            "color" => "只保留颜色", "light" => "只保留光影",
            "original" => "原 LUT 效果", "rebuild" => "颜色 + 光影重组",
            _ => throw new ArgumentException("未知 LUT 模式。")
        };

        private static CubeLut MapCube(CubeLut cube, LutSplitRequest request, Action checkCancelled) =>
            LutPreviewMapper.MapChecked(cube, new LutPreviewSettings(request.Mode, request.ColorStrength,
                request.LightStrength, request.Protect, request.SlogConservative), checkCancelled);

        // 严格顺序：读原始（已完成）→ 现有拆分（原始网格尺寸）→ 重采样 → 按精度输出 → 落盘后重读验证。禁止先升 65 再拆分。
        private static LutResampleVerification SaveCube(
            HighPrecisionCubeLut source,
            string path,
            string identity,
            LutSplitRequest request,
            LutExportOptions options,
            Action checkCancelled,
            Action<string> log)
        {
            HighPrecisionCubeLut split;
            if (request.Mode == "original")
            {
                // 原 LUT 效果直通，保留双精度与超出 [0,1] 的合法数值，不随意 Clamp。
                split = source;
            }
            else
            {
                CubeLut mapped = MapCube(source.ToCubeLut(), request, checkCancelled);
                split = HighPrecisionCubeLut.FromCubeLut(mapped) with
                {
                    Title = source.Title,
                    DomainMin = source.DomainMin,
                    DomainMax = source.DomainMax
                };
            }

            HighPrecisionCubeLut resampled = LutResampler.Resample(split, options, checkCancelled);
            string title = ModeLabel(request.Mode)
                + " C" + request.ColorStrength.ToString(CultureInfo.InvariantCulture)
                + " L" + request.LightStrength.ToString(CultureInfo.InvariantCulture)
                + " P" + request.Protect.ToString(CultureInfo.InvariantCulture)
                + " - " + (source.Title.Length > 0 ? source.Title : "Separated LUT");

            using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                if (IngestFileIdentity.Read(file.SafeFileHandle) != identity) throw new IOException("暂存文件已替换：" + path);
                using var writer = new StreamWriter(file, new UTF8Encoding(false)) { NewLine = "\n" };
                LutResampler.WriteCube(writer, resampled, options.DecimalPlaces, title, checkCancelled);
            }

            HighPrecisionCubeLut written = CubeLut.LoadHighPrecisionChecked(path, checkCancelled);
            LutResampleVerification verification = LutResampler.Verify(
                split, written, resampled.Size, options.Interpolation, options.DecimalPlaces, checkCancelled: checkCancelled);
            log(ModeLabel(request.Mode) + " · " + verification.FormatSummary());
            if (!verification.Passed)
                throw new InvalidDataException("导出 LUT 校验未通过：" + verification.FormatSummary());
            return verification;
        }

        private static string ExpandPath(string value)
        {
            if (value == "~" || value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("~\\", StringComparison.Ordinal))
                value = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), value.Length == 1 ? string.Empty : value.Substring(2));
            return Path.GetFullPath(value);
        }

        private static string InputFile(string value)
        {
            string path = ExpandPath(value);
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) != 0) throw new ArgumentException("输入不是文件：" + path);
            using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return FinalPath(handle);
        }

        private static void PreflightOutputs(IReadOnlyList<string> outputs, IReadOnlyList<string> sources, bool overwrite)
        {
            for (int index = 0; index < outputs.Count; index++)
            {
                string path = outputs[index];
                foreach (string source in sources)
                    if (SameFile(path, source)) throw new ArgumentException("输出不能覆盖输入文件（含符号链接、硬链接）：" + path);
                for (int previous = 0; previous < index; previous++)
                    if (SameFile(path, outputs[previous])) throw new ArgumentException("多个输出指向同一文件：" + path);
                FileAttributes? attributes = ReadAttributes(path);
                if (attributes is not null && !overwrite) throw new IOException("输出已存在；需显式允许覆盖：" + path);
                if (attributes is not null && (attributes.Value & FileAttributes.ReparsePoint) != 0)
                    throw new ArgumentException("不覆盖符号链接输出，请指定普通文件：" + path);
                if (attributes is not null && (attributes.Value & (FileAttributes.Directory | FileAttributes.Device)) != 0)
                    throw new ArgumentException("输出不是普通文件：" + path);
                for (DirectoryInfo? parent = Directory.GetParent(path); parent is not null; parent = parent.Parent)
                {
                    FileAttributes? parentAttributes = ReadAttributes(parent.FullName);
                    if (parentAttributes is not null && !Directory.Exists(parent.FullName))
                        throw new ArgumentException("输出的父路径不是目录：" + parent.FullName);
                }
            }
        }

        private static FileAttributes? ReadAttributes(string path)
        {
            try { return File.GetAttributes(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private static bool SameFile(string first, string second)
        {
            if (string.Equals(CanonicalPath(first), CanonicalPath(second), StringComparison.OrdinalIgnoreCase)) return true;
            if (!File.Exists(first) || !File.Exists(second)) return false;
            FileIdentity firstInfo = ReadIdentity(first);
            FileIdentity secondInfo = ReadIdentity(second);
            return firstInfo.VolumeSerialNumber == secondInfo.VolumeSerialNumber
                && firstInfo.FileIndexHigh == secondInfo.FileIndexHigh && firstInfo.FileIndexLow == secondInfo.FileIndexLow;
        }

        private static string CanonicalPath(string path)
        {
            path = Path.GetFullPath(path);
            if (File.Exists(path))
            {
                using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return FinalPath(handle);
            }
            string root = Path.GetPathRoot(path)!;
            string current = root;
            foreach (string component in path.Substring(root.Length).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (component.Length == 0) continue;
                current = Path.Combine(current, component);
                FileAttributes? attributes = ReadAttributes(current);
                if (attributes is not null && (attributes.Value & FileAttributes.ReparsePoint) != 0)
                {
                    FileSystemInfo item = (attributes.Value & FileAttributes.Directory) != 0 ? new DirectoryInfo(current) : new FileInfo(current);
                    FileSystemInfo? target = item.ResolveLinkTarget(true);
                    if (target is not null) current = target.FullName;
                }
            }
            return Path.GetFullPath(current);
        }

        private static string FinalPath(SafeFileHandle handle)
        {
            var buffer = new StringBuilder(512);
            uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            if (length >= buffer.Capacity)
            {
                buffer.EnsureCapacity(checked((int)length + 1));
                if (GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0) == 0)
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
            string result = buffer.ToString();
            if (result.StartsWith("\\\\?\\UNC\\", StringComparison.OrdinalIgnoreCase)) return "\\\\" + result.Substring(8);
            return result.StartsWith("\\\\?\\", StringComparison.Ordinal) ? result.Substring(4) : result;
        }

        private static void PublishOutputs(IReadOnlyList<string> staged, Dictionary<string, string> owned,
            IReadOnlyList<string> outputs,
            IReadOnlyList<string> sources, bool overwrite, Action checkCancelled, Action<string> log)
        {
            PreflightOutputs(outputs, sources, overwrite);
            var backups = new List<(string Path, string Backup, string Identity)>();
            var published = new List<(string Path, string Staged, FileIdentity Identity)>();
            try
            {
                // 所有旧件先改名到同卷私有暂存目录。任何一件被占用，都不会发布新件。
                if (overwrite)
                {
                    for (int index = 0; index < outputs.Count; index++)
                    {
                        checkCancelled();
                        string path = outputs[index];
                        if (!File.Exists(path)) continue;
                        if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
                            throw new IOException("输出为只读文件：" + path);
                        string backup = staged[index] + ".bak";
                        string identity = IngestFileIdentity.Read(path);
                        using var locked = IngestFileIdentity.LockForMove(path, identity);
                        IngestFileIdentity.Move(locked, backup);
                        backups.Add((path, backup, identity));
                    }
                }
                for (int index = 0; index < outputs.Count; index++)
                {
                    checkCancelled();
                    string path = staged[index];
                    using var locked = IngestFileIdentity.LockForMove(path, owned[path]);
                    FileIdentity identity = ReadIdentity(locked.SafeFileHandle, path);
                    // 迟到的外部文件也不能被强制替换。
                    IngestFileIdentity.Move(locked, outputs[index]);
                    published.Add((outputs[index], path, identity));
                    // NTFS 在复用刚移走的名称时可能继承旧创建时间，仍在原锁下登记改名后的身份。
                    owned[path] = IngestFileIdentity.Read(locked.SafeFileHandle);
                }
            }
            catch (Exception error)
            {
                var failures = new List<string>();
                for (int index = published.Count - 1; index >= 0; index--)
                {
                    var (path, original, expected) = published[index];
                    try
                    {
                        if (!File.Exists(path)) continue;
                        // 从身份及修改检查直到移回私有目录一直持有同一个禁止换件的句柄。
                        using var locked = IngestFileIdentity.LockForMove(path, owned[original]);
                        FileIdentity current = ReadIdentity(locked.SafeFileHandle, path);
                        if (expected.VolumeSerialNumber != current.VolumeSerialNumber
                            || expected.FileIndexHigh != current.FileIndexHigh || expected.FileIndexLow != current.FileIndexLow
                            || expected.FileSizeHigh != current.FileSizeHigh || expected.FileSizeLow != current.FileSizeLow
                            || !expected.LastWriteTime.Equals(current.LastWriteTime))
                            throw new IOException("目标已变化，保留现场。");
                        IngestFileIdentity.Move(locked, original);
                        owned[original] = IngestFileIdentity.Read(locked.SafeFileHandle);
                    }
                    catch (Exception cleanup) { failures.Add(path + "：" + cleanup.Message); }
                }
                for (int index = backups.Count - 1; index >= 0; index--)
                {
                    var (path, backup, identity) = backups[index];
                    try
                    {
                        using var locked = IngestFileIdentity.LockForMove(backup, identity);
                        IngestFileIdentity.Move(locked, path);
                    }
                    catch (Exception restore) { failures.Add(path + "，旧件保留于 " + backup + "：" + restore.Message); }
                }
                if (failures.Count != 0)
                    throw new IOException("本批未完全回滚，请核对：" + string.Join(Environment.NewLine, failures), error);
                throw;
            }
            // 已全部提交。此后取消或备份清理失败不再改变完成状态。
            foreach (var item in backups)
            {
                try { IngestFileIdentity.DeleteTemporary(item.Backup, item.Identity); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { log("旧件备份未清理：" + item.Backup + "；" + error.Message); }
            }
        }

        private static FileIdentity ReadIdentity(string path)
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return ReadIdentity(handle, path);
        }

        private static FileIdentity ReadIdentity(SafeFileHandle handle, string path)
        {
            if (!GetFileInformationByHandle(handle, out FileIdentity info))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "无法确认文件身份：" + path);
            return info;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileIdentity
        {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileIdentity information);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);

        public static string QuoteArgument(string value)
        {
            if (value.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0) throw new ArgumentException("路径含无效控制字符。");
            var quoted = new StringBuilder("\"");
            int slashes = 0;
            foreach (char character in value)
            {
                if (character == '\\') { slashes++; continue; }
                quoted.Append('\\', character == '"' ? slashes * 2 + 1 : slashes);
                quoted.Append(character);
                slashes = 0;
            }
            quoted.Append('\\', slashes * 2).Append('"');
            return quoted.ToString();
        }

        public static string SuggestedFileName(string input, string mode, int color, int light, int protect) =>
            SuggestedFileName(input, mode, color, light, protect, targetSize: null, sourceSize: null);

        public static string SuggestedFileName(string input, string mode, int color, int light, int protect, int? targetSize, int? sourceSize)
        {
            string sizeSuffix = targetSize is int ts && (sourceSize is null || ts != sourceSize.Value)
                ? "_" + ts.ToString(CultureInfo.InvariantCulture)
                : string.Empty;
            return Path.GetFileNameWithoutExtension(input) + "_" + mode
                + "_C" + color.ToString("D3", CultureInfo.InvariantCulture)
                + "_L" + light.ToString("D3", CultureInfo.InvariantCulture)
                + "_P" + protect.ToString("D3", CultureInfo.InvariantCulture)
                + sizeSuffix + ".cube";
        }

        private static LutSplitResult Failure(string message, bool cancelled = false) =>
            new LutSplitResult { Message = message, Cancelled = cancelled };
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Core;
using MediaTools.Services.PhotoLayout;

namespace MediaTools.Services.Watermark;

public static class WatermarkOutputPlanner
{
    private sealed class ExpandRequest { public string[] Inputs { get; set; } = []; }
    private sealed class ExpandedEntry { public string Path { get; set; } = string.Empty; public string? Root { get; set; } }
    private sealed class ExpandResponse { public ExpandedEntry[] Entries { get; set; } = []; }
    private sealed class DestinationRequest
    {
        public QueueItemWire Item { get; set; } = new();
        public WatermarkOptionsWire Options { get; set; } = new();
        public string? TestRoot { get; set; }
    }
    private sealed class DestinationResponse { public string Path { get; set; } = string.Empty; }
    private sealed class PublishRequest { public string Temporary { get; set; } = string.Empty; public string Target { get; set; } = string.Empty; }
    private sealed class PublishResponse { public string Published { get; set; } = string.Empty; }
    private sealed class PendingWire
    {
        public int ItemIndex { get; set; }
        public string SourcePath { get; set; } = string.Empty;
        public string Temporary { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public string Extension { get; set; } = string.Empty;
    }
    private sealed class RenderItemWire
    {
        public int Index { get; set; }
        public string SourcePath { get; set; } = string.Empty;
        public string WatermarkPath { get; set; } = string.Empty;
        public string OutputPath { get; set; } = string.Empty;
        public string Extension { get; set; } = string.Empty;
        public int Quality { get; set; }
        public bool KeepMetadata { get; set; }
        public double Opacity { get; set; }
        public long X { get; set; }
        public long Y { get; set; }
        public long Width { get; set; }
        public long Height { get; set; }
    }
    private sealed class ExportPlanRequest
    {
        public QueueItemWire[] Items { get; set; } = [];
        public WatermarkOptionsWire Options { get; set; } = new();
        public string BaseRoot { get; set; } = string.Empty;
        public string? TestRoot { get; set; }
        public bool Batch { get; set; }
        public int MaxDegreeOfParallelism { get; set; } = 1;
    }
    private sealed class ExportPlanResponse
    {
        public PendingWire[] Pending { get; set; } = [];
        public RenderItemWire[] Request { get; set; } = [];
        public string[] StagingDirectories { get; set; } = [];
        public int Parallelism { get; set; }
    }
    private sealed class OutcomeDataWire
    {
        public int Index { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public long Bytes { get; set; }
    }
    private sealed class OutcomeWire
    {
        public int Index { get; set; }
        public bool Ok { get; set; }
        public bool Cancelled { get; set; }
        public bool TimedOut { get; set; }
        public string? Error { get; set; }
        public OutcomeDataWire? Data { get; set; }
        public bool ValidationError { get; set; }
    }
    private sealed class ApplyOutcomesRequest
    {
        public PendingWire[] Pending { get; set; } = [];
        public OutcomeWire?[] Outcomes { get; set; } = [];
    }
    private sealed class ProgressEntryWire { public int Index { get; set; } public string SourcePath { get; set; } = string.Empty; }
    private sealed class FailureWire { public string SourcePath { get; set; } = string.Empty; public string Error { get; set; } = string.Empty; }
    private sealed class ApplyOutcomesResponse
    {
        public ProgressEntryWire[] Successful { get; set; } = [];
        public FailureWire[] Failures { get; set; } = [];
    }
    private sealed class PublishPlannedRequest
    {
        public PendingWire[] Pending { get; set; } = [];
        public int[] SuccessfulIndices { get; set; } = [];
    }
    private sealed class OutputEntryWire { public string SourcePath { get; set; } = string.Empty; public string Path { get; set; } = string.Empty; }
    private sealed class PublishPlannedResponse
    {
        public OutputEntryWire[] Outputs { get; set; } = [];
        public FailureWire[] Failures { get; set; } = [];
    }
    private sealed class OutputCleanupRequest
    {
        public string[] Files { get; set; } = [];
        public string[] Directories { get; set; } = [];
    }
    private sealed class OutputCleanupFailure { public string Path { get; set; } = string.Empty; public string Message { get; set; } = string.Empty; }
    private sealed class OutputCleanupResponse { public OutputCleanupFailure[] Failures { get; set; } = []; }

    public const string OutputFolder = "水印";
    public static readonly IReadOnlyList<string> Extensions = [".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp", ".heic", ".heif"];

    private static string? TestRoot => AppPaths.IsTestIsolationEnabled ? AppPaths.TestRoot : null;

    public static IEnumerable<(string Path, string? Root)> Expand(IEnumerable<string> inputs, CancellationToken token)
    {
        ExpandResponse response = PhotoNativeBridge.Execute<ExpandRequest, ExpandResponse>(
            "photo.watermark.output.expand",
            new ExpandRequest { Inputs = inputs.ToArray() }, token);
        return response.Entries.Select(entry => (entry.Path, entry.Root)).ToArray();
    }

    public static string Destination(WatermarkQueueItem item, WatermarkOptions options)
    {
        try
        {
            DestinationResponse response = PhotoNativeBridge.Execute<DestinationRequest, DestinationResponse>(
                "photo.watermark.output.destination", new DestinationRequest
                {
                    Item = QueueItemWire.From(item),
                    Options = WatermarkNativeMapping.From(options),
                    TestRoot = TestRoot
                });
            return response.Path;
        }
        catch (PhotoNativeException error)
        {
            throw new IOException(error.Message, error);
        }
    }

    private static Exception TranslatePlanFailure(PhotoNativeException error)
    {
        string message = error.Message;
        if (message.Contains("请先选择输出文件夹", StringComparison.Ordinal)
            || message.Contains("文件不在所选目录内", StringComparison.Ordinal)
            || message.Contains("测试模式只允许写入测试目录", StringComparison.Ordinal))
            return new IOException(message, error);
        return new InvalidOperationException(message, error);
    }

    private static WatermarkRenderItem ToRenderItem(RenderItemWire wire) => new(
        wire.Index, wire.SourcePath, wire.WatermarkPath, wire.OutputPath, wire.Extension,
        wire.Quality, wire.KeepMetadata, wire.Opacity, wire.X, wire.Y, wire.Width, wire.Height);

    private static OutcomeWire? ToOutcomeWire(WatermarkRenderOutcome? outcome)
    {
        if (outcome is null) return null;
        return new OutcomeWire
        {
            Index = outcome.Index,
            Ok = outcome.Ok,
            Cancelled = outcome.Cancelled,
            TimedOut = outcome.TimedOut,
            Error = outcome.Error,
            ValidationError = outcome.ValidationError,
            Data = outcome.Data is null ? null : new OutcomeDataWire
            {
                Index = outcome.Data.Index,
                Width = outcome.Data.Width,
                Height = outcome.Data.Height,
                Bytes = outcome.Data.Bytes
            }
        };
    }

    private static void CleanupOrThrow(IEnumerable<string> files, IEnumerable<string> directories)
    {
        OutputCleanupResponse response = PhotoNativeBridge.Execute<OutputCleanupRequest, OutputCleanupResponse>(
            "photo.watermark.output.cleanup", new OutputCleanupRequest
            {
                Files = files.ToArray(),
                Directories = directories.ToArray()
            });
        if (response.Failures.Length > 0)
        {
            IEnumerable<Exception> failures = response.Failures.Select(failure => new IOException(failure.Message));
            throw new AggregateException("部分临时文件清理失败。", failures);
        }
    }

    public static async Task<Dictionary<string, string>> ExportAsync(IReadOnlyList<WatermarkQueueItem> items,
        WatermarkOptions options, Func<WatermarkQueueItem, string, string, CancellationToken, Task> render,
        Action<int, string> progress, Func<Task> beginPublish, CancellationToken token, int maxDegreeOfParallelism = 1)
    {
        ExportPlanResponse plan;
        try
        {
            plan = PhotoNativeBridge.Execute<ExportPlanRequest, ExportPlanResponse>(
                "photo.watermark.output.export-plan", new ExportPlanRequest
                {
                    Items = items.Select(QueueItemWire.From).ToArray(),
                    Options = WatermarkNativeMapping.From(options),
                    BaseRoot = WatermarkPresetStore.BaseRoot,
                    TestRoot = TestRoot,
                    Batch = false,
                    MaxDegreeOfParallelism = maxDegreeOfParallelism
                }, token);
        }
        catch (PhotoNativeException error)
        {
            throw TranslatePlanFailure(error);
        }
        PendingWire[] pending = plan.Pending ?? [];
        var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int completed = 0;
        try
        {
            if (plan.Parallelism == 1 || items.Count == 1)
            {
                foreach (PendingWire entry in pending)
                {
                    token.ThrowIfCancellationRequested();
                    WatermarkQueueItem item = items[entry.ItemIndex];
                    await render(item, entry.Temporary, entry.Extension, token).ConfigureAwait(false);
                    progress(++completed, item.SourcePath);
                }
            }
            if (completed == 0 && pending.Length > 0)
            {
                var gate = new object();
                await Parallel.ForEachAsync(pending, new ParallelOptions
                {
                    CancellationToken = token,
                    MaxDegreeOfParallelism = plan.Parallelism
                }, async (entry, cancellationToken) =>
                {
                    WatermarkQueueItem item = items[entry.ItemIndex];
                    await render(item, entry.Temporary, entry.Extension, cancellationToken).ConfigureAwait(false);
                    lock (gate)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        progress(++completed, item.SourcePath);
                    }
                }).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            await beginPublish().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            foreach (PendingWire entry in pending)
            {
                string published;
                try
                {
                    published = PhotoNativeBridge.Execute<PublishRequest, PublishResponse>(
                        "photo.watermark.output.publish", new PublishRequest
                        {
                            Temporary = entry.Temporary,
                            Target = entry.Target
                        }).Published;
                }
                catch (PhotoNativeException error)
                {
                    throw new IOException(error.Message, error);
                }
                outputs[items[entry.ItemIndex].SourcePath] = published;
            }
            return outputs;
        }
        finally
        {
            CleanupOrThrow(pending.Select(entry => entry.Temporary), []);
        }
    }

    /// <summary>
    /// Production batch entry: all pending watermark items are staged in their
    /// destination folders and sent to the native backend in one batch request.
    /// Successful items publish atomically with same-name suffix preservation;
    /// failed or cancelled items leave no temporary files behind.
    /// </summary>
    public static async Task<WatermarkBatchExportResult> ExportBatchAsync(IReadOnlyList<WatermarkQueueItem> items,
        WatermarkOptions options,
        Func<IReadOnlyList<WatermarkRenderItem>, CancellationToken, Task<IReadOnlyList<WatermarkRenderOutcome>>> renderBatch,
        Action<int, string> progress, Func<Task> beginPublish, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(renderBatch);
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentNullException.ThrowIfNull(beginPublish);
        ExportPlanResponse plan;
        try
        {
            plan = PhotoNativeBridge.Execute<ExportPlanRequest, ExportPlanResponse>(
                "photo.watermark.output.export-plan", new ExportPlanRequest
                {
                    Items = items.Select(QueueItemWire.From).ToArray(),
                    Options = WatermarkNativeMapping.From(options),
                    BaseRoot = WatermarkPresetStore.BaseRoot,
                    TestRoot = TestRoot,
                    Batch = true,
                    MaxDegreeOfParallelism = 1
                }, token);
        }
        catch (PhotoNativeException error)
        {
            throw TranslatePlanFailure(error);
        }
        PendingWire[] pending = plan.Pending ?? [];
        var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var failures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (pending.Length > 0)
            {
                WatermarkRenderItem[] request = plan.Request.Select(ToRenderItem).ToArray();
                IReadOnlyList<WatermarkRenderOutcome> outcomes = await renderBatch(request, token).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("水印后端没有返回结果。");
                token.ThrowIfCancellationRequested();
                ApplyOutcomesResponse applied;
                try
                {
                    applied = PhotoNativeBridge.Execute<ApplyOutcomesRequest, ApplyOutcomesResponse>(
                        "photo.watermark.output.apply-outcomes", new ApplyOutcomesRequest
                        {
                            Pending = pending,
                            Outcomes = outcomes.Select(ToOutcomeWire).ToArray()
                        });
                }
                catch (PhotoNativeException error)
                {
                    throw new InvalidOperationException(error.Message, error);
                }
                int completed = 0;
                var successful = new List<int>(pending.Length);
                foreach (ProgressEntryWire entry in applied.Successful ?? [])
                {
                    progress(++completed, entry.SourcePath);
                    successful.Add(entry.Index);
                }
                foreach (FailureWire failure in applied.Failures ?? [])
                    failures[failure.SourcePath] = failure.Error;
                token.ThrowIfCancellationRequested();
                await beginPublish().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                PublishPlannedResponse published = PhotoNativeBridge.Execute<PublishPlannedRequest, PublishPlannedResponse>(
                    "photo.watermark.output.publish-planned", new PublishPlannedRequest
                    {
                        Pending = pending,
                        SuccessfulIndices = successful.ToArray()
                    });
                foreach (OutputEntryWire output in published.Outputs ?? [])
                    outputs[output.SourcePath] = output.Path;
                foreach (FailureWire failure in published.Failures ?? [])
                    failures[failure.SourcePath] = failure.Error;
            }
            else
            {
                token.ThrowIfCancellationRequested();
                await beginPublish().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
            }
            return new WatermarkBatchExportResult(outputs, failures);
        }
        finally
        {
            CleanupOrThrow(pending.Select(entry => entry.Temporary), plan.StagingDirectories ?? []);
        }
    }
}

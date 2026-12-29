#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using MediaTools.Services.Native;

namespace MediaTools.Services.Lut;

internal sealed record LutPreviewBackendItem(
    int Index,
    string InputPath,
    string OriginalPngPath,
    string PreviewPngPath);

internal sealed record LutPreviewBackendResult(
    int Index,
    bool Ok,
    bool Cancelled,
    bool TimedOut,
    string? Error,
    int Width,
    int Height,
    long OriginalBytes,
    long PreviewBytes,
    double DecodeResizeMs,
    double OriginalEncodeMs,
    double LutApplyMs,
    double PreviewEncodeMs,
    double ElapsedMs);

internal sealed record LutPreviewBackendBatchResult(
    bool Success,
    bool Cancelled,
    bool TimedOut,
    string? Error,
    int WorkerThreads,
    IReadOnlyList<LutPreviewBackendResult> Items);

internal static class RustBackendClient
{
    private const string PreviewBatchOperation = "lut.preview.batch";

    public static LutPreviewBackendBatchResult ProcessLutPreviewBatch(
        CubeLut lut,
        IReadOnlyList<LutPreviewBackendItem> items,
        Func<int> getCancellationStatus)
    {
        ArgumentNullException.ThrowIfNull(lut);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(getCancellationStatus);
        if (items.Count == 0) throw new ArgumentException("LUT 批量请求没有图片。", nameof(items));

        byte[] binaryData = MemoryMarshal.AsBytes(lut.Values.AsSpan()).ToArray();
        var request = new LutPreviewBatchRequest(
            lut.Size,
            new[] { lut.DomainMin.X, lut.DomainMin.Y, lut.DomainMin.Z },
            new[] { lut.DomainMax.X, lut.DomainMax.Y, lut.DomainMax.Z },
            900,
            items.Select(item => new LutPreviewRequestItem(
                item.Index, item.InputPath, item.OriginalPngPath, item.PreviewPngPath)).ToArray());
        NativeResponse<NativeBatch<LutPreviewBackendData>> response =
            NativeBackendHost.Execute<LutPreviewBatchRequest, NativeBatch<LutPreviewBackendData>>(
                PreviewBatchOperation, request, binaryData, getCancellationStatus);
        if (response.Payload is null && response.Cancelled) throw new OperationCanceledException(response.Error);
        if (response.Payload is null && response.TimedOut) throw new TimeoutException(response.Error);
        NativeBatch<LutPreviewBackendData> batch = response.Payload
            ?? throw new InvalidOperationException(response.Error ?? "Rust 后端没有返回批量结果。");
        if (batch.Items is null || batch.Items.Length != items.Count)
            throw new InvalidOperationException("Rust 后端返回的图片数量不符。");

        var results = new LutPreviewBackendResult[batch.Items.Length];
        for (int index = 0; index < batch.Items.Length; index++)
        {
            NativeItem<LutPreviewBackendData> item = batch.Items[index];
            if (item.Index != items[index].Index)
                throw new InvalidOperationException("Rust 后端返回的图片顺序不符。");
            if (item.Ok != (item.Data is not null) || item.Ok && item.Error is not null)
                throw new InvalidOperationException("Rust 后端返回的逐项状态无效。");
            LutPreviewBackendData? data = item.Data;
            results[index] = new LutPreviewBackendResult(
                item.Index,
                item.Ok,
                item.Cancelled,
                item.TimedOut,
                item.Error,
                data?.Width ?? 0,
                data?.Height ?? 0,
                data?.OriginalBytes ?? 0,
                data?.PreviewBytes ?? 0,
                data?.DecodeResizeMs ?? 0,
                data?.OriginalEncodeMs ?? 0,
                data?.LutApplyMs ?? 0,
                data?.PreviewEncodeMs ?? 0,
                data?.ElapsedMs ?? 0);
        }
        return new LutPreviewBackendBatchResult(
            response.Success, response.Cancelled, response.TimedOut, response.Error,
            batch.WorkerThreads, results);
    }

    private sealed record LutPreviewBatchRequest(
        int CubeSize,
        float[] DomainMin,
        float[] DomainMax,
        int MaxLongEdge,
        LutPreviewRequestItem[] Items);

    private sealed record LutPreviewRequestItem(
        int Index,
        string InputPath,
        string OriginalPngPath,
        string PreviewPngPath);

    private sealed record LutPreviewBackendData(
        int Width,
        int Height,
        long OriginalBytes,
        long PreviewBytes,
        double DecodeResizeMs,
        double OriginalEncodeMs,
        double LutApplyMs,
        double PreviewEncodeMs,
        double ElapsedMs);
}

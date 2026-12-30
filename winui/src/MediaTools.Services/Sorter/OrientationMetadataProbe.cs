#nullable enable

using System;
using System.IO;
using MediaTools.Services.Native;

namespace MediaTools.Modules.Sorter
{
    /// <summary>方向服务原生调用边界：取消/超时映射为异常，业务失败映射为 IOException。</summary>
    internal static class OrientNative
    {
        internal static T Call<T>(string operation, object payload) where T : class
        {
            NativeResponse<T> response = NativeBackendHost.Execute<object, T>(operation, payload);
            if (response.Cancelled) throw new OperationCanceledException();
            if (response.TimedOut) throw new TimeoutException(operation + " 超时。");
            if (!response.Success || response.Payload is null)
                throw new IOException(response.Error ?? (operation + " 失败。"));
            return response.Payload;
        }
    }

    internal sealed record OrientationMetadata(int? Width, int? Height, int Rotation, int? DisplayWidth, int? DisplayHeight, string Error)
    {
        internal double DurationSeconds { get; init; }
        internal bool InProcess { get; init; }
    }

    internal sealed record SorterNativeMetadata(int? Width, int? Height, int Rotation, int? DisplayWidth,
        int? DisplayHeight, double DurationSeconds, bool InProcess, string? Error, string? Container);

    internal sealed record SorterNativeDuration(double DurationSeconds);

    internal sealed record SorterNativeEnumerateResult(string[] Files, int CheckedFiles);

    internal sealed record SorterNativeFramesData(int FramesRequested, bool[] FramesOk, string[]? OutputPaths);

    internal sealed record SorterNativeFrameOutcome(bool Ok, string Error, bool Cancelled, bool TimedOut);

    internal static class SorterNativeBackend
    {
        internal static Func<int>? CreateCallback(Func<bool>? isCancelled)
            => isCancelled is null ? null : () => isCancelled() ? 1 : 0;

        internal static SorterNativeEnumerateResult Enumerate(string root, string[] imageExtensions, string[] videoExtensions,
            string[] legacyFolders, string[] skipSuffixes, string horizontalFolderName, string verticalFolderName,
            Func<bool>? isCancelled)
        {
            NativeResponse<SorterNativeEnumerateResult> response = NativeBackendHost.Execute<object, SorterNativeEnumerateResult>(
                "sorter.enumerate",
                new
                {
                    root,
                    imageExtensions,
                    videoExtensions,
                    legacyFolders,
                    skipSuffixes,
                    horizontalFolderName,
                    verticalFolderName
                },
                null,
                CreateCallback(isCancelled));
            if (response.Cancelled) throw new OperationCanceledException();
            if (response.TimedOut) throw new TimeoutException("目录枚举超时。");
            if (!response.Success || response.Payload is null)
                throw new IOException(response.Error ?? "目录枚举失败。");
            return response.Payload;
        }

        internal static OrientationMetadata[] ProbeBatch(string[] paths, string ffprobe, Func<bool>? isCancelled)
        {
            var items = new object[paths.Length];
            for (int index = 0; index < paths.Length; index++)
                items[index] = new { index, path = paths[index] };
            NativeResponse<NativeBatch<SorterNativeMetadata>> response =
                NativeBackendHost.Execute<object, NativeBatch<SorterNativeMetadata>>(
                    "sorter.probe.batch",
                    new { ffprobePath = ffprobe, items },
                    null,
                    CreateCallback(isCancelled));
            NativeBatch<SorterNativeMetadata> batch = RequireBatch(response, "ffprobe 探测");
            if (batch.Items.Length != paths.Length) throw new IOException("sorter.probe.batch 返回数量不一致。");
            var results = new OrientationMetadata[paths.Length];
            for (int position = 0; position < paths.Length; position++)
            {
                NativeItem<SorterNativeMetadata> item = batch.Items[position];
                if (item.Index != position) throw new IOException("sorter.probe.batch 返回顺序不一致。");
                if (item.Cancelled) throw new OperationCanceledException();
                if (!item.Ok || item.Data is null)
                {
                    string message = item.Error ?? "未知探测错误";
                    if (MediaTools.Core.AppPaths.IsTestIsolationEnabled && message.StartsWith("无法启动 ", StringComparison.Ordinal))
                        throw new IOException("无法启动隔离区内的 ffprobe：" + message);
                    results[position] = new OrientationMetadata(null, null, 0, null, null, message);
                    continue;
                }
                SorterNativeMetadata data = item.Data;
                results[position] = new OrientationMetadata(data.Width, data.Height, data.Rotation,
                    data.DisplayWidth, data.DisplayHeight, data.Error ?? string.Empty)
                {
                    DurationSeconds = data.DurationSeconds,
                    InProcess = data.InProcess
                };
            }
            return results;
        }

        internal static (double DurationSeconds, string Error)[] ProbeDurations(string[] paths, string ffprobe, Func<bool>? isCancelled)
        {
            var items = new object[paths.Length];
            for (int index = 0; index < paths.Length; index++)
                items[index] = new { index, path = paths[index] };
            NativeResponse<NativeBatch<SorterNativeDuration>> response =
                NativeBackendHost.Execute<object, NativeBatch<SorterNativeDuration>>(
                    "sorter.duration.batch",
                    new { ffprobePath = ffprobe, items },
                    null,
                    CreateCallback(isCancelled));
            NativeBatch<SorterNativeDuration> batch = RequireBatch(response, "ffprobe 时长探测");
            if (batch.Items.Length != paths.Length) throw new IOException("sorter.duration.batch 返回数量不一致。");
            var results = new (double, string)[paths.Length];
            for (int position = 0; position < paths.Length; position++)
            {
                NativeItem<SorterNativeDuration> item = batch.Items[position];
                if (item.Index != position) throw new IOException("sorter.duration.batch 返回顺序不一致。");
                if (item.Cancelled) throw new OperationCanceledException();
                results[position] = item.Ok && item.Data is not null
                    ? (item.Data.DurationSeconds, string.Empty)
                    : (0, item.Error ?? "未知时长探测错误");
            }
            return results;
        }

        internal static SorterNativeFrameOutcome[] ExtractFrames(string ffmpegPath, int hardwareDevice, int decodeWorkers,
            (string Path, double DurationSeconds, double[] Fractions, string[] OutputPaths, bool UseHardware, int DecoderThreads)[] requests,
            Func<bool>? isCancelled)
        {
            var items = new object[requests.Length];
            for (int index = 0; index < requests.Length; index++)
            {
                var request = requests[index];
                items[index] = new
                {
                    index,
                    path = request.Path,
                    durationSeconds = request.DurationSeconds,
                    fractions = request.Fractions,
                    outputPaths = request.OutputPaths,
                    useHardware = request.UseHardware,
                    decoderThreads = request.DecoderThreads
                };
            }
            NativeResponse<NativeBatch<SorterNativeFramesData>> response =
                NativeBackendHost.Execute<object, NativeBatch<SorterNativeFramesData>>(
                    "sorter.frames.batch",
                    new { ffmpegPath, hardwareDevice, decodeWorkers, items },
                    null,
                    CreateCallback(isCancelled));
            NativeBatch<SorterNativeFramesData> batch = RequireBatch(response, "ffmpeg 抽帧");
            if (batch.Items.Length != requests.Length) throw new IOException("sorter.frames.batch 返回数量不一致。");
            var outcomes = new SorterNativeFrameOutcome[requests.Length];
            for (int position = 0; position < requests.Length; position++)
            {
                NativeItem<SorterNativeFramesData> item = batch.Items[position];
                if (item.Index != position) throw new IOException("sorter.frames.batch 返回顺序不一致。");
                if (item.Cancelled) throw new OperationCanceledException();
                outcomes[position] = new SorterNativeFrameOutcome(item.Ok, item.Error ?? string.Empty, item.Cancelled, item.TimedOut);
            }
            return outcomes;
        }

        private static NativeBatch<T> RequireBatch<T>(NativeResponse<NativeBatch<T>> response, string label) where T : class
        {
            if (response.Cancelled) throw new OperationCanceledException();
            if (response.TimedOut && response.Payload is null) throw new TimeoutException(label + "超时。");
            if (response.Payload is null)
                throw new IOException(response.Error ?? (label + "失败。"));
            return response.Payload;
        }
    }

    internal static class OrientationMetadataProbe
    {
        internal static OrientationMetadata Probe(string path, string ffprobe, Func<bool>? isCancelled)
        {
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            return SorterNativeBackend.ProbeBatch(new[] { path }, ffprobe, isCancelled)[0];
        }
    }
}

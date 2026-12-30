#nullable enable
using System;
using System.IO;
using MediaTools.Modules.Sorter;

namespace MediaTools.Modules.Sorter.Probing
{
    /// <summary>
    /// 容器头解析的宿主接缝：实际解码（ISO BMFF / Matroska / RIFF AVI）与旋转矩阵校验
    /// 已迁移到 Rust <c>orient.container.probe</c> / <c>orient.matrix.orthogonal</c>。
    /// 此处只保留异常隔离与抽样日志，保证探测失败永远回落 ffprobe。
    /// </summary>
    public static class ContainerHeaderProbe
    {
        private static int _loggedProbeFailures;

        private sealed record NativeProbeResult(
            bool Ok,
            int Width,
            int Height,
            int Rotation,
            string? Container,
            int DisplayWidth,
            int DisplayHeight,
            double DurationSeconds,
            string? Source,
            string? Error,
            bool Review);

        private sealed record NativeOrthogonalResult(bool Orthogonal);

        private sealed record NativeCanProbeResult(bool CanProbe);

        public static bool TryProbe(string path, out MediaProbeResult result)
        {
            result = new MediaProbeResult();
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                if (!OrientNative.Call<NativeCanProbeResult>("orient.container.can_probe", new { path }).CanProbe)
                    return false;
                NativeProbeResult native = OrientNative.Call<NativeProbeResult>("orient.container.probe", new { path });
                result.Ok = native.Ok;
                result.Width = native.Width;
                result.Height = native.Height;
                result.Rotation = native.Rotation;
                result.Container = string.IsNullOrEmpty(native.Container) ? null! : native.Container;
                result.DisplayWidth = native.DisplayWidth;
                result.DisplayHeight = native.DisplayHeight;
                result.DurationSeconds = native.DurationSeconds;
                result.Source = string.IsNullOrEmpty(native.Source) ? null! : native.Source;
                result.Error = string.IsNullOrEmpty(native.Error) ? null! : native.Error;
                result.Review = native.Review;
                return native.Ok;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or InvalidDataException or EndOfStreamException or OverflowException
                or IndexOutOfRangeException)
            {
                if (System.Threading.Interlocked.Increment(ref _loggedProbeFailures) <= 5)
                    MediaTools.Core.Logging.AppLog.Warn("Sorter.Probe",
                        $"容器头解析回落 ffprobe：{Path.GetFileName(path)}（{error.GetType().Name}: {error.Message}）");
                result = new MediaProbeResult();
                return false;
            }
        }

        /// <summary>该扩展名是否能被进程内探测识别。</summary>
        public static bool CanProbe(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                return OrientNative.Call<NativeCanProbeResult>("orient.container.can_probe", new { path }).CanProbe;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool IsOrthogonalRotationMatrix(int a, int b, int u, int c, int d, int v, int x, int y, int w)
        {
            NativeOrthogonalResult response = OrientNative.Call<NativeOrthogonalResult>(
                "orient.matrix.orthogonal", new { a, b, u, c, d, v, x, y, w });
            return response.Orthogonal;
        }
    }
}

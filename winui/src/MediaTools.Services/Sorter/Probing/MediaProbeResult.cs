
namespace MediaTools.Modules.Sorter.Probing
{
    /// <summary>
    /// 媒体探测结果。刻意用 struct + 明确字段，避免装箱与 GC 压力
    /// —— 这个结构在扫描阶段每个文件都要产生一次。
    /// </summary>
    public struct MediaProbeResult
    {
        /// <summary>是否成功取得宽高。false 时调用方应回落到 ffprobe。</summary>
        public bool Ok;

        /// <summary>画面宽（未按旋转交换）。</summary>
        public int Width;

        /// <summary>画面高（未按旋转交换）。</summary>
        public int Height;

        /// <summary>旋转角度：0 / 90 / 180 / 270。</summary>
        public int Rotation;

        /// <summary>容器类型，仅用于日志与统计（isobmff / matroska / riff-avi）。</summary>
        public string Container;

        /// <summary>显示尺寸。容器显示变换无法确认时保持 0，并由调用方标 Review。</summary>
        public int DisplayWidth;
        public int DisplayHeight;
        public double DurationSeconds;
        public string Source;
        public string Error;
        public bool Review;
    }
}

using System.Threading;

namespace MediaTools.Modules.Sorter.Probing
{
    /// <summary>
    /// 探测链：<b>进程内解析优先，ffprobe 兜底</b>，并统计两条路径各自的命中数。
    ///
    /// <para><b>为什么要统计回落率</b>：进程内探测的价值取决于它能覆盖多少文件。
    /// 如果某个素材库里 60% 的文件都回落到 ffprobe，那优化效果就大打折扣。
    /// 把这个比例暴露出来（写进扫描日志与 CSV 报告），
    /// 才能用**真实数据**判断「是否还需要进一步扩大进程内探测的格式覆盖」，
    /// 而不是靠猜。这也回答了「识别正确性」这个关键风险点：
    /// 回落是显式可见的，不是静默降级。</para>
    ///
    /// <para><b>正确性策略</b>：进程内解析只负责<b>读元数据</b>，不负责猜测。
    /// 只要容器结构有任何不符合预期的地方（盒子缺失、矩阵无效、尺寸为 0），
    /// 一律返回 false 交给 ffprobe —— 宁可慢，不可错。</para>
    /// </summary>
    public static class MediaProbeChain
    {
        private static long _inProcessCount;
        private static long _fallbackCount;

        /// <summary>本次进程内成功解析的文件数。</summary>
        public static long InProcessCount { get { return Interlocked.Read(ref _inProcessCount); } }

        /// <summary>本次回落到 ffprobe 的文件数。</summary>
        public static long FallbackCount { get { return Interlocked.Read(ref _fallbackCount); } }

        /// <summary>扫描开始前调用，让统计只反映当前这一批。</summary>
        public static void ResetStats()
        {
            Interlocked.Exchange(ref _inProcessCount, 0);
            Interlocked.Exchange(ref _fallbackCount, 0);
        }

        /// <summary>
        /// 先试进程内解析；失败则计数并返回 false，由调用方走 ffprobe。
        /// </summary>
        public static bool TryProbeInProcess(string path, out MediaProbeResult result)
        {
            if (ContainerHeaderProbe.TryProbe(path, out result))
            {
                if (string.IsNullOrEmpty(result.Source)) result.Source = "container-header";
                Interlocked.Increment(ref _inProcessCount);
                return true;
            }

            Interlocked.Increment(ref _fallbackCount);
            // 保留首轨／矩阵异常的 Review 原因，供 ffprobe 回落后合并。
            return false;
        }

        /// <summary>给日志/报告用的一句话统计。</summary>
        public static string DescribeStats()
        {
            long fast = InProcessCount;
            long slow = FallbackCount;
            long total = fast + slow;
            if (total == 0) return "进程内解析 0，回落 ffprobe 0";
            double percent = fast * 100.0 / total;
            return "进程内解析 " + fast + " / " + total + "（" + percent.ToString("F1")
                + "%），回落 ffprobe " + slow;
        }
    }
}

namespace MediaTools.Modules.BossKey
{
    /// <summary>
    /// 窗口匹配的权重与阈值。
    ///
    /// 改造前这些数字散落在 5 个地方：<see cref="Win32.ScoreWindowMatch"/> 方法体里的
    /// 80/45/25/20/10，以及 FindBestWindowMatch / FindBestWindowMatchByProcess /
    /// GetWindowsForRecord / IsLikelySameWindow 里各自硬编码的 45 或 25。
    /// 调匹配灵敏度时必然漏改，而且「45 到底是强匹配还是弱匹配」只能靠读每个调用点去猜。
    /// 这里收敛成常量 + 语义方法。
    ///
    /// 本次是纯搬家：所有数值与判定顺序逐字保留，行为与改造前完全一致。
    /// </summary>
    public static class WindowMatchPolicy
    {
        // ---- 权重：命中一项加多少分。三项锚点全中就是 80+45+25，足以压过任何标题噪声 ----

        /// <summary>进程路径一致。最强判据：跨进程重启、同名进程多实例都稳定。</summary>
        public const int WeightProcessPath = 80;

        /// <summary>进程名一致。次强：同名进程可能有多个实例，单靠它不足以定唯一窗口。</summary>
        public const int WeightProcessName = 45;

        /// <summary>窗口类名一致。同一程序的不同窗口常共用类名，只能作为辅助证据。</summary>
        public const int WeightClassName = 25;

        /// <summary>标题完全相同。</summary>
        public const int WeightTitleExact = 20;

        /// <summary>标题互相包含。标题带文件名 / 状态后缀（如「 - 正在播放」）时会走到这里。</summary>
        public const int WeightTitlePartial = 10;

        // ---- 阈值 ----

        /// <summary>
        /// 「就是它」：强匹配阈值。
        /// 用于 IsLikelySameWindow（判定记录里存的 Hwnd 是否还指向同一个窗口）
        /// 与 FindBestWindowMatch（在全部顶层窗口里挑唯一目标）。
        /// 语义：至少要有「进程名」这一档以上的证据，单靠类名或标题不算数 ——
        /// 认错窗口会把无关程序藏起来，宁可漏认。
        /// </summary>
        public const int ThresholdStrong = 45;

        /// <summary>
        /// 「可能是它」：弱匹配阈值。
        /// 用于按进程缩小范围后的候选判定（FindBestWindowMatchByProcess / GetWindowsForRecord）。
        /// 语义：候选已经限定在同一进程，只要类名或标题能对上就收；
        /// 一个都挑不出时调用方还有 candidates[0] 兜底，所以这里可以放宽。
        /// </summary>
        public const int ThresholdWeak = 25;

        /// <summary>
        /// 按权重给候选快照打分。判定顺序与改造前 Win32.ScoreWindowMatch 逐字一致：
        /// 路径 / 进程名 / 类名 / 标题四项独立累加，不做短路。
        /// </summary>
        public static int Score(WindowRecord record, WindowSnapshot snapshot)
        {
            if (record == null || snapshot == null)
            {
                return 0;
            }

            int score = 0;
            if (!string.IsNullOrEmpty(record.ProcessPath) &&
                !string.IsNullOrEmpty(snapshot.ProcessPath) &&
                string.Equals(record.ProcessPath, snapshot.ProcessPath, System.StringComparison.OrdinalIgnoreCase))
            {
                score += WeightProcessPath;
            }
            if (!string.IsNullOrEmpty(record.ProcessName) &&
                !string.IsNullOrEmpty(snapshot.ProcessName) &&
                string.Equals(record.ProcessName, snapshot.ProcessName, System.StringComparison.OrdinalIgnoreCase))
            {
                score += WeightProcessName;
            }
            if (!string.IsNullOrEmpty(record.ClassName) &&
                !string.IsNullOrEmpty(snapshot.ClassName) &&
                string.Equals(record.ClassName, snapshot.ClassName, System.StringComparison.OrdinalIgnoreCase))
            {
                score += WeightClassName;
            }
            if (!string.IsNullOrEmpty(record.Title) &&
                !string.IsNullOrEmpty(snapshot.Title))
            {
                if (string.Equals(record.Title, snapshot.Title, System.StringComparison.OrdinalIgnoreCase))
                {
                    score += WeightTitleExact;
                }
                else if (record.Title.IndexOf(snapshot.Title, System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                         snapshot.Title.IndexOf(record.Title, System.StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    score += WeightTitlePartial;
                }
            }
            return score;
        }

        /// <summary>记录与快照是否强匹配（<c>Score ≥ ThresholdStrong</c>）。</summary>
        public static bool IsSame(WindowRecord record, WindowSnapshot snapshot)
        {
            return Score(record, snapshot) >= ThresholdStrong;
        }
    }
}

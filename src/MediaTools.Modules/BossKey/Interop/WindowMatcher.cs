// 窗口匹配：三元组硬判定（RuleMatches）+ 模糊打分挑最优（ScoreWindowMatch）+
// 从快照回写绑定记录（UpdateRecordFromSnapshot）。权重与阈值常量在 WindowMatchPolicy，
// 这里的判定逻辑与拆分前逐字一致。
using System;
using System.Collections.Generic;

namespace MediaTools.Modules.BossKey
{
    internal static class WindowMatcher
    {
        internal static WindowSnapshot FindBestWindowMatch(WindowRecord record, IntPtr ownHandle)
        {
            if (record == null)
            {
                return null;
            }

            List<WindowSnapshot> candidates =
                WindowEnumerator.GetTopLevelWindowSnapshots(ownHandle, false, true, false);
            WindowSnapshot best = null;
            int bestScore = 0;
            foreach (WindowSnapshot candidate in candidates)
            {
                int score = ScoreWindowMatch(record, candidate);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }

            return bestScore >= WindowMatchPolicy.ThresholdStrong ? best : null;
        }

        internal static WindowSnapshot FindBestWindowMatchByProcess(WindowRecord record, IntPtr ownHandle, bool includeHidden)
        {
            if (record == null)
            {
                return null;
            }

            List<WindowSnapshot> candidates = WindowEnumerator.GetWindowsForRecord(record, ownHandle, includeHidden);
            if (candidates.Count == 0)
            {
                return null;
            }
            if (candidates.Count == 1)
            {
                return candidates[0];
            }

            WindowSnapshot best = null;
            int bestScore = 0;
            foreach (WindowSnapshot candidate in candidates)
            {
                int score = ScoreWindowMatch(record, candidate);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }

            return bestScore >= WindowMatchPolicy.ThresholdWeak ? best : candidates[0];
        }

        internal static bool IsLikelySameWindow(WindowRecord record, WindowSnapshot snapshot)
        {
            return WindowMatchPolicy.IsSame(record, snapshot);
        }

        internal static void UpdateRecordFromSnapshot(WindowRecord record, WindowSnapshot snapshot)
        {
            if (record == null || snapshot == null)
            {
                return;
            }

            record.Hwnd = snapshot.Hwnd.ToInt64();
            record.Title = string.IsNullOrEmpty(snapshot.Title) ? record.Title : snapshot.Title;
            record.ProcessName = string.IsNullOrEmpty(snapshot.ProcessName) ? record.ProcessName : snapshot.ProcessName;
            record.ProcessId = snapshot.ProcessId;
            record.ProcessPath = string.IsNullOrEmpty(snapshot.ProcessPath) ? record.ProcessPath : snapshot.ProcessPath;
            record.ClassName = string.IsNullOrEmpty(snapshot.ClassName) ? record.ClassName : snapshot.ClassName;
        }

        // 改为 public：BossKeyService 对复用同一份快照列表的匹配需要打分。
        // 打分权重与阈值语义不变，仅供「挑最优候选」使用。
        //
        // 权重与阈值已搬到 WindowMatchPolicy（原先硬编码在本方法体里），
        // 这里只做转发：既消除了散落各处的阈值，又保留这个 public 入口，
        // 不破坏既有调用点（FindBestInCandidates 等）。
        internal static int ScoreWindowMatch(WindowRecord record, WindowSnapshot snapshot)
        {
            return WindowMatchPolicy.Score(record, snapshot);
        }

        #region 进程规则匹配（ProcessName + ClassName + ProcessPath）

        /// <summary>
        /// 规则键：三元组拼成的字符串，用于日志与去重判断。
        /// </summary>
        internal static string GetRuleKey(WindowRecord record)
        {
            if (record == null)
            {
                return "";
            }
            return ProcessInfoReader.NormalizeProcessName(record.ProcessName) + "|" +
                (record.ClassName ?? "") + "|" +
                (record.ProcessPath ?? "");
        }

        /// <summary>
        /// 三元组判定：进程名与类名必须一致，路径在双方都有值时也必须一致。
        ///
        /// 与 ScoreWindowMatch 的区别：那个是模糊打分（用于「猜」），
        /// 这个是硬判定（用于「认」）—— 规则匹配宁可漏，不可错，
        /// 认错窗口会导致把无关程序藏起来。
        /// </summary>
        internal static bool RuleMatches(WindowRecord record, WindowSnapshot snapshot)
        {
            if (record == null || snapshot == null)
            {
                return false;
            }

            // 至少要有一个稳定锚点，只有标题的记录不允许走规则匹配
            if (string.IsNullOrEmpty(record.ProcessName) && string.IsNullOrEmpty(record.ProcessPath))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(record.ProcessName) && !string.IsNullOrEmpty(snapshot.ProcessName))
            {
                if (!string.Equals(ProcessInfoReader.NormalizeProcessName(record.ProcessName),
                    ProcessInfoReader.NormalizeProcessName(snapshot.ProcessName), StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            if (!string.IsNullOrEmpty(record.ClassName) && !string.IsNullOrEmpty(snapshot.ClassName))
            {
                if (!string.Equals(record.ClassName, snapshot.ClassName, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            if (!string.IsNullOrEmpty(record.ProcessPath) && !string.IsNullOrEmpty(snapshot.ProcessPath))
            {
                if (!string.Equals(record.ProcessPath, snapshot.ProcessPath, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// 按三元组在顶级窗口里找目标。找不到返回 null（进程可能还没启动）。
        /// 多个候选时用 ScoreWindowMatch 打分取最优（比如 MuMu 有多个 Qt 子窗口）。
        /// </summary>
        internal static WindowSnapshot FindWindowByRule(WindowRecord record, IntPtr ownHandle)
        {
            if (record == null)
            {
                return null;
            }

            // 记录带路径时才去读候选的进程路径，省掉大量 OpenProcess 开销
            bool needPath = !string.IsNullOrEmpty(record.ProcessPath);
            List<WindowSnapshot> candidates =
                WindowEnumerator.GetTopLevelWindowSnapshots(ownHandle, true, false, needPath);
            if (candidates.Count == 0)
            {
                return null;
            }

            WindowSnapshot best = null;
            int bestScore = 0;
            foreach (WindowSnapshot candidate in candidates)
            {
                if (!RuleMatches(record, candidate))
                {
                    continue;
                }
                int score = ScoreWindowMatch(record, candidate);
                if (best == null || score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }

            return best;
        }

        /// <summary>
        /// 在调用方给定的候选快照列表里按三元组找最佳匹配。找不到返回 null。
        ///
        /// 与 FindWindowByRule 的区别：本方法不自己枚举窗口，候选由调用方提供，
        /// 因此多条记录可以复用同一份快照（枚举一次 + 内存匹配），
        /// 避免 O(记录数 × 窗口数)。挑选逻辑与 FindWindowByRule 完全一致：
        /// RuleMatches 硬过滤后按 ScoreWindowMatch 取最高分，不引入阈值/权重变化。
        /// </summary>
        internal static WindowSnapshot FindBestInCandidates(WindowRecord record, List<WindowSnapshot> candidates)
        {
            if (record == null || candidates == null || candidates.Count == 0)
            {
                return null;
            }

            WindowSnapshot best = null;
            int bestScore = 0;
            foreach (WindowSnapshot candidate in candidates)
            {
                if (!RuleMatches(record, candidate))
                {
                    continue;
                }
                int score = ScoreWindowMatch(record, candidate);
                if (best == null || score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }

            return best;
        }

        #endregion
    }
}

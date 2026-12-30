#nullable enable

using System;
using System.Collections.Generic;

namespace MediaTools.Modules.Sorter
{
    /// <summary>按后缀整理位置记录的撤销入口；校验、逐项移回和记录落盘在 Rust sortstate 模块。</summary>
    internal static class ExtensionSortUndo
    {
        internal static bool CanUndo(string path, out string reason)
        {
            var req = new Dictionary<string, object?> { ["path"] = path };
            SortStateNative.WithContext(req);
            var res = SortStateNative.Execute<BoolReasonResponse>("sortstate.extension.can", req);
            reason = res.Reason;
            return res.Can;
        }

        internal static SortUndoResult Undo(string? recordPath, Action<string>? log, Func<bool>? isCancelled)
        {
            var req = new Dictionary<string, object?> { ["path"] = recordPath };
            SortStateNative.WithContext(req);
            Func<int>? cancel = null;
            if (isCancelled != null)
            {
                cancel = () =>
                {
                    try { return isCancelled() ? 1 : 0; }
                    catch { return 3; }
                };
            }
            var res = SortStateNative.Execute<ExtensionUndoResponse>("sortstate.extension.undo", req, cancel);
            if (res.Logs != null)
            {
                foreach (string message in res.Logs) SortManifestStore.SafeLog(log, message);
            }
            return SortStateNative.ToUndoResult(res.Result);
        }
    }
}

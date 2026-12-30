#nullable enable

using System;
using System.Collections.Generic;
using System.IO;

namespace MediaTools.Modules.Sorter
{
    public sealed class SortUndoResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public int RestoredCount { get; set; }
        public int SkippedCount { get; set; }
        public int RotationRestoredCount { get; set; }
        public List<string> SkippedItems { get; set; } = new List<string>();
        public string ManifestPath { get; set; } = string.Empty;
    }

    /// <summary>一键撤销服务；预检、逆序执行、停止落盘与分类副本删除在 Rust sortstate 模块。</summary>
    public sealed class SortUndoService
    {
        private static Dictionary<string, object?> Ctx()
        {
            var req = new Dictionary<string, object?>();
            SortStateNative.WithContext(req);
            return req;
        }

        private static Func<int>? CancellationCallback(Func<bool>? isCancelled)
        {
            if (isCancelled == null) return null;
            return () =>
            {
                try { return isCancelled() ? 1 : 0; }
                catch { return 3; }
            };
        }

        public bool CanUndo(string manifestPath, out string reason)
        {
            var req = Ctx();
            req["path"] = manifestPath;
            var res = SortStateNative.Execute<BoolReasonResponse>("sortstate.undo.can", req);
            reason = res.Reason;
            return res.Can;
        }

        public SortUndoResult Undo(string? manifestPath, Action<string>? log, Func<bool>? isCancelled)
        {
            var req = Ctx();
            req["path"] = manifestPath;
            UndoBeginResponse begin;
            try
            {
                begin = SortStateNative.Execute<UndoBeginResponse>("sortstate.undo.begin", req, CancellationCallback(isCancelled));
            }
            catch (Exception ex)
            {
                var failure = new SortUndoResult
                {
                    Success = false,
                    ManifestPath = manifestPath ?? string.Empty,
                    Message = "撤销已停止：" + ex.Message + "；本次已恢复 0 个原件，已确认 0 项。未确认动作不会自动重试。"
                };
                SortManifestStore.SafeLog(log, failure.Message);
                return failure;
            }
            if (begin.Owner == "extension")
                return ExtensionSortUndo.Undo(manifestPath, log, isCancelled);
            Logs(begin.Logs, log);
            if (begin.Done)
                return SortStateNative.ToUndoResult(begin.Result!);
            ulong sessionId = begin.SessionId;
            string root = begin.Root;
            bool hasCallback = false;
            bool callbackOk = false;
            string? callbackError = null;
            string? callbackStage = null;
            while (true)
            {
                var advanceReq = Ctx();
                advanceReq["sessionId"] = sessionId;
                if (hasCallback)
                {
                    advanceReq["callbackOk"] = callbackOk;
                    advanceReq["callbackError"] = callbackError;
                    advanceReq["callbackStage"] = callbackStage;
                    hasCallback = false;
                    callbackError = null;
                    callbackStage = null;
                }
                UndoAdvanceResponse advance;
                try
                {
                    advance = SortStateNative.Execute<UndoAdvanceResponse>("sortstate.undo.advance", advanceReq,
                        CancellationCallback(isCancelled));
                }
                catch (Exception ex)
                {
                    try
                    {
                        var failReq = new Dictionary<string, object?>
                        {
                            ["sessionId"] = sessionId, ["message"] = ex.Message
                        };
                        var failed = SortStateNative.Execute<UndoAdvanceResponse>("sortstate.undo.fail", failReq);
                        Logs(failed.Logs, log);
                        if (failed.Result != null) return SortStateNative.ToUndoResult(failed.Result);
                    }
                    catch (Exception) { }
                    return new SortUndoResult
                    {
                        Success = false, ManifestPath = begin.ManifestPath,
                        Message = "撤销已停止：" + ex.Message + "；本次已恢复 0 个原件，已确认 0 项。未确认动作不会自动重试。"
                    };
                }
                Logs(advance.Logs, log);
                if (!string.IsNullOrEmpty(advance.Root)) root = advance.Root;
                if (advance.Done) return SortStateNative.ToUndoResult(advance.Result!);
                SortManifestEntry entry = SortStateNative.ToEntry(advance.Waiting!.Entry);
                hasCallback = true;
                if (advance.Action == "archive")
                {
                    try
                    {
                        OrientationFileSafety.RestoreArchive(root, entry);
                        callbackOk = true;
                        callbackStage = "apply";
                    }
                    catch (Exception ex)
                    {
                        callbackOk = false;
                        callbackError = ex.Message;
                        callbackStage = "apply";
                    }
                }
                else
                {
                    IsoBmffRotationEdit? edit = null;
                    try
                    {
                        edit = RequireRotationUndo(entry);
                        callbackOk = true;
                    }
                    catch (Exception ex)
                    {
                        callbackOk = false;
                        callbackError = ex.Message;
                        callbackStage = "check";
                    }
                    if (callbackOk)
                    {
                        try
                        {
                            IsoBmffRotationWriter.Apply(entry.Source, edit!);
                            callbackStage = "apply";
                        }
                        catch (Exception ex)
                        {
                            callbackOk = false;
                            callbackError = ex.Message;
                            callbackStage = "apply";
                        }
                    }
                }
            }
        }

        private static void Logs(List<string>? logs, Action<string>? log)
        {
            if (logs == null) return;
            foreach (string message in logs) SortManifestStore.SafeLog(log, message);
        }

        private static IsoBmffRotationEdit RequireRotationUndo(SortManifestEntry entry)
        {
            if (entry.SourceLength is null || entry.SourceSha256 is null
                || entry.OriginalRotation is not (0 or 90 or 180 or 270)
                || entry.TargetRotation is not (0 or 90 or 180 or 270)
                || entry.OriginalMatrixHex is not { Length: 72 })
                throw new IOException("旋转修正记录不完整：" + entry.Source);
            byte[] originalMatrix;
            try { originalMatrix = Convert.FromHexString(entry.OriginalMatrixHex); }
            catch (FormatException) { throw new IOException("旋转矩阵记录损坏：" + entry.Source); }
            if (originalMatrix.Length != 36
                || !IsoBmffRotationWriter.TryPrepareExact(entry.Source, originalMatrix, out IsoBmffRotationEdit? edit)
                || edit is null || edit.OriginalRotation != entry.TargetRotation.Value
                || edit.TargetRotation != entry.OriginalRotation.Value)
                throw new IOException("当前旋转标记与待还原记录不一致：" + entry.Source);
            var (before, after) = IsoBmffRotationWriter.ComputeIdentities(entry.Source, edit);
            if (before.Length != entry.Length
                || !string.Equals(before.Sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase)
                || after.Length != entry.SourceLength.Value
                || !string.Equals(after.Sha256, entry.SourceSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("旋转还原前后文件指纹与记录不一致：" + entry.Source);
            return edit;
        }

        public static string FindLatestManifest(string root)
        {
            var req = Ctx();
            req["root"] = root;
            return SortStateNative.Execute<ValueResponse>("sortstate.undo.find_latest_manifest", req).Value;
        }
    }
}

#nullable enable

using System;
using System.Collections.Generic;

namespace MediaTools.Modules.Sorter
{
    /// <summary>旧整理目录一次性迁移；迁移状态机与文件动作在 Rust sortstate 模块。</summary>
    public static class SorterStateMigration
    {
        public static string TryMigrate(string root, Action<string>? log = null)
        {
            var req = new Dictionary<string, object?> { ["root"] = root };
            SortStateNative.WithContext(req);
            var res = SortStateNative.Execute<MigrationResponse>("sortstate.migration.try_migrate", req);
            if (res.Logs != null)
            {
                foreach (string message in res.Logs) log?.Invoke(message);
            }
            return res.Result;
        }
    }
}

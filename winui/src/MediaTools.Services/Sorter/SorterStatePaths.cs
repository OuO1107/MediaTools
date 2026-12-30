#nullable enable

using System;
using System.Collections.Generic;
using MediaTools.Core.Logging;

namespace MediaTools.Modules.Sorter
{
    /// <summary>整理状态落盘位置；路径校验与解析在 Rust sortstate 模块。</summary>
    public static class SorterStatePaths
    {
        private const string LegacyBatchesFolder = "_orientation_sort_batches";
        private const string LegacyReportsFolder = "_orientation_sort_reports";
        private const string LegacyLocationsFolderName = "_extension_sort_results";

        public const string LegacyLocationsFolder = LegacyLocationsFolderName;

        public static readonly string[] LegacyFolders =
        {
            LegacyBatchesFolder, LegacyReportsFolder, LegacyLocationsFolderName
        };

        public static readonly (string Legacy, Func<string, string> Target)[] LegacyMappings =
        {
            (LegacyBatchesFolder, Batches),
            (LegacyReportsFolder, Reports),
            (LegacyLocationsFolderName, Locations)
        };

        private static Dictionary<string, object?> Ctx()
        {
            var req = new Dictionary<string, object?>();
            SortStateNative.WithContext(req);
            return req;
        }

        public static string StateRoot
        {
            get
            {
                var res = SortStateNative.Execute<StringWarningResponse>("sortstate.paths.state_root", Ctx());
                if (!string.IsNullOrEmpty(res.Warning)) AppLog.Warn("Sorter", res.Warning!);
                return res.Value;
            }
        }

        public static bool IsValidOverride(string fullPath)
        {
            var req = new Dictionary<string, object?> { ["fullPath"] = fullPath };
            return SortStateNative.Execute<BoolResponse>("sortstate.paths.is_valid_override", req).Value;
        }

        public static string NormalizeRoot(string root)
        {
            var req = new Dictionary<string, object?> { ["root"] = root };
            return SortStateNative.Execute<ValueResponse>("sortstate.paths.normalize_root", req).Value;
        }

        public static string RootKey(string root)
        {
            var req = new Dictionary<string, object?> { ["root"] = root };
            return SortStateNative.Execute<ValueResponse>("sortstate.paths.root_key", req).Value;
        }

        public static string ForRoot(string root)
        {
            var req = Ctx();
            req["root"] = root;
            return SortStateNative.Execute<ValueResponse>("sortstate.paths.for_root", req).Value;
        }

        private static string StateDirectory(string root, string name)
        {
            var req = Ctx();
            req["root"] = root;
            req["name"] = name;
            return SortStateNative.Execute<ValueResponse>("sortstate.paths.state_directory", req).Value;
        }

        public static string Batches(string root) => StateDirectory(root, "batches");
        public static string Reports(string root) => StateDirectory(root, "reports");
        public static string Locations(string root) => StateDirectory(root, "locations");
    }

    /// <summary>整理报告落盘位置；路径检查在 Rust sortstate 模块。</summary>
    public static class SorterReportPaths
    {
        public const string FolderName = "reports";

        private static Dictionary<string, object?> Ctx()
        {
            var req = new Dictionary<string, object?>();
            SortStateNative.WithContext(req);
            return req;
        }

        public static string ReportsRoot =>
            SortStateNative.Execute<ValueResponse>("sortstate.paths.report_root", Ctx()).Value;

        public static string ForDate(DateTimeOffset date)
        {
            var req = Ctx();
            req["year"] = date.Year;
            req["month"] = date.Month;
            req["day"] = date.Day;
            return SortStateNative.Execute<ValueResponse>("sortstate.paths.report_for_date", req).Value;
        }

        public static string Today =>
            SortStateNative.Execute<ValueResponse>("sortstate.paths.report_today", Ctx()).Value;

        public static string EnsureToday() =>
            SortStateNative.Execute<ValueResponse>("sortstate.paths.report_ensure_today", Ctx()).Value;

        public static string EnsureDirectory(string directory)
        {
            var req = Ctx();
            req["value"] = directory;
            return SortStateNative.Execute<ValueResponse>("sortstate.paths.report_ensure_directory", req).Value;
        }

        public static string NewPath(string directory, string prefix, string extension)
        {
            var req = Ctx();
            req["directory"] = directory;
            req["prefix"] = prefix;
            req["extension"] = extension;
            return SortStateNative.Execute<ValueResponse>("sortstate.paths.report_new_path", req).Value;
        }

        internal static string Check(string path)
        {
            var req = Ctx();
            req["value"] = path;
            return SortStateNative.Execute<ValueResponse>("sortstate.paths.report_check", req).Value;
        }
    }
}

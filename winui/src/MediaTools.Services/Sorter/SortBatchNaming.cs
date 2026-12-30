#nullable enable

using System;

namespace MediaTools.Modules.Sorter
{
    /// <summary>归类文件夹命名规则的薄封接；规则与校验均在 Rust sortstate 模块。</summary>
    public static class SortBatchNaming
    {
        public const string DefaultHorizontalFolderName = "横版素材";
        public const string DefaultVerticalFolderName = "竖版素材";

        public static string BaseName(string? batchNameOrPath)
        {
            var req = new System.Collections.Generic.Dictionary<string, object?>
            {
                ["batchNameOrPath"] = batchNameOrPath
            };
            return SortStateNative.Execute<ValueResponse>("sortstate.naming.base_name", req).Value;
        }

        public static string CategoryFolderName(string batchNameOrPath, MediaOrientation category,
            string? horizontalFolderName = null, string? verticalFolderName = null)
        {
            var req = new System.Collections.Generic.Dictionary<string, object?>
            {
                ["batchNameOrPath"] = batchNameOrPath,
                ["category"] = (int)category,
                ["horizontalFolderName"] = horizontalFolderName,
                ["verticalFolderName"] = verticalFolderName
            };
            return SortStateNative.Execute<ValueResponse>("sortstate.naming.category_folder_name", req).Value;
        }

        public static string ExtensionFolderName(string batchNameOrPath, string filePath)
        {
            var req = new System.Collections.Generic.Dictionary<string, object?>
            {
                ["batchNameOrPath"] = batchNameOrPath,
                ["filePath"] = filePath
            };
            return SortStateNative.Execute<ValueResponse>("sortstate.naming.extension_folder_name", req).Value;
        }

        public static bool IsVideoBucketSuffix(string folderName, string? horizontalFolderName = null,
            string? verticalFolderName = null)
        {
            var req = new System.Collections.Generic.Dictionary<string, object?>
            {
                ["folderName"] = folderName,
                ["horizontalFolderName"] = horizontalFolderName,
                ["verticalFolderName"] = verticalFolderName
            };
            return SortStateNative.Execute<BoolResponse>("sortstate.naming.is_video_bucket_suffix", req).Value;
        }

        public static string CategoryFolderSuffix(MediaOrientation category, string? horizontalFolderName = null,
            string? verticalFolderName = null)
        {
            var req = new System.Collections.Generic.Dictionary<string, object?>
            {
                ["category"] = (int)category,
                ["horizontalFolderName"] = horizontalFolderName,
                ["verticalFolderName"] = verticalFolderName
            };
            return SortStateNative.Execute<ValueResponse>("sortstate.naming.category_folder_suffix", req).Value;
        }

        public static string NormalizeFolderName(string? value, string fallback)
        {
            var req = new System.Collections.Generic.Dictionary<string, object?>
            {
                ["value"] = value,
                ["fallback"] = fallback
            };
            return SortStateNative.Execute<ValueResponse>("sortstate.naming.normalize_folder_name", req).Value;
        }

        public static (string Horizontal, string Vertical) NormalizeOrientationFolderNames(
            string? horizontalFolderName, string? verticalFolderName)
        {
            var req = new System.Collections.Generic.Dictionary<string, object?>
            {
                ["horizontalFolderName"] = horizontalFolderName,
                ["verticalFolderName"] = verticalFolderName
            };
            var res = SortStateNative.Execute<NormalizeOrientationResponse>("sortstate.naming.normalize_orientation_folder_names", req);
            return (res.Horizontal, res.Vertical);
        }

        public static string CoerceFolderName(string? value, string fallback)
        {
            var req = new System.Collections.Generic.Dictionary<string, object?>
            {
                ["value"] = value,
                ["fallback"] = fallback
            };
            return SortStateNative.Execute<ValueResponse>("sortstate.naming.coerce_folder_name", req).Value;
        }

        public static bool TryNormalizeFolderName(string? value, out string normalized, out string error)
        {
            var req = new System.Collections.Generic.Dictionary<string, object?>
            {
                ["batchNameOrPath"] = value
            };
            var res = SortStateNative.Execute<TryNormalizeResponse>("sortstate.naming.try_normalize_folder_name", req);
            normalized = res.Normalized;
            error = res.Error;
            return res.Ok;
        }
    }
}

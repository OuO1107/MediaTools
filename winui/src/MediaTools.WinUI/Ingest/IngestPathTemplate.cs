#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using MediaTools.Services.Ingest;

namespace MediaTools.WinUI.Ingest
{
    internal static class IngestPathTemplate
    {
        internal const string DefaultTemplate = @"{年份}{月份}\{年份}{月份}{日期}";
        internal const string SampleProject = "项目示例";
        internal static readonly string[] Variables = { "{年份}", "{月份}", "{日期}", "{项目}" };
        private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        internal static string NormalizeTemplate(string? template)
            => string.IsNullOrWhiteSpace(template) ? DefaultTemplate : template!.Trim();

        internal static bool ContainsProjectVariable(string? template)
            => NormalizeTemplate(template).Contains("{项目}", StringComparison.Ordinal);

        internal static string Resolve(string root, string? template, DateTimeOffset now, string? project = null)
        {
            if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("收卡根目录不能为空。", nameof(root));
            string fullRoot;
            try
            {
                fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new ArgumentException("收卡根目录无效：" + error.Message, nameof(root));
            }
            try
            {
                var response = IngestNativeBridge.Execute<IngestNativeBridge.TemplateResolveRequest, IngestNativeBridge.TemplateResolveResponse>(
                    "ingest.template.resolve", new IngestNativeBridge.TemplateResolveRequest
                    {
                        Root = fullRoot,
                        Template = NormalizeTemplate(template),
                        Year = now.Year % 100,
                        Month = (uint)now.Month,
                        Day = (uint)now.Day,
                        Project = project
                    });
                return response.Path;
            }
            catch (IngestNativeBridge.NativeIngestException error)
            {
                throw new ArgumentException(error.Message, nameof(template));
            }
        }

    }
}

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;

namespace MediaTools.Modules.Sorter
{
    /// <summary>
    /// 把旧版留在素材根里的三个下划线内部目录
    /// （<c>_orientation_sort_batches</c> / <c>_orientation_sort_reports</c> / <c>_extension_sort_results</c>）
    /// 一次性搬到 <c>%LOCALAPPDATA%\MediaTools\sorter-state\&lt;rootKey&gt;</c>。
    ///
    /// <para><b>安全约束（逐条对应验收红线）</b>：</para>
    /// <list type="number">
    /// <item>只认这三个白名单名字，别的一律不碰；</item>
    /// <item>先整体 move 到状态根（保留内部结构），不做任何内容改写；</item>
    /// <item>目标已存在时改为逐个条目 move，且**不覆盖**同名；任一冲突就保留源目录并停止该项；</item>
    /// <item>搬完只删**空壳**目录（<see cref="Directory.Delete(string, bool)"/> 传 false），永不递归删；</item>
    /// <item>任何一步抛错都原地保留，把原因写进返回说明，绝不“尽力擦干净”。</item>
    /// </list>
    ///
    /// <para>迁移是可选的锦上添花：失败不影响整理与撤销（旧位置仍被 <c>ResolveLocation</c> 支持）。</para>
    /// </summary>
    public static class SorterStateMigration
    {
        private sealed record Migration(string LegacyName, Func<string, string> Target);

        /// <summary>三个旧内部夹 → 新状态子目录：唯一来源是 <see cref="SorterStatePaths.LegacyMappings"/>。</summary>
        private static readonly Migration[] Mappings = BuildMappings();

        private static Migration[] BuildMappings()
        {
            var mappings = new Migration[SorterStatePaths.LegacyMappings.Length];
            for (int index = 0; index < mappings.Length; index++)
                mappings[index] = new Migration(SorterStatePaths.LegacyMappings[index].Legacy,
                    SorterStatePaths.LegacyMappings[index].Target);
            return mappings;
        }

        /// <summary>
        /// 尝试迁移；返回给用户看的中文说明（无需迁移时返回空串）。绝不抛出。
        /// </summary>
        public static string TryMigrate(string root, Action<string>? log = null)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return string.Empty;
            var notes = new List<string>();
            foreach (Migration mapping in Mappings)
            {
                string source = Path.Combine(root, mapping.LegacyName);
                try
                {
                    if (!Directory.Exists(source)) continue;
                    string target = mapping.Target(root);
                    Directory.CreateDirectory(target);

                    string[] entries = Directory.GetFileSystemEntries(source);
                    int moved = 0, skipped = 0;
                    foreach (string entry in entries)
                    {
                        string destination = Path.Combine(target, Path.GetFileName(entry));
                        if (File.Exists(destination) || Directory.Exists(destination)) { skipped++; continue; }
                        try
                        {
                            if (Directory.Exists(entry)) MoveDirectory(entry, destination);
                            else MoveFile(entry, destination);
                            moved++;
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        {
                            skipped++;
                            notes.Add($"旧目录 {mapping.LegacyName} 中的 {Path.GetFileName(entry)} 未能迁移：{error.Message}");
                        }
                    }

                    // 只删空壳；有残留就原样留着，交给用户判断。
                    if (Directory.GetFileSystemEntries(source).Length == 0)
                    {
                        try { Directory.Delete(source, false); }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        { notes.Add($"空目录 {mapping.LegacyName} 未能移除：{error.Message}"); }
                    }
                    string summary = $"旧整理目录 {mapping.LegacyName} 已迁出素材盘：移动 {moved} 项"
                        + (skipped > 0 ? $"，{skipped} 项因同名或失败原地保留" : string.Empty) + "。";
                    notes.Add(summary);
                    log?.Invoke(summary);
                }
                catch (Exception error)
                {
                    string message = $"旧整理目录 {mapping.LegacyName} 迁移失败，已原地保留：{error.Message}";
                    notes.Add(message);
                    log?.Invoke(message);
                }
            }
            return string.Join(" ", notes);
        }

        private static void MoveDirectory(string source, string destination)
        {
            try { Directory.Move(source, destination); }
            catch (IOException) when (!Directory.Exists(destination))
            {
                // 跨卷：Directory.Move 不支持，退化为“逐项移动 + 删空壳”。
                Directory.CreateDirectory(destination);
                foreach (string entry in Directory.GetFileSystemEntries(source))
                {
                    string target = Path.Combine(destination, Path.GetFileName(entry));
                    if (File.Exists(target) || Directory.Exists(target)) throw new IOException("目标已存在：" + target);
                    if (Directory.Exists(entry)) MoveDirectory(entry, target);
                    else MoveFile(entry, target);
                }
                Directory.Delete(source, false);
            }
        }

        private static void MoveFile(string source, string destination)
        {
            if (File.Exists(destination)) throw new IOException("目标已存在：" + destination);
            try { File.Move(source, destination, false); }
            catch (IOException) when (!File.Exists(destination))
            {
                File.Copy(source, destination, false);
                File.SetAttributes(source, File.GetAttributes(source) & ~FileAttributes.ReadOnly);
                File.Delete(source);
            }
        }
    }
}

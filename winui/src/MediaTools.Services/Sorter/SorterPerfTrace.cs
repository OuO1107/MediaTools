#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace MediaTools.Modules.Sorter
{
    /// <summary>仅在 MEDIATOOLS_SORTER_PERF=1 时累计整理管线分段耗时，默认关闭。</summary>
    public static class SorterPerfTrace
    {
        private sealed class Bucket
        {
            internal long Ticks;
            internal long Count;
        }

        public static bool Enabled { get; } = Environment.GetEnvironmentVariable("MEDIATOOLS_SORTER_PERF") == "1";
        private static readonly ConcurrentDictionary<string, Bucket> Buckets = new(StringComparer.Ordinal);

        internal static long Start() => Enabled ? Stopwatch.GetTimestamp() : 0;

        internal static void Stop(string stage, long started)
        {
            if (!Enabled) return;
            Bucket bucket = Buckets.GetOrAdd(stage, static _ => new Bucket());
            Interlocked.Add(ref bucket.Ticks, Stopwatch.GetTimestamp() - started);
            Interlocked.Increment(ref bucket.Count);
        }

        internal static void Count(string stage)
        {
            if (!Enabled) return;
            Interlocked.Increment(ref Buckets.GetOrAdd(stage, static _ => new Bucket()).Count);
        }

        public static IReadOnlyDictionary<string, (double Milliseconds, long Count)> Snapshot()
        {
            var result = new SortedDictionary<string, (double, long)>(StringComparer.Ordinal);
            foreach (var pair in Buckets)
                result[pair.Key] = (Interlocked.Read(ref pair.Value.Ticks) * 1000.0 / Stopwatch.Frequency, Interlocked.Read(ref pair.Value.Count));
            return result;
        }

        public static void Reset() => Buckets.Clear();
    }
}

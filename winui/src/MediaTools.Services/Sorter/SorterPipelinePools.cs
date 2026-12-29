#nullable enable

using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace MediaTools.Modules.Sorter
{
    /// <summary>整理管线分池限流：解码、推理、写盘、校验各自独立配额，互不抢占。</summary>
    internal sealed class SorterPool : IDisposable
    {
        private readonly SemaphoreSlim _slots;

        internal SorterPool(int capacity)
        {
            Capacity = Math.Max(1, capacity);
            _slots = new SemaphoreSlim(Capacity, Capacity);
        }

        internal int Capacity { get; }

        internal Lease Enter(Func<bool>? isCancelled)
        {
            while (!_slots.Wait(50))
                if (isCancelled?.Invoke() == true) throw new OperationCanceledException("用户已取消。");
            return new Lease(_slots);
        }

        public void Dispose() => _slots.Dispose();

        internal readonly struct Lease : IDisposable
        {
            private readonly SemaphoreSlim? _slots;
            internal Lease(SemaphoreSlim slots) => _slots = slots;
            public void Dispose() => _slots?.Release();
        }
    }

    internal sealed class SorterCopyPools : IDisposable
    {
        internal SorterCopyPools(string root, int workers)
        {
            int requested = Math.Clamp(workers, 1, 32);
            bool? seekPenalty = SorterStorage.IncursSeekPenalty(root);
            Rotational = seekPenalty == true;
            int cores = Environment.ProcessorCount;
            // 校验以 SHA-256 计算为主，按物理核量级并行；写盘单独限流，机械盘只留少量顺序写。
            int verify = Rotational ? Math.Clamp(cores / 2, 2, 6) : Math.Clamp(cores / 2 + 2, 4, 12);
            int write = Rotational ? 2 : seekPenalty == false ? 4 : 3;
            Verify = new SorterPool(Math.Min(requested, verify));
            Write = new SorterPool(Math.Min(requested, write));
            Workers = Math.Min(requested, Verify.Capacity + Write.Capacity);
        }

        internal bool Rotational { get; }
        internal int Workers { get; }
        internal SorterPool Verify { get; }
        internal SorterPool Write { get; }

        public void Dispose()
        {
            Verify.Dispose();
            Write.Dispose();
        }
    }

    internal static class SorterStorage
    {
        internal static bool IsLocalFixed(string path)
        {
            try
            {
                string? root = Path.GetPathRoot(Path.GetFullPath(path));
                return root is { Length: >= 3 } && root[1] == ':' && new DriveInfo(root).DriveType == DriveType.Fixed;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }

        internal static bool? IncursSeekPenalty(string path)
        {
            if (!OperatingSystem.IsWindows()) return null;
            try
            {
                string? root = Path.GetPathRoot(Path.GetFullPath(path));
                if (root is not { Length: >= 3 } || root[1] != ':') return null;
                using SafeFileHandle handle = CreateFileW(@"\\.\" + root.Substring(0, 2), 0, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (handle.IsInvalid) return null;
                byte[] input = new byte[12];
                input[0] = 7; // StorageDeviceSeekPenaltyProperty
                byte[] output = new byte[16];
                if (!DeviceIoControl(handle, 0x002D1400, input, input.Length, output, output.Length, out int returned, IntPtr.Zero)
                    || returned < 9) return null;
                return output[8] != 0;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
            {
                return null;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security,
            uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize,
            byte[] output, int outputSize, out int returned, IntPtr overlapped);
    }

    internal static class SorterHash
    {
        private const int BufferSize = 256 * 1024;

        /// <summary>从文件开头完整计算 SHA-256；返回实际读取字节数。</summary>
        internal static string Sha256(SafeFileHandle handle, out long length)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long offset = 0;
                int read;
                while ((read = RandomAccess.Read(handle, buffer.AsSpan(0, BufferSize), offset)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    offset += read;
                }
                length = offset;
                return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
    }
}

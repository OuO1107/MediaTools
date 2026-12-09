#nullable enable
using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace MediaTools.Services.Ingest;

public sealed record Sha256VerificationResult(string SourcePath, string DestinationPath, string SourceHash,
    string DestinationHash, long SourceLength, long DestinationLength, bool Passed, string Message);

/// <summary>真实逐文件读源与最终副本，采用 SHA-256 和长度双重核验。</summary>
public static class Sha256IngestVerifier
{
    public static async Task<Sha256VerificationResult> VerifyAsync(string source, string destination,
        CancellationToken cancellation = default)
    {
        await using var sourceStream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await VerifyAsync(sourceStream, source, destination, cancellation).ConfigureAwait(false);
    }

    public static async Task<Sha256VerificationResult> VerifyAsync(FileStream sourceStream, string source,
        string destination, CancellationToken cancellation = default, Action<long, long>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(sourceStream);
        if (!sourceStream.CanRead || sourceStream.CanWrite)
            throw new ArgumentException("源流必须只读。", nameof(sourceStream));
        sourceStream.Position = 0;
        long sourceLength = sourceStream.Length;
        await using var destinationStream = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        long destinationLength = destinationStream.Length;
        long total = sourceLength + destinationLength;
        long bytesRead = 0;
        async Task<string> HashAsync(Stream stream)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[1024 * 1024];
            int count;
            while ((count = await stream.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, count);
                bytesRead += count;
                progress?.Invoke(bytesRead, total);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        string sourceHash = await HashAsync(sourceStream).ConfigureAwait(false);
        string destinationHash = await HashAsync(destinationStream).ConfigureAwait(false);
        bool passed = sourceLength == destinationLength && sourceHash == destinationHash;
        return new(source, destination, sourceHash, destinationHash, sourceLength, destinationLength, passed,
            passed ? "SHA-256 与文件长度一致" : "SHA-256 或文件长度不一致");
    }
}

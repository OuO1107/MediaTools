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
        string destination, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(sourceStream);
        if (!sourceStream.CanRead || sourceStream.CanWrite)
            throw new ArgumentException("源流必须只读。", nameof(sourceStream));
        sourceStream.Position = 0;
        long sourceLength = sourceStream.Length;
        await using var destinationStream = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        string sourceHash = Convert.ToHexString(await SHA256.HashDataAsync(sourceStream, cancellation).ConfigureAwait(false));
        long destinationLength = destinationStream.Length;
        string destinationHash = Convert.ToHexString(await SHA256.HashDataAsync(destinationStream, cancellation).ConfigureAwait(false));
        bool passed = sourceLength == destinationLength && sourceHash == destinationHash;
        return new(source, destination, sourceHash, destinationHash, sourceLength, destinationLength, passed,
            passed ? "SHA-256 与文件长度一致" : "SHA-256 或文件长度不一致");
    }
}

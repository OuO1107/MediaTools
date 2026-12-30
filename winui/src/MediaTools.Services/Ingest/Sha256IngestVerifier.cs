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
        var request = new IngestNativeBridge.VerifyFileRequest
        {
            SourcePath = Path.GetFullPath(source),
            DestinationPath = Path.GetFullPath(destination)
        };
        var result = await Task.Run(() => IngestNativeBridge.Execute<IngestNativeBridge.VerifyFileRequest, IngestNativeBridge.VerifyFileResponse>(
            "ingest.verify.file", request, () => cancellation.IsCancellationRequested ? 1 : 0), cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (result.Missing) throw new FileNotFoundException("找不到已发布的副本。", destination);
        if (!result.Passed && result.SourceHash.Length == 0)
        {
            if (!File.Exists(source)) throw new FileNotFoundException(result.Error, source);
            throw new IOException(result.Error);
        }
        return new(source, destination, result.SourceHash, result.DestinationHash,
            result.SourceLength, result.DestinationLength, result.Passed,
            result.Passed ? "SHA-256 与文件长度一致" : result.Error);
    }

    public static async Task<Sha256VerificationResult> VerifyAsync(FileStream sourceStream, string source,
        string destination, CancellationToken cancellation = default, Action<long, long>? progress = null,
        Func<string, FileStream>? openDestination = null, Action<FileStream>? onOpened = null)
    {
        ArgumentNullException.ThrowIfNull(sourceStream);
        if (!sourceStream.CanRead || sourceStream.CanWrite)
            throw new ArgumentException("源流必须只读。", nameof(sourceStream));
        sourceStream.Position = 0;
        long sourceLength = sourceStream.Length;
        await using var destinationStream = openDestination?.Invoke(destination) ?? new FileStream(destination,
            FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (destinationStream.CanWrite || !destinationStream.CanRead) throw new IOException("副本流必须只读。");
        onOpened?.Invoke(destinationStream);
        long destinationLength = destinationStream.Length;
        long total = sourceLength + destinationLength;
        progress?.Invoke(0, total);
        long bytesRead = 0;
        async Task<string> HashAsync(Stream stream)
        {
            long expected = stream.Length;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[1024 * 1024];
            int count;
            while ((count = await stream.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, count);
                bytesRead += count;
                progress?.Invoke(bytesRead, total);
            }
            if (stream.Position != expected || stream.Length != expected)
                throw new EndOfStreamException("未完整读完文件，无法判断校验结果。");
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        string sourceHash = await HashAsync(sourceStream).ConfigureAwait(false);
        string destinationHash = await HashAsync(destinationStream).ConfigureAwait(false);
        bool passed = sourceLength == destinationLength && sourceHash == destinationHash;
        return new(source, destination, sourceHash, destinationHash, sourceLength, destinationLength, passed,
            passed ? "SHA-256 与文件长度一致" : "SHA-256 或文件长度不一致");
    }
}

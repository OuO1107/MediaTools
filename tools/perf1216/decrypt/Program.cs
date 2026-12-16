using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using MediaTools.Services.Resolve;

if (args.Length != 3) throw new ArgumentException("sample source root output directory required");
if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT")))
    throw new InvalidOperationException("Real decrypt benchmark must run without isolation restriction, against only the explicit evidence copy.");

string source = Path.GetFullPath(args[0]);
string root = Path.GetFullPath(args[1]);
string output = Path.GetFullPath(args[2]);
if (!File.Exists(source) || !File.Exists(Path.Combine(root, "revision.txt"))) throw new FileNotFoundException("Exact source/sample missing.");
Directory.CreateDirectory(output);

string sourceHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
var results = new List<object>();
var components = Stage4DraftReader.AllComponents;
for (int round = 0; round < 5; round++)
{
    string testCopy = Path.Combine(output, $"encrypted-{round}.json");
    File.Copy(source, testCopy, overwrite: false);
    string beforeHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(testCopy)));
    var watch = Stopwatch.StartNew();
    Stage4DraftText result = Stage4DraftReader.Read(testCopy);
    watch.Stop();
    string afterHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(testCopy)));
    if (!result.Decrypted || !result.Text.AsSpan().TrimStart().StartsWith("{".AsSpan(), StringComparison.Ordinal))
        throw new InvalidDataException("Decrypt did not return plain JSON.");
    if (beforeHash != afterHash || beforeHash != sourceHash) throw new IOException("Encrypted sample bytes changed.");
    results.Add(new { round = round + 1, elapsed_ms = watch.Elapsed.TotalMilliseconds, decrypted = result.Decrypted,
        component = result.Component, json_bytes = System.Text.Encoding.UTF8.GetByteCount(result.Text),
        encrypted_sha256 = afterHash });
}

var report = new { source_revision = File.ReadAllText(Path.Combine(root, "revision.txt")).Trim(),
    source_sha256 = sourceHash, sample_bytes = new FileInfo(source).Length, components = components.Select(Path.GetFileName).ToArray(),
    sample_stays_encrypted = true, scope = "one explicit copied evidence sample; no user-library scan; five distinct paths force cache miss",
    results };
File.WriteAllText(Path.Combine(output, "decrypt-results.json"), JsonSerializer.Serialize(report,
    new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"revision={report.source_revision} sample_sha256={sourceHash} component_count={components.Length} rounds={results.Count} output={Path.Combine(output, "decrypt-results.json")}");

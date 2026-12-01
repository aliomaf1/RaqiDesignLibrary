namespace RaqiDesignLibrary.Core;

public enum BatchStatus { Ready, Running, Paused, Completed, CompletedWithErrors, Failed }
public enum FileStatus { Pending, Completed, Failed, Missing }
public enum IndexStage { Discovering, Hashing, Finished }

public sealed class BatchManifest
{
    public int SchemaVersion { get; set; } = 1;
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string SourceRoot { get; set; } = "";
    public bool IncludeSubdirectories { get; set; } = true;
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
    public BatchStatus Status { get; set; } = BatchStatus.Ready;
    public bool DiscoveryComplete { get; set; }
    public int IgnoredFiles { get; set; }
    public int IgnoredBackups { get; set; }
    public string? LastError { get; set; }
    public List<ScanIssue> ScanIssues { get; set; } = [];
}

public sealed class IndexedFile
{
    public string Id { get; set; } = "";
    public string FullPath { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public long Length { get; set; }
    public DateTime LastWriteUtc { get; set; }
    public FileStatus Status { get; set; } = FileStatus.Pending;
    public string? Sha256 { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed record ScanIssue(string Path, string Message);
public sealed record BatchSnapshot(BatchManifest Manifest, List<IndexedFile> Files);
public sealed record DuplicateGroup(string Sha256, long Length, IReadOnlyList<IndexedFile> Files);

public sealed record IndexProgress(
    IndexStage Stage,
    int TotalFiles,
    int ProcessedFiles,
    int ErrorFiles,
    long TotalBytes,
    long ProcessedBytes,
    string CurrentPath,
    string Message,
    IndexedFile? File = null);

public interface IBatchStore
{
    string DataRoot { get; }
    Task<BatchSnapshot> CreateBatchAsync(string sourceRoot, bool includeSubdirectories = true, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<BatchManifest>> ListBatchesAsync(CancellationToken cancellationToken = default);
    Task<BatchSnapshot> LoadBatchAsync(string batchId, CancellationToken cancellationToken = default);
    Task SaveManifestAsync(BatchManifest manifest, CancellationToken cancellationToken = default);
    Task SaveFileAsync(string batchId, IndexedFile file, CancellationToken cancellationToken = default);
    IDisposable AcquireBatchLock(string batchId);
}

public static class DuplicateFinder
{
    public static IReadOnlyList<DuplicateGroup> Find(IEnumerable<IndexedFile> files) => files
        .Where(file => file.Status == FileStatus.Completed && file.Sha256 is { Length: 64 })
        .GroupBy(file => (file.Length, Hash: file.Sha256!.ToUpperInvariant()))
        .Where(group => group.Count() > 1)
        .OrderByDescending(group => group.Count())
        .ThenBy(group => group.Key.Hash, StringComparer.Ordinal)
        .Select(group => new DuplicateGroup(group.Key.Hash, group.Key.Length,
            group.OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray()))
        .ToArray();
}

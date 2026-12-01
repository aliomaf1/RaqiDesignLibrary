using System.Text.Json;
using System.Text.Json.Serialization;

namespace RaqiDesignLibrary.Core;

/// <summary>Independent, durable checkpoints keep a partial batch resumable without external packages.</summary>
public sealed class JsonBatchStore : IBatchStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string DataRoot { get; }
    private string BatchesRoot => Path.Combine(DataRoot, "Batches");

    public JsonBatchStore(string dataRoot) => DataRoot = LocalPathPolicy.EnsureLocalDirectory(dataRoot, false);

    public async Task<BatchSnapshot> CreateBatchAsync(string sourceRoot, bool includeSubdirectories = true,
        CancellationToken cancellationToken = default)
    {
        var source = LocalPathPolicy.EnsureLocalDirectory(sourceRoot);
        EnsureStoreSafe();
        var manifest = new BatchManifest { SourceRoot = source, IncludeSubdirectories = includeSubdirectories };
        var directory = GetBatchDirectory(manifest.Id);
        Directory.CreateDirectory(Path.Combine(directory, "Files"));
        await SaveManifestAsync(manifest, cancellationToken);
        return new BatchSnapshot(manifest, []);
    }

    public async Task<IReadOnlyList<BatchManifest>> ListBatchesAsync(CancellationToken cancellationToken = default)
    {
        EnsureStoreSafe();
        if (!Directory.Exists(BatchesRoot)) return [];
        var batches = new List<BatchManifest>();
        foreach (var directory in Directory.EnumerateDirectories(BatchesRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = Path.GetFileName(directory);
            if (!IsHexId(id, 32) || LocalPathPolicy.IsReparsePoint(directory)) continue;
            var manifestPath = Path.Combine(directory, "batch.json");
            if (!File.Exists(manifestPath)) continue;
            try
            {
                var manifest = await ReadJsonAsync<BatchManifest>(manifestPath, cancellationToken);
                ValidateManifest(manifest, id);
                batches.Add(manifest);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException or UnauthorizedAccessException)
            {
                batches.Add(new BatchManifest
                {
                    Id = id, SourceRoot = "فهرس غير قابل للقراءة", Status = BatchStatus.Failed,
                    LastError = ex.Message, CreatedUtc = Directory.GetCreationTimeUtc(directory)
                });
            }
        }
        return batches.OrderByDescending(batch => batch.CreatedUtc).ToArray();
    }

    public async Task<BatchSnapshot> LoadBatchAsync(string batchId, CancellationToken cancellationToken = default)
    {
        EnsureStoreSafe();
        var directory = GetBatchDirectory(batchId);
        LocalPathPolicy.EnsureLocalDirectory(directory);
        var manifest = await ReadJsonAsync<BatchManifest>(Path.Combine(directory, "batch.json"), cancellationToken);
        ValidateManifest(manifest, batchId);
        var files = new List<IndexedFile>();
        var filesDirectory = Path.Combine(directory, "Files");
        if (!Directory.Exists(filesDirectory)) return new BatchSnapshot(manifest, files);
        LocalPathPolicy.EnsureLocalDirectory(filesDirectory);
        foreach (var entry in Directory.EnumerateFiles(filesDirectory, "*.json"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var file = await ReadJsonAsync<IndexedFile>(entry, cancellationToken);
                ValidateFile(file, manifest.SourceRoot);
                if (DesignFilePolicy.IsBackup(file.FullPath)) continue;
                if (!string.Equals(Path.GetFileNameWithoutExtension(entry), file.Id, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("اسم سجل الملف لا يطابق هويته.");
                files.Add(file);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException or UnauthorizedAccessException)
            {
                manifest.ScanIssues.Add(new ScanIssue(entry,
                    "تعذر تحميل نقطة حفظ. سيعاد فحص ملف المصدر في التشغيل القادم: " + ex.Message));
            }
        }
        return new BatchSnapshot(manifest, files);
    }

    public async Task SaveManifestAsync(BatchManifest manifest, CancellationToken cancellationToken = default)
    {
        EnsureStoreSafe();
        ValidateManifest(manifest, manifest.Id);
        manifest.UpdatedUtc = DateTimeOffset.UtcNow;
        await WriteAtomicAsync(Path.Combine(GetBatchDirectory(manifest.Id), "batch.json"), manifest, cancellationToken);
    }

    public async Task SaveFileAsync(string batchId, IndexedFile file, CancellationToken cancellationToken = default)
    {
        EnsureStoreSafe();
        if (!IsHexId(file.Id, 64) || file.Id != LocalPathPolicy.CreateFileId(file.FullPath))
            throw new InvalidDataException("هوية سجل الملف غير صحيحة.");
        var directory = Path.Combine(GetBatchDirectory(batchId), "Files");
        LocalPathPolicy.EnsureLocalDirectory(directory);
        await WriteAtomicAsync(Path.Combine(directory, file.Id + ".json"), file, cancellationToken);
    }

    public IDisposable AcquireBatchLock(string batchId)
    {
        EnsureStoreSafe();
        var directory = GetBatchDirectory(batchId);
        LocalPathPolicy.EnsureLocalDirectory(directory);
        var lockPath = Path.Combine(directory, ".batch.lock");
        LocalPathPolicy.EnsureNoReparseAncestors(lockPath);
        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new IOException("تعذر حجز الدفعة. قد تكون قيد المعالجة في نافذة أخرى؛ أوقفها ثم حاول مجددًا.", ex);
        }
    }

    private void EnsureStoreSafe()
    {
        LocalPathPolicy.EnsureLocalDirectory(DataRoot, false);
        LocalPathPolicy.EnsureLocalDirectory(BatchesRoot, false);
    }

    private string GetBatchDirectory(string batchId)
    {
        if (!IsHexId(batchId, 32)) throw new ArgumentException("معرّف الدفعة غير صالح.");
        return Path.Combine(BatchesRoot, batchId);
    }

    private static bool IsHexId(string? id, int length) => id is not null && id.Length == length && id.All(Uri.IsHexDigit);

    private static void ValidateManifest(BatchManifest manifest, string expectedId)
    {
        if (manifest.SchemaVersion != 1)
            throw new InvalidDataException("إصدار هذا الفهرس غير مدعوم. لا تفتحه بإصدار أقدم من البرنامج.");
        if (!IsHexId(manifest.Id, 32) || manifest.Id != expectedId || !Enum.IsDefined(manifest.Status))
            throw new InvalidDataException("بيانات تعريف الدفعة غير صحيحة.");
        LocalPathPolicy.EnsureLocalDirectory(manifest.SourceRoot, false);
        manifest.ScanIssues ??= [];
    }

    private static void ValidateFile(IndexedFile file, string sourceRoot)
    {
        if (!IsHexId(file.Id, 64) || !Path.IsPathFullyQualified(file.FullPath) ||
            !LocalPathPolicy.IsWithin(file.FullPath, sourceRoot) ||
            !DesignFilePolicy.IsSupportedDesign(file.FullPath) ||
            file.Id != LocalPathPolicy.CreateFileId(file.FullPath) || file.Length < 0 || !Enum.IsDefined(file.Status))
            throw new InvalidDataException("سجل ملف غير صالح أو خارج مجلد المصدر.");
        if (file.Status == FileStatus.Completed && !IsHexId(file.Sha256, 64))
            throw new InvalidDataException("ملف مكتمل بلا تجزئة SHA-256 صالحة.");
        file.RelativePath = Path.GetRelativePath(sourceRoot, file.FullPath);
    }

    private static async Task<T> ReadJsonAsync<T>(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                LocalPathPolicy.EnsureNoReparseAncestors(path);
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    16384, FileOptions.Asynchronous | FileOptions.SequentialScan);
                return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken)
                    ?? throw new InvalidDataException("ملف الفهرس فارغ: " + path);
            }
            catch (Exception ex) when (attempt < 5 &&
                (IsTemporarySharingFailure(ex) || ex is FileNotFoundException))
            {
                await Task.Delay(25 * (1 << attempt), cancellationToken);
            }
        }
    }

    private static async Task WriteAtomicAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(path)!;
        LocalPathPolicy.EnsureLocalDirectory(directory, false);
        Directory.CreateDirectory(directory);
        LocalPathPolicy.EnsureNoReparseAncestors(path);
        var temporaryPath = Path.Combine(directory, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 16384, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, value, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            LocalPathPolicy.EnsureNoReparseAncestors(path);
            // Windows ReplaceFile supports open readers that share deletion;
            // MoveFileEx with REPLACE_EXISTING can fail even for those readers.
            for (var attempt = 0; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (File.Exists(path)) File.Replace(temporaryPath, path, null);
                    else File.Move(temporaryPath, path);
                    break;
                }
                catch (Exception ex) when (attempt < 5 && IsTemporarySharingFailure(ex))
                {
                    await Task.Delay(25 * (1 << attempt), cancellationToken);
                    LocalPathPolicy.EnsureNoReparseAncestors(path);
                }
            }
        }
        finally
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static bool IsTemporarySharingFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException && (ex.HResult & 0xFFFF) is 5 or 32 or 33;
}

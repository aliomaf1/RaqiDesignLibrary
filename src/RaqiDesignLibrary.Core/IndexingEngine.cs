using System.Buffers;
using System.Diagnostics;
using System.Security;
using System.Security.Cryptography;

namespace RaqiDesignLibrary.Core;

/// <summary>
/// Reads one source file at a time. A saved hash is reused only when the source
/// length and last-write time still match; this is a metadata-based checkpoint.
/// </summary>
public sealed class IndexingEngine(IBatchStore store)
{
    private const int BufferSize = 1024 * 1024;

    public async Task<BatchSnapshot> RunAsync(string batchId,
        IProgress<IndexProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var batchLock = store.AcquireBatchLock(batchId);
        var snapshot = await store.LoadBatchAsync(batchId, CancellationToken.None);
        var manifest = snapshot.Manifest;
        var files = snapshot.Files;
        files.RemoveAll(file => !DesignFilePolicy.IsSupportedDesign(file.FullPath)
            || DesignFilePolicy.IsBackup(file.FullPath));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var discoveryFinished = false;
        var sourceRoot = manifest.SourceRoot;

        manifest.Status = BatchStatus.Running;
        manifest.LastError = null;
        manifest.DiscoveryComplete = false;
        manifest.IgnoredFiles = 0;
        manifest.IgnoredBackups = 0;
        manifest.ScanIssues = [];
        await SaveManifestAsync(manifest);

        try
        {
            sourceRoot = LocalPathPolicy.EnsureLocalDirectory(manifest.SourceRoot);
            manifest.SourceRoot = sourceRoot;
            var knownFiles = files.ToDictionary(file => file.FullPath,
                StringComparer.OrdinalIgnoreCase);
            var directories = new Stack<string>();
            directories.Push(sourceRoot);

            while (directories.TryPop(out var directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string[] children;
                try
                {
                    // Recheck immediately before entering a directory, including
                    // its ancestors, so junctions added since discovery are skipped.
                    LocalPathPolicy.EnsureLocalDirectory(directory);
                    children = Directory.GetFileSystemEntries(directory);
                }
                catch (Exception error) when (IsFileSystemError(error))
                {
                    if (string.Equals(directory, sourceRoot, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("تعذر قراءة مجلد الدفعة. لم تُعتبر الدفعة فارغة.", error);
                    manifest.ScanIssues.Add(new ScanIssue(directory, error.Message));
                    continue;
                }

                Array.Sort(children, StringComparer.OrdinalIgnoreCase);
                foreach (var path in children)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    FileAttributes attributes;
                    try
                    {
                        attributes = File.GetAttributes(path);
                    }
                    catch (Exception error) when (IsFileSystemError(error))
                    {
                        manifest.ScanIssues.Add(new ScanIssue(path, error.Message));
                        if (IsEligibleDesign(path))
                        {
                            var failed = GetOrCreate(path, sourceRoot, files, knownFiles);
                            seen.Add(path);
                            SetFailure(failed, FileStatus.Failed, error.Message);
                            await store.SaveFileAsync(batchId, failed, CancellationToken.None);
                            ReportDiscovery(progress, files, path, failed);
                        }
                        continue;
                    }

                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        manifest.ScanIssues.Add(new ScanIssue(path,
                            "تم تجاوز رابط أو نقطة إعادة تحليل؛ لا تُتبع الروابط أثناء الفهرسة."));
                        continue;
                    }

                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (manifest.IncludeSubdirectories && !IsProgramOutput(path))
                            directories.Push(path);
                        continue;
                    }
                    if (DesignFilePolicy.IsBackup(path))
                    {
                        manifest.IgnoredBackups++;
                        continue;
                    }
                    if (!DesignFilePolicy.IsSupportedDesign(path))
                    {
                        manifest.IgnoredFiles++;
                        continue;
                    }

                    var file = GetOrCreate(path, sourceRoot, files, knownFiles);
                    seen.Add(path);
                    try
                    {
                        ValidateSourceFile(path, sourceRoot);
                        var metadata = ReadMetadata(path);
                        var canReuse = file.Status == FileStatus.Completed && IsHash(file.Sha256)
                            && file.Length == metadata.Length && file.LastWriteUtc == metadata.LastWriteUtc;
                        file.Length = metadata.Length;
                        file.LastWriteUtc = metadata.LastWriteUtc;
                        if (!canReuse)
                        {
                            file.Status = FileStatus.Pending;
                            file.Sha256 = null;
                            file.Error = null;
                            file.UpdatedUtc = DateTimeOffset.UtcNow;
                            await store.SaveFileAsync(batchId, file, CancellationToken.None);
                        }
                    }
                    catch (Exception error) when (IsFileSystemError(error))
                    {
                        SetFailure(file, FileStatus.Failed, error.Message);
                        await store.SaveFileAsync(batchId, file, CancellationToken.None);
                    }
                    ReportDiscovery(progress, files, path, file);
                }
                ReportDiscovery(progress, files, directory, null);
            }

            // Entries that were not reached must never keep an old duplicate hash.
            foreach (var file in files.Where(file => !seen.Contains(file.FullPath)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    ValidateSourceFile(file.FullPath, sourceRoot);
                    ReadMetadata(file.FullPath);
                    SetFailure(file, FileStatus.Failed,
                        "لم يُستكشف الملف في هذه الجولة. راجع أخطاء المجلدات وصلاحيات الوصول.");
                }
                catch (FileNotFoundException)
                {
                    SetFailure(file, FileStatus.Missing, "لم يعد الملف موجودًا في مساره السابق.");
                }
                catch (DirectoryNotFoundException)
                {
                    SetFailure(file, FileStatus.Missing, "لم يعد مجلد الملف موجودًا في مساره السابق.");
                }
                catch (Exception error) when (IsFileSystemError(error))
                {
                    SetFailure(file, FileStatus.Failed, error.Message);
                }
                await store.SaveFileAsync(batchId, file, CancellationToken.None);
            }

            discoveryFinished = true;
            manifest.DiscoveryComplete = true;
            await SaveManifestAsync(manifest);

            foreach (var file in files.Where(file => file.Status == FileStatus.Pending))
            {
                cancellationToken.ThrowIfCancellationRequested();
                ReportHashing(progress, files, file.FullPath, 0, file);
                try
                {
                    file.Sha256 = await HashFileAsync(file, sourceRoot,
                        bytes => ReportHashing(progress, files, file.FullPath, bytes, null),
                        cancellationToken);
                    file.Status = FileStatus.Completed;
                    file.Error = null;
                    file.UpdatedUtc = DateTimeOffset.UtcNow;
                }
                catch (Exception error) when (IsFileSystemError(error) || error is CryptographicException)
                {
                    SetFailure(file, error is FileNotFoundException or DirectoryNotFoundException
                        ? FileStatus.Missing : FileStatus.Failed, error.Message);
                }
                // Completion is a checkpoint even if cancellation arrives between
                // hashing the final byte and persisting the result.
                await store.SaveFileAsync(batchId, file, CancellationToken.None);
                ReportHashing(progress, files, file.FullPath, 0, file);
            }

            cancellationToken.ThrowIfCancellationRequested();
            manifest.Status = manifest.ScanIssues.Count > 0 || files.Any(IsError)
                ? BatchStatus.CompletedWithErrors : BatchStatus.Completed;
            await SaveManifestAsync(manifest);
            ReportFinished(progress, snapshot, "اكتملت الفهرسة.");
            return snapshot;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!discoveryFinished)
                await InvalidateUnseenAsync(batchId, files, seen);
            manifest.Status = BatchStatus.Paused;
            manifest.LastError = null;
            await SaveManifestAsync(manifest);
            ReportFinished(progress, snapshot, "توقفت الفهرسة وحُفظ التقدم. يمكنك الاستكمال لاحقًا.");
            return snapshot;
        }
        catch (Exception error) when (IsFileSystemError(error))
        {
            if (!discoveryFinished)
            {
                foreach (var file in files)
                {
                    SetFailure(file, FileStatus.Failed,
                        "تعذر التحقق من المصدر في هذه الجولة: " + error.Message);
                    await store.SaveFileAsync(batchId, file, CancellationToken.None);
                }
            }
            manifest.Status = BatchStatus.Failed;
            manifest.LastError = error.Message;
            await SaveManifestAsync(manifest);
            ReportFinished(progress, snapshot, error.Message);
            return snapshot;
        }
    }

    private bool IsProgramOutput(string path) =>
        new[] { "الفرز النهائي", "Catalog", "Work" }.Any(name =>
            string.Equals(path, Path.Combine(store.DataRoot, name), StringComparison.OrdinalIgnoreCase));

    private async Task SaveManifestAsync(BatchManifest manifest)
    {
        manifest.UpdatedUtc = DateTimeOffset.UtcNow;
        await store.SaveManifestAsync(manifest, CancellationToken.None);
    }

    private async Task InvalidateUnseenAsync(string batchId, List<IndexedFile> files, HashSet<string> seen)
    {
        foreach (var file in files.Where(file => !seen.Contains(file.FullPath)))
        {
            file.Status = FileStatus.Pending;
            file.Sha256 = null;
            file.Error = null;
            file.UpdatedUtc = DateTimeOffset.UtcNow;
            await store.SaveFileAsync(batchId, file, CancellationToken.None);
        }
    }

    private static IndexedFile GetOrCreate(string path, string sourceRoot,
        List<IndexedFile> files, Dictionary<string, IndexedFile> knownFiles)
    {
        if (knownFiles.TryGetValue(path, out var existing))
            return existing;
        var file = new IndexedFile
        {
            Id = LocalPathPolicy.CreateFileId(path),
            FullPath = path,
            RelativePath = Path.GetRelativePath(sourceRoot, path)
        };
        files.Add(file);
        knownFiles.Add(path, file);
        return file;
    }

    private static async Task<string> HashFileAsync(IndexedFile file, string sourceRoot,
        Action<long> reportBytes, CancellationToken cancellationToken)
    {
        ValidateSourceFile(file.FullPath, sourceRoot);
        var before = ReadMetadata(file.FullPath);
        file.Length = before.Length;
        file.LastWriteUtc = before.LastWriteUtc;
        await using var stream = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read,
            FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length != before.Length)
            throw new IOException("تغير حجم الملف قبل بدء القراءة. أعد المحاولة بعد انتهاء تعديله.");

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long bytesRead = 0;
            var timer = Stopwatch.StartNew();
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, BufferSize), cancellationToken);
                if (read == 0)
                    break;
                hash.AppendData(buffer, 0, read);
                bytesRead += read;
                if (timer.ElapsedMilliseconds >= 150)
                {
                    reportBytes(bytesRead);
                    timer.Restart();
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            ValidateSourceFile(file.FullPath, sourceRoot);
            var after = ReadMetadata(file.FullPath);
            if (bytesRead != before.Length || before != after)
                throw new IOException("تغير الملف أثناء القراءة. لم تُعتمد تجزئته؛ أعد المحاولة بعد انتهاء تعديله.");
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void ValidateSourceFile(string path, string sourceRoot)
    {
        var fullPath = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(sourceRoot, fullPath);
        if (Path.IsPathRooted(relative) || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new IOException("مسار الملف خارج مجلد الدفعة.");
        LocalPathPolicy.EnsureLocalDirectory(Path.GetDirectoryName(fullPath)!);
        if (LocalPathPolicy.IsReparsePoint(fullPath))
            throw new IOException("تم تجاوز ملف رابط أو نقطة إعادة تحليل.");
    }

    private static (long Length, DateTime LastWriteUtc) ReadMetadata(string path)
    {
        var info = new FileInfo(path);
        info.Refresh();
        if (!info.Exists)
            throw new FileNotFoundException("لم يعد الملف موجودًا أو تعذر الوصول إليه.", path);
        return (info.Length, info.LastWriteTimeUtc);
    }

    private static void SetFailure(IndexedFile file, FileStatus status, string message)
    {
        file.Status = status;
        file.Sha256 = null;
        file.Error = message;
        file.UpdatedUtc = DateTimeOffset.UtcNow;
    }

    private static bool IsEligibleDesign(string path) => DesignFilePolicy.IsSupportedDesign(path)
        && !DesignFilePolicy.IsBackup(path);

    private static bool IsHash(string? value) => value is { Length: 64 }
        && value.All(Uri.IsHexDigit);

    private static bool IsError(IndexedFile file) => file.Status is FileStatus.Failed or FileStatus.Missing;

    private static bool IsFileSystemError(Exception error) => error is IOException
        or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException;

    private static IndexedFile Copy(IndexedFile file) => new()
    {
        Id = file.Id,
        FullPath = file.FullPath,
        RelativePath = file.RelativePath,
        Length = file.Length,
        LastWriteUtc = file.LastWriteUtc,
        Status = file.Status,
        Sha256 = file.Sha256,
        Error = file.Error,
        UpdatedUtc = file.UpdatedUtc
    };

    private static void ReportDiscovery(IProgress<IndexProgress>? progress,
        List<IndexedFile> files, string path, IndexedFile? file) => progress?.Report(new IndexProgress(
            IndexStage.Discovering, files.Count, 0, files.Count(IsError),
            files.Sum(item => item.Length), 0, path, "جارٍ اكتشاف ملفات CDR وPLT والتحقق من نقاط الاستكمال…",
            file is null ? null : Copy(file)));

    private static void ReportHashing(IProgress<IndexProgress>? progress,
        List<IndexedFile> files, string path, long currentBytes, IndexedFile? file) => progress?.Report(new IndexProgress(
            IndexStage.Hashing, files.Count, files.Count(item => item.Status != FileStatus.Pending),
            files.Count(IsError), files.Sum(item => item.Length),
            files.Where(item => item.Status == FileStatus.Completed).Sum(item => item.Length) + currentBytes,
            path, "جارٍ حساب SHA-256 وحفظ التقدم…", file is null ? null : Copy(file)));

    private static void ReportFinished(IProgress<IndexProgress>? progress,
        BatchSnapshot snapshot, string message) => progress?.Report(new IndexProgress(
            IndexStage.Finished, snapshot.Files.Count,
            snapshot.Files.Count(item => item.Status != FileStatus.Pending), snapshot.Files.Count(IsError),
            snapshot.Files.Sum(item => item.Length),
            snapshot.Files.Where(item => item.Status == FileStatus.Completed).Sum(item => item.Length),
            "", message));
}

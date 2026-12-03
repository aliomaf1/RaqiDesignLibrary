using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RaqiDesignLibrary.Core;

var workspace = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
var checkRoot = Path.Combine(workspace, ".build", "checks", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(checkRoot);
var checks = new List<(string Name, Func<Task> Run)>
{
    ("all requested extensions are discovered, including uppercase names", async () =>
    {
        var (source, data) = Fixture("requested-extensions");
        var extensions = "cdr,cdt,cmx,ccx,ai,ait,eps,svg,svgz,pdf,wmf,emf,psd,psb,cpt,xcf,afdesign,afphoto,afpub,indd,idml,indt,jpg,jpeg,png,tif,tiff,bmp,gif,webp,avif,heic,dxf,dwg,ezd,ez3,lbrn,lbrn2,rd,rld,plt,hpgl,studio3,fcm,scut,scut4,scut5,vdoc,art,crv,crv3d,stl,obj,3mf,blend,fbx,max,3ds,c4d,skp,3dm,step,stp,iges,igs,f3d,glb,gltf,ttf,otf,ttc,woff,woff2".Split(',');
        foreach (var extension in extensions)
            await File.WriteAllTextAsync(Path.Combine(source, "2026-11-30." + extension.ToUpperInvariant()), extension);
        await File.WriteAllTextAsync(Path.Combine(source, "Backup_of_design.cdr"), "backup");
        await File.WriteAllTextAsync(Path.Combine(source, "notes.txt"), "ignore");
        var store = new JsonBatchStore(data);
        var batch = await store.CreateBatchAsync(source);
        var result = await new IndexingEngine(store).RunAsync(batch.Manifest.Id);
        Require(result.Manifest.Status == BatchStatus.Completed && result.Files.All(file => file.Status == FileStatus.Completed),
            "The extension scan did not complete.");
        Require(result.Files.Select(file => Path.GetExtension(file.FullPath).TrimStart('.'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(extensions), "Scanned extensions differ from the requested list.");
        Require(result.Manifest.IgnoredBackups == 1 && result.Manifest.IgnoredFiles == 1, "Expected both exclusions.");
        Console.WriteLine($"Verified indexing for {extensions.Length} requested extensions.");
    }),
    ("exact duplicates, SHA-256, uppercase extension, source preservation", CheckDuplicates),
    ("top-level only and empty batch", CheckTopLevel),
    ("checkpoint cancellation, fresh store resume and hash reuse", CheckResume),
    ("discovery cancellation invalidates unchecked cached hashes", CheckDiscoveryCancellation),
    ("changed and missing source invalidate old duplicates", CheckChangedAndMissing),
    ("locked file failure does not stop the batch", CheckFileFailure),
    ("exclusive batch lock", CheckLock),
    ("relative paths and Windows device paths are rejected", CheckLocalPaths),
    ("unsupported and corrupt manifests fail explicitly", CheckManifestValidation),
    ("corrupt file checkpoint is reported and rebuilt", CheckCorruptCheckpoint),
    ("concurrent checkpoint readers see complete atomic writes", CheckConcurrentCheckpoint),
    ("custom categories persist and receive independent codes", CheckCustomCategory),
    ("catalog assigns approved category codes only after standalone confirmation", CheckCatalogNumbering),
    ("catalog review retries preserve codes and persistent numbering", CheckCatalogRetry),
    ("catalog recategorization allocates a new target code and retains history", CheckCatalogRecategorization),
    ("concurrent catalog stores allocate distinct category numbers", CheckCatalogConcurrentNumbering),
    ("duplicate-content catalog import is idempotent across batches", CheckCatalogDuplicateImport),
    ("reparse directory is skipped and reparse root is rejected", CheckReparsePoints),
    ("CDR and PLT whitelist, backup exclusion and existing batch upgrade", CheckMixedDesignFiles),
    ("Ghostscript is chosen by numeric version, not by folder-name text", CheckGhostscriptOrdering),
    ("work sweep removes only old job folders and spares live or foreign ones", CheckWorkSweep),
    ("job folder deletion is confined to Work and never throws", CheckWorkDeletionConfinement),
    ("application log writes locally and never throws", CheckAppLog)
};
var failures = 0;
foreach (var (name, run) in checks)
{
    try { await run(); Console.WriteLine($"PASS {name}"); }
    catch (Exception error) { failures++; Console.WriteLine($"FAIL {name}: {error}"); }
}
Console.WriteLine($"{checks.Count - failures}/{checks.Count} checks passed. Synthetic fixtures: {checkRoot}");
return failures == 0 ? 0 : 1;

async Task CheckDuplicates()
{
    var (source, data) = Fixture("duplicates");
    Directory.CreateDirectory(Path.Combine(source, "فرعي"));
    await File.WriteAllTextAsync(Path.Combine(source, "تصميم.cdr"), "same-content-1234");
    await File.WriteAllTextAsync(Path.Combine(source, "فرعي", "copy.CDR"), "same-content-1234");
    await File.WriteAllTextAsync(Path.Combine(source, "different.cdr"), "diff-content-1234");
    await File.WriteAllTextAsync(Path.Combine(source, "ignored.txt"), "same-content-1234");
    var before = Directory.GetFiles(source, "*", SearchOption.AllDirectories)
        .ToDictionary(path => path, path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
    var store = new JsonBatchStore(data);
    var batch = await store.CreateBatchAsync(source);
    var result = await new IndexingEngine(store).RunAsync(batch.Manifest.Id);
    Require(result.Manifest.Status == BatchStatus.Completed, "Expected completed batch.");
    Require(result.Files.Count == 3, $"Expected three CDR files, got {result.Files.Count}.");
    Require(result.Files.All(file => file.Status == FileStatus.Completed), "All CDR files should be hashed.");
    foreach (var file in result.Files)
        Require(file.Sha256?.Equals(before[file.FullPath], StringComparison.OrdinalIgnoreCase) == true, "Stored hash does not match independent SHA-256.");
    var groups = DuplicateFinder.Find(result.Files);
    Require(groups.Count == 1 && groups[0].Files.Count == 2, "Expected one exact duplicate group of two.");
    Require(result.Files.Select(file => file.Length).Distinct().Count() == 1, "Fixture must compare same-size different contents.");
    foreach (var pair in before)
        Require(pair.Value == Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(pair.Key))), "Source contents were modified.");
    Require(Directory.GetFiles(source, "*", SearchOption.AllDirectories).Length == before.Count, "Source files were created or removed.");
    var reloaded = await new JsonBatchStore(data).LoadBatchAsync(batch.Manifest.Id);
    Require(reloaded.Files.Count == 3 && DuplicateFinder.Find(reloaded.Files).Count == 1, "Persistent index did not round-trip.");
    var listing = await store.ListBatchesAsync();
    Require(listing.Any(item => item.Id == batch.Manifest.Id), "Saved batch missing from listing.");
}

async Task CheckTopLevel()
{
    var (source, data) = Fixture("top-level");
    Directory.CreateDirectory(Path.Combine(source, "child"));
    await File.WriteAllTextAsync(Path.Combine(source, "top.cdr"), "top");
    await File.WriteAllTextAsync(Path.Combine(source, "child", "nested.cdr"), "nested");
    var store = new JsonBatchStore(data);
    var batch = await store.CreateBatchAsync(source, includeSubdirectories: false);
    var result = await new IndexingEngine(store).RunAsync(batch.Manifest.Id);
    Require(result.Files.Count == 1 && result.Files[0].RelativePath == "top.cdr", "Non-recursive scan included nested files.");
    var empty = Path.Combine(source, "empty");
    Directory.CreateDirectory(empty);
    var emptyBatch = await store.CreateBatchAsync(empty);
    var emptyResult = await new IndexingEngine(store).RunAsync(emptyBatch.Manifest.Id);
    Require(emptyResult.Files.Count == 0 && emptyResult.Manifest.Status == BatchStatus.Completed, "Empty batch must complete successfully.");
}

async Task CheckResume()
{
    var (source, data) = Fixture("resume");
    for (var i = 0; i < 5; i++) await File.WriteAllBytesAsync(Path.Combine(source, $"{i}.cdr"), RandomNumberGenerator.GetBytes(128 * 1024));
    var inner = new JsonBatchStore(data);
    var batch = await inner.CreateBatchAsync(source);
    using var cancellation = new CancellationTokenSource();
    var firstStore = new ObservingStore(inner) { AfterCompletedSave = _ => cancellation.Cancel() };
    var paused = await new IndexingEngine(firstStore).RunAsync(batch.Manifest.Id, cancellationToken: cancellation.Token);
    Require(paused.Manifest.Status == BatchStatus.Paused, "Cancellation must persist Paused status.");
    var afterStop = await new JsonBatchStore(data).LoadBatchAsync(batch.Manifest.Id);
    var completed = afterStop.Files.Where(file => file.Status == FileStatus.Completed).ToDictionary(file => file.Id, file => file.UpdatedUtc);
    Require(completed.Count is > 0 and < 5, "Cancellation fixture did not stop between files.");
    var resumedStore = new ObservingStore(new JsonBatchStore(data));
    var resumed = await new IndexingEngine(resumedStore).RunAsync(batch.Manifest.Id);
    Require(resumed.Manifest.Status == BatchStatus.Completed && resumed.Files.Count == 5, "Resume did not complete all files.");
    Require(resumed.Files.All(file => file.Status == FileStatus.Completed), "Resumed batch has unprocessed files.");
    Require(!resumedStore.CompletedSaveIds.Any(id => completed.ContainsKey(id)), "Resume rewrote completed hash checkpoints for unchanged files.");
    foreach (var file in resumed.Files.Where(file => completed.ContainsKey(file.Id)))
        Require(file.UpdatedUtc == completed[file.Id], "Unchanged completed file lost its checkpoint timestamp.");
}

async Task CheckChangedAndMissing()
{
    var (source, data) = Fixture("invalidate");
    var first = Path.Combine(source, "first.cdr");
    var second = Path.Combine(source, "second.cdr");
    var third = Path.Combine(source, "third.cdr");
    foreach (var path in new[] { first, second, third }) await File.WriteAllTextAsync(path, "aaaa");
    var store = new JsonBatchStore(data);
    var batch = await store.CreateBatchAsync(source);
    var original = await new IndexingEngine(store).RunAsync(batch.Manifest.Id);
    Require(DuplicateFinder.Find(original.Files).Single().Files.Count == 3, "Expected initial duplicate group.");
    await File.WriteAllTextAsync(second, "bbbb");
    File.SetLastWriteTimeUtc(second, DateTime.UtcNow.AddSeconds(2));
    File.Delete(third);
    var updated = await new IndexingEngine(store).RunAsync(batch.Manifest.Id);
    var changed = updated.Files.Single(file => file.FullPath == second);
    var missing = updated.Files.Single(file => file.FullPath == third);
    Require(changed.Status == FileStatus.Completed && changed.Sha256?.Equals(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("bbbb"))), StringComparison.OrdinalIgnoreCase) == true, "Changed file kept its old hash.");
    Require(missing.Status == FileStatus.Missing && string.IsNullOrEmpty(missing.Sha256), "Deleted file kept a usable hash.");
    Require(DuplicateFinder.Find(updated.Files).Count == 0, "Old duplicate group survived changed/deleted inputs.");
}

async Task CheckDiscoveryCancellation()
{
    var (source, data) = Fixture("cancel-discovery");
    foreach (var name in new[] { "a.cdr", "b.cdr", "c.cdr" })
        await File.WriteAllTextAsync(Path.Combine(source, name), "duplicate");
    var store = new JsonBatchStore(data);
    var batch = await store.CreateBatchAsync(source);
    await new IndexingEngine(store).RunAsync(batch.Manifest.Id);
    await File.WriteAllTextAsync(Path.Combine(source, "c.cdr"), "different");
    File.SetLastWriteTimeUtc(Path.Combine(source, "c.cdr"), DateTime.UtcNow.AddSeconds(2));
    using var cancellation = new CancellationTokenSource();
    var progress = new InlineProgress(update =>
    {
        if (update.Stage == IndexStage.Discovering && update.File is not null) cancellation.Cancel();
    });
    var result = await new IndexingEngine(store).RunAsync(batch.Manifest.Id, progress, cancellation.Token);
    Require(result.Manifest.Status == BatchStatus.Paused && !result.Manifest.DiscoveryComplete, "Discovery cancellation was not persisted.");
    Require(result.Files.Count(file => file.Status == FileStatus.Completed) <= 1, "Unchecked cache records retained completed status.");
    Require(DuplicateFinder.Find(result.Files).Count == 0, "Paused discovery exposed unverified duplicate hashes.");
    var resumed = await new IndexingEngine(new JsonBatchStore(data)).RunAsync(batch.Manifest.Id);
    Require(DuplicateFinder.Find(resumed.Files).Single().Files.Count == 2, "Resume did not rebuild current duplicate group.");
}

async Task CheckFileFailure()
{
    var (source, data) = Fixture("file-error");
    var lockedPath = Path.Combine(source, "locked.cdr");
    await File.WriteAllTextAsync(lockedPath, "locked");
    await File.WriteAllTextAsync(Path.Combine(source, "okay.cdr"), "readable");
    var store = new JsonBatchStore(data);
    var batch = await store.CreateBatchAsync(source);
    BatchSnapshot failed;
    using (var held = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        failed = await new IndexingEngine(store).RunAsync(batch.Manifest.Id);
    Require(failed.Files.Single(file => file.FullPath == lockedPath).Status == FileStatus.Failed, "Locked file did not produce per-file failure.");
    Require(failed.Files.Single(file => file.FullPath != lockedPath).Status == FileStatus.Completed, "One error prevented another file from completing.");
    Require(failed.Manifest.Status == BatchStatus.CompletedWithErrors, "Expected completed-with-errors status.");
    var retry = await new IndexingEngine(store).RunAsync(batch.Manifest.Id);
    Require(retry.Files.All(file => file.Status == FileStatus.Completed), "Retry did not recover from transient file lock.");
}

async Task CheckLock()
{
    var (source, data) = Fixture("lock");
    var store = new JsonBatchStore(data);
    var batch = await store.CreateBatchAsync(source);
    using (store.AcquireBatchLock(batch.Manifest.Id))
        await ThrowsAsync(() => Task.Run(() => { using var second = new JsonBatchStore(data).AcquireBatchLock(batch.Manifest.Id); }), "Concurrent batch lock was accepted.");
    using var released = new JsonBatchStore(data).AcquireBatchLock(batch.Manifest.Id);
}

async Task CheckLocalPaths()
{
    var (_, data) = Fixture("paths");
    var store = new JsonBatchStore(data);
    await ThrowsAsync(() => store.CreateBatchAsync(@"\\.\C:\designs"), "Device source was accepted.");
    await ThrowsAsync(() => store.CreateBatchAsync("relative-folder"), "Relative source was accepted.");
    await ThrowsAsync(() => Task.Run(() => new JsonBatchStore(@"\\?\C:\index")), "Device index root was accepted.");
}

async Task CheckManifestValidation()
{
    var (source, data) = Fixture("manifest");
    var store = new JsonBatchStore(data);
    var batch = await store.CreateBatchAsync(source);
    var candidates = Directory.GetFiles(data, "*.json", SearchOption.AllDirectories);
    var manifestPath = candidates.Single(path =>
    {
        var node = JsonNode.Parse(File.ReadAllText(path))?.AsObject();
        return node?.Any(pair => pair.Key.Equals("schemaVersion", StringComparison.OrdinalIgnoreCase)) == true;
    });
    var original = await File.ReadAllTextAsync(manifestPath);
    var document = JsonNode.Parse(original)!.AsObject();
    var versionKey = document.Select(pair => pair.Key).Single(key => key.Equals("schemaVersion", StringComparison.OrdinalIgnoreCase));
    document[versionKey] = 999;
    await File.WriteAllTextAsync(manifestPath, document.ToJsonString());
    await ThrowsAsync(() => new JsonBatchStore(data).LoadBatchAsync(batch.Manifest.Id), "Unsupported schema was silently accepted.");
    await File.WriteAllTextAsync(manifestPath, "{ truncated");
    await ThrowsAsync(() => new JsonBatchStore(data).LoadBatchAsync(batch.Manifest.Id), "Corrupt manifest was silently accepted.");
    await File.WriteAllTextAsync(manifestPath, original);
    Require((await store.LoadBatchAsync(batch.Manifest.Id)).Manifest.Id == batch.Manifest.Id, "Manifest could not be recovered after restoring valid data.");
}

async Task CheckReparsePoints()
{
    var (source, data) = Fixture("reparse");
    var outside = Path.Combine(checkRoot, "reparse-target");
    Directory.CreateDirectory(outside);
    await File.WriteAllTextAsync(Path.Combine(outside, "linked.cdr"), "external");
    await File.WriteAllTextAsync(Path.Combine(source, "local.cdr"), "local");
    var link = Path.Combine(source, "linked-directory");
    try { Directory.CreateSymbolicLink(link, outside); }
    catch (Exception error) when (error is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
    {
        // Windows may require developer mode/admin for symlinks. A junction has the same
        // reparse-point attribute and does not require privileged filesystem writes.
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("/c"); start.ArgumentList.Add("mklink"); start.ArgumentList.Add("/J"); start.ArgumentList.Add(link); start.ArgumentList.Add(outside);
        using var process = System.Diagnostics.Process.Start(start)!;
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException($"Could not create synthetic reparse fixture: {await process.StandardError.ReadToEndAsync()}");
    }
    var store = new JsonBatchStore(data);
    var batch = await store.CreateBatchAsync(source);
    var result = await new IndexingEngine(store).RunAsync(batch.Manifest.Id);
    Require(result.Files.Count == 1 && result.Files[0].RelativePath == "local.cdr", "Scan followed a reparse directory.");
    await ThrowsAsync(() => store.CreateBatchAsync(link), "Reparse source root was accepted.");
}

async Task CheckCorruptCheckpoint()
{
    var (source, data) = Fixture("corrupt-checkpoint");
    await File.WriteAllTextAsync(Path.Combine(source, "one.cdr"), "same");
    await File.WriteAllTextAsync(Path.Combine(source, "two.cdr"), "same");
    var store = new JsonBatchStore(data);
    var batch = await store.CreateBatchAsync(source);
    var first = await new IndexingEngine(store).RunAsync(batch.Manifest.Id);
    var checkpointPath = Directory.GetFiles(data, first.Files[0].Id + ".json", SearchOption.AllDirectories).Single();
    var node = JsonNode.Parse(await File.ReadAllTextAsync(checkpointPath))!.AsObject();
    var hashKey = node.Select(pair => pair.Key).Single(key => key.Equals("sha256", StringComparison.OrdinalIgnoreCase));
    node[hashKey] = "invalid-checkpoint-hash";
    await File.WriteAllTextAsync(checkpointPath, node.ToJsonString());
    var partial = await new JsonBatchStore(data).LoadBatchAsync(batch.Manifest.Id);
    Require(partial.Files.Count == 1 && partial.Manifest.ScanIssues.Count > 0, "Corrupt checkpoint was neither excluded nor reported.");
    var rebuilt = await new IndexingEngine(new JsonBatchStore(data)).RunAsync(batch.Manifest.Id);
    Require(rebuilt.Files.Count == 2 && rebuilt.Files.All(file => file.Status == FileStatus.Completed), "Source could not rebuild corrupt checkpoint.");
    Require(DuplicateFinder.Find(rebuilt.Files).Single().Files.Count == 2, "Rebuilt checkpoint lost duplicate group.");
}

async Task CheckMixedDesignFiles()
{
    var (source, data) = Fixture("mixed-design-files");
    var cdr = Path.Combine(source, "design.cdr");
    var plt = Path.Combine(source, "cut.PLT");
    await File.WriteAllTextAsync(cdr, "CDR source");
    await File.WriteAllTextAsync(plt, "IN;PU0 0;PD100 0 100 100;PU;");
    await File.WriteAllTextAsync(Path.Combine(source, "cut-copy.plt"), await File.ReadAllTextAsync(plt));
    var backup = Path.Combine(source, "Backup_of_design.cdr");
    foreach (var name in new[] { "Backup_of_design.cdr", "backup of cut.plt", "~temporary.cdr", "old.bak.plt" })
        await File.WriteAllTextAsync(Path.Combine(source, name), "CDR source");
    foreach (var name in new[] { "ignored.unknown", "draft.cdr.bak", "other.txt", "job.unknown" })
        await File.WriteAllTextAsync(Path.Combine(source, name), "ignored");
    var store = new JsonBatchStore(data);
    var batch = await store.CreateBatchAsync(source);
    await store.SaveFileAsync(batch.Manifest.Id, new IndexedFile
    {
        Id = LocalPathPolicy.CreateFileId(backup), FullPath = backup, RelativePath = Path.GetFileName(backup),
        Length = new FileInfo(backup).Length, LastWriteUtc = File.GetLastWriteTimeUtc(backup),
        Status = FileStatus.Completed, Sha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(backup)))
    });
    Require((await store.LoadBatchAsync(batch.Manifest.Id)).Files.Count == 0, "Old backup checkpoint was included.");
    var result = await new IndexingEngine(store).RunAsync(batch.Manifest.Id);
    Require(result.Manifest.Status == BatchStatus.Completed && result.Files.Count == 3, "Expected one CDR and two PLT files.");
    Require(result.Manifest.IgnoredBackups == 5 && result.Manifest.IgnoredFiles == 3, "Ignored file counters are incorrect.");
    Require(result.Files.Count(file => Path.GetExtension(file.FullPath).Equals(".plt", StringComparison.OrdinalIgnoreCase)) == 2,
        "Uppercase or lowercase PLT file was not indexed.");
    Require(DuplicateFinder.Find(result.Files).Single().Files.Count == 2, "PLT exact duplicates were not grouped.");
    var reloaded = await new JsonBatchStore(data).LoadBatchAsync(batch.Manifest.Id);
    Require(reloaded.Files.Count == 3 && reloaded.Files.All(file => file.Status == FileStatus.Completed), "PLT checkpoints did not round-trip.");
    await File.WriteAllTextAsync(Path.Combine(source, "new.plt"), "IN;PA0,0;PD200,50;");
    var updated = await new IndexingEngine(new JsonBatchStore(data)).RunAsync(batch.Manifest.Id);
    Require(updated.Files.Count == 4 && updated.Manifest.Status == BatchStatus.Completed, "Existing batch did not discover a new PLT file.");
}

async Task CheckConcurrentCheckpoint()
{
    var (source, data) = Fixture("concurrent-checkpoint");
    var sourcePath = Path.Combine(source, "shared.cdr");
    await File.WriteAllTextAsync(sourcePath, "synthetic checkpoint fixture");
    var writerStore = new JsonBatchStore(data);
    var batch = await writerStore.CreateBatchAsync(source);
    var readerStore = new JsonBatchStore(data);
    var fileId = LocalPathPolicy.CreateFileId(sourcePath);
    var baselineTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    const int payloadSize = 512 * 1024;
    IndexedFile Version(int generation) => new()
    {
        Id = fileId,
        FullPath = sourcePath,
        RelativePath = "shared.cdr",
        Length = generation,
        LastWriteUtc = baselineTime.AddTicks(generation),
        Status = FileStatus.Failed,
        Sha256 = null,
        // A large diagnostic keeps deserialization active long enough to overlap
        // replacement, while its repeated marker reveals any mixed generations.
        Error = new string((char)('A' + generation), payloadSize),
        UpdatedUtc = new DateTimeOffset(baselineTime.AddTicks(generation))
    };
    await writerStore.SaveFileAsync(batch.Manifest.Id, Version(0));
    var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var writesFinished = 0;
    var overlappingReads = 0;
    var writer = Task.Run(async () =>
    {
        await start.Task;
        try
        {
            for (var generation = 1; generation <= 20; generation++)
                await writerStore.SaveFileAsync(batch.Manifest.Id, Version(generation));
        }
        finally { Volatile.Write(ref writesFinished, 1); }
    });
    var reader = Task.Run(async () =>
    {
        start.SetResult();
        for (var read = 0; read < 40; read++)
        {
            var readDuringWrites = Volatile.Read(ref writesFinished) == 0;
            var snapshot = await readerStore.LoadBatchAsync(batch.Manifest.Id);
            if (readDuringWrites) overlappingReads++;
            Require(snapshot.Manifest.ScanIssues.Count == 0 && snapshot.Files.Count == 1,
                "Concurrent load observed a missing or unreadable checkpoint: " + string.Join("; ", snapshot.Manifest.ScanIssues.Select(issue => issue.Message)));
            var file = snapshot.Files[0];
            var generation = checked((int)file.Length);
            Require(generation is >= 0 and <= 20 && file.Id == fileId && file.Status == FileStatus.Failed && file.Sha256 is null,
                "Concurrent load observed invalid checkpoint fields.");
            Require(file.LastWriteUtc == baselineTime.AddTicks(generation)
                && file.UpdatedUtc == new DateTimeOffset(baselineTime.AddTicks(generation))
                && file.Error is { Length: payloadSize }
                && file.Error.All(character => character == 'A' + generation),
                "Concurrent load combined fields from different checkpoint generations.");
        }
    });
    await Task.WhenAll(writer, reader);
    Require(overlappingReads > 0, "Concurrent fixture did not overlap reads and writes.");
    var final = await readerStore.LoadBatchAsync(batch.Manifest.Id);
    Require(final.Files.Single().Length == 20, "The final atomic checkpoint was not committed.");
}

async Task CheckCustomCategory()
{
    var (_, data) = Fixture("custom-category");
    var store = new DesignCatalogStore(data);
    await store.SaveCategoryAsync(null, "NX", "قسم تجريبي");
    var category = (await new DesignCatalogStore(data).ListCategoriesAsync()).Single(item => item.Code == "NX");
    Require(category.Id == 14 && category.FormatCode(1) == "NX140001", "Custom category number did not persist.");
    await store.SaveCategoryAsync(category.Id, "", "اسم جديد");
    var renamed = (await new DesignCatalogStore(data).ListCategoriesAsync()).Single(item => item.Id == 14);
    Require(renamed.Name == "اسم جديد" && renamed.FormatCode(1) == "NX140001", "Renaming changed the code.");
}

async Task CheckCatalogNumbering()
{
    var (store, snapshot, data) = await CatalogFixture("catalog-numbering",
        ("arabic-one.cdr", "arabic one"), ("arabic-two.cdr", "arabic two"),
        ("laser.cdr", "laser design"), ("favors.cdr", "party favors"));
    await store.ImportAsync(snapshot);
    var imported = await store.ListAsync();
    Require(imported.Count == 4 && imported.All(asset => asset.Code is null && !asset.CanExport),
        "Import assigned design codes before standalone confirmation.");
    var first = imported.Single(asset => Path.GetFileName(asset.SourcePath) == "arabic-one.cdr");
    await store.SaveReviewAsync(first.Id, "مخطوطة أولى", 1, "عربي، مخطوطة", false, null, CancellationToken.None);
    var pending = (await store.ListAsync()).Single(asset => asset.Id == first.Id);
    Require(pending.Code is null && pending.Sequence is null && !pending.IsStandalone && !pending.CanExport,
        "Unconfirmed document consumed a design sequence.");
    await store.SaveReviewAsync(first.Id, "مخطوطة أولى", 1, "عربي، مخطوطة", true, "previews/page1.png", CancellationToken.None);
    foreach (var specification in new[] { ("arabic-two.cdr", 1), ("laser.cdr", 2), ("favors.cdr", 10) })
    {
        var asset = imported.Single(item => Path.GetFileName(item.SourcePath) == specification.Item1);
        await store.SaveReviewAsync(asset.Id, specification.Item1, specification.Item2, "keyword", true, "previews/page1.png", CancellationToken.None);
    }
    var persisted = await new DesignCatalogStore(data).ListAsync();
    string? Code(string name) => persisted.Single(asset => Path.GetFileName(asset.SourcePath) == name).Code;
    Require(Code("arabic-one.cdr") == "Ac10001" && Code("arabic-two.cdr") == "Ac10002"
        && Code("laser.cdr") == "DL20001" && Code("favors.cdr") == "PF100001", "Category numbering differs from the agreed code format.");
    var reviewed = persisted.Single(asset => asset.Id == first.Id);
    Require(reviewed.Title == "مخطوطة أولى" && reviewed.Keywords == "عربي، مخطوطة"
        && reviewed.PreviewEntryName == "previews/page1.png" && reviewed.CanExport,
        "Reviewed design metadata or standalone approval was not persisted.");
}

async Task CheckCatalogRetry()
{
    var (store, snapshot, data) = await CatalogFixture("catalog-retry", ("first.cdr", "first"), ("next.cdr", "next"));
    await store.ImportAsync(snapshot);
    var assets = await store.ListAsync();
    var first = assets.Single(asset => Path.GetFileName(asset.SourcePath) == "first.cdr");
    for (var retry = 0; retry < 3; retry++)
        await new DesignCatalogStore(data).SaveReviewAsync(first.Id, "Reviewed", 1, "retry", true, "previews/page1.png", CancellationToken.None);
    await store.ImportAsync(snapshot);
    var next = assets.Single(asset => asset.Id != first.Id);
    await store.SaveReviewAsync(next.Id, "Next", 1, "", true, "previews/page1.png", CancellationToken.None);
    var result = await new DesignCatalogStore(data).ListAsync();
    Require(result.Count == 2 && result.Single(asset => asset.Id == first.Id).Code == "Ac10001"
        && result.Single(asset => asset.Id == next.Id).Code == "Ac10002", "Retry/import consumed numbers or created duplicate assets.");
    Require(result.Single(asset => asset.Id == first.Id).PreviousCodes.Count == 0, "Same-category review created spurious code history.");
}

async Task CheckCatalogRecategorization()
{
    var (store, snapshot, data) = await CatalogFixture("catalog-recategorize", ("moving.cdr", "moving"), ("occupied.cdr", "occupied"));
    await store.ImportAsync(snapshot);
    var assets = await store.ListAsync();
    var moving = assets.Single(asset => Path.GetFileName(asset.SourcePath) == "moving.cdr");
    var occupied = assets.Single(asset => asset.Id != moving.Id);
    await store.SaveReviewAsync(moving.Id, "Moving", 1, "", true, "previews/page1.png", CancellationToken.None);
    await store.SaveReviewAsync(occupied.Id, "Occupied", 2, "", true, "previews/page1.png", CancellationToken.None);
    await store.SaveReviewAsync(moving.Id, "Moved", 2, "", true, "previews/page1.png", CancellationToken.None);
    await store.SaveReviewAsync(moving.Id, "Moved", 2, "", true, "previews/page1.png", CancellationToken.None);
    var changed = (await new DesignCatalogStore(data).ListAsync()).Single(asset => asset.Id == moving.Id);
    Require(changed.Code == "DL20002" && changed.PreviousCodes.SequenceEqual(new[] { "Ac10001" }),
        "Recategorization did not allocate a fresh target code or retain the original code exactly once.");
    await store.SaveReviewAsync(moving.Id, "Returned", 1, "", true, "previews/page1.png", CancellationToken.None);
    var returned = (await store.ListAsync()).Single(asset => asset.Id == moving.Id);
    Require(returned.Code == "Ac10002" && returned.PreviousCodes.Contains("Ac10001") && returned.PreviousCodes.Contains("DL20002"),
        "Returning to a prior category reused an old number or lost code history.");
}

async Task CheckCatalogConcurrentNumbering()
{
    var (store, snapshot, data) = await CatalogFixture("catalog-concurrency", ("left.cdr", "left"), ("right.cdr", "right"));
    await store.ImportAsync(snapshot);
    var assets = await store.ListAsync();
    var left = new DesignCatalogStore(data);
    var right = new DesignCatalogStore(data);
    await Task.WhenAll(
        left.SaveReviewAsync(assets[0].Id, "Left", 1, "", true, "previews/page1.png", CancellationToken.None),
        right.SaveReviewAsync(assets[1].Id, "Right", 1, "", true, "previews/page1.png", CancellationToken.None));
    var codes = (await new DesignCatalogStore(data).ListAsync()).Select(asset => asset.Code).OrderBy(code => code).ToArray();
    Require(codes.SequenceEqual(new[] { "Ac10001", "Ac10002" }), "Concurrent catalog updates lost an asset or allocated the same sequence twice.");
}

async Task CheckCatalogDuplicateImport()
{
    var (store, snapshot, data) = await CatalogFixture("catalog-duplicate-import",
        ("original.cdr", "same exact bytes"), ("copy.cdr", "same exact bytes"), ("different.cdr", "different bytes"));
    await store.ImportAsync(snapshot);
    await store.ImportAsync(snapshot);
    var indexStore = new JsonBatchStore(data);
    var secondBatch = await indexStore.CreateBatchAsync(snapshot.Manifest.SourceRoot);
    var secondSnapshot = await new IndexingEngine(indexStore).RunAsync(secondBatch.Manifest.Id);
    await new DesignCatalogStore(data).ImportAsync(secondSnapshot);
    var assets = await store.ListAsync();
    Require(assets.Count == 2 && assets.Select(asset => asset.IdentityKey).Distinct().Count() == 2,
        "Repeated or cross-batch duplicate import created duplicate designs.");
    var duplicateHash = snapshot.Files.Single(file => Path.GetFileName(file.FullPath) == "original.cdr").Sha256;
    var merged = assets.Single(asset => asset.SourceSha256.Equals(duplicateHash, StringComparison.OrdinalIgnoreCase));
    var aliases = merged.SourceAliases.Append(merged.SourcePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
    Require(aliases.Any(path => Path.GetFileName(path) == "original.cdr") && aliases.Any(path => Path.GetFileName(path) == "copy.cdr"),
        "Duplicate import lost a source alias.");
    Require(assets.All(asset => asset.Code is null && !asset.CanExport), "Duplicate import bypassed standalone review.");
}

async Task<(DesignCatalogStore Store, BatchSnapshot Snapshot, string Data)> CatalogFixture(string name,
    params (string Name, string Contents)[] definitions)
{
    var (source, data) = Fixture(name);
    foreach (var definition in definitions) await File.WriteAllTextAsync(Path.Combine(source, definition.Name), definition.Contents);
    var indexStore = new JsonBatchStore(data);
    var batch = await indexStore.CreateBatchAsync(source);
    var snapshot = await new IndexingEngine(indexStore).RunAsync(batch.Manifest.Id);
    Require(snapshot.Files.Count == definitions.Length && snapshot.Files.All(file => file.Status == FileStatus.Completed),
        "Synthetic catalog fixture could not be indexed.");
    return (new DesignCatalogStore(data), snapshot, data);
}

(string Source, string Data) Fixture(string name)
{
    var root = Path.Combine(checkRoot, name);
    var source = Path.Combine(root, "source");
    Directory.CreateDirectory(source);
    return (source, Path.Combine(root, "index"));
}

Task CheckGhostscriptOrdering()
{
    var root = Path.Combine(checkRoot, "gs-" + Guid.NewGuid().ToString("N"));
    foreach (var name in new[] { "gs9.56.1", "gs10.03.0", "gs10.05.1", "gs10.08.0", "gsnotes" })
    {
        var bin = Path.Combine(root, name, "bin");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, "gswin64c.exe"), "x");
    }
    Directory.CreateDirectory(Path.Combine(root, "gs11.0.0", "bin")); // no executable: must be ignored
    var newest = GhostscriptLocator.FindNewest(root);
    Require(newest is not null && newest.Version == new Version(10, 8, 0) && newest.Executable.Contains("gs10.08.0"),
        "The newest numeric Ghostscript version was not selected.");
    Require(string.CompareOrdinal("gs9.56.1", "gs10.08.0") > 0, "Self-check: text order would have preferred the old gs9.x folder.");
    Require(GhostscriptLocator.ParseFolderVersion("gs10.03.1") == new Version(10, 3, 1), "Leading zeros must parse numerically.");
    Require(GhostscriptLocator.ParseFolderVersion("gs10") == new Version(10, 0), "A single-number folder must parse.");
    Require(GhostscriptLocator.ParseFolderVersion("gsview") is null && GhostscriptLocator.ParseFolderVersion("other") is null,
        "Non-version folders must not parse.");
    Require(GhostscriptLocator.IsBelowRecommended(new Version(10, 5, 1)) && GhostscriptLocator.IsBelowRecommended(null)
        && !GhostscriptLocator.IsBelowRecommended(GhostscriptLocator.RecommendedMinimum), "Minimum-version check is wrong.");
    Require(GhostscriptLocator.FindNewest(Path.Combine(root, "missing")) is null, "A missing root must return null.");
    return Task.CompletedTask;
}

Task CheckWorkSweep()
{
    var work = Path.Combine(checkRoot, "sweep-" + Guid.NewGuid().ToString("N"), "Work");
    string Make(string name, TimeSpan age, string? proof = null)
    {
        var folder = Path.Combine(work, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "request.json"), "{}");
        if (proof is not null) File.WriteAllText(Path.Combine(folder, WorkMaintenance.ProofFileName), proof);
        Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow - age);
        return folder;
    }
    var old = Make(Guid.NewGuid().ToString("N"), TimeSpan.FromDays(10));
    var fresh = Make(Guid.NewGuid().ToString("N"), TimeSpan.FromHours(1));
    var foreign = Make("my-own-folder", TimeSpan.FromDays(30));
    var alive = Make(Guid.NewGuid().ToString("N"), TimeSpan.FromDays(30),
        JsonSerializer.Serialize(new { OwnedProcessId = 0, ProcessStartUtcTicks = 0L, WorkerProcessId = Environment.ProcessId, CanTerminate = true }));
    var corrupt = Make(Guid.NewGuid().ToString("N"), TimeSpan.FromDays(10), "{ not json");
    var removed = WorkMaintenance.Sweep(work, TimeSpan.FromDays(7));
    Require(removed == 2, $"Expected 2 removed folders but removed {removed}.");
    Require(!Directory.Exists(old) && !Directory.Exists(corrupt), "Old job folders were not removed.");
    Require(Directory.Exists(fresh), "A recent job folder must be kept for the review windows.");
    Require(Directory.Exists(foreign), "A folder that is not a job id must never be touched.");
    Require(Directory.Exists(alive), "A folder whose worker is still running must be kept.");
    Require(WorkMaintenance.Sweep(Path.Combine(work, "missing"), TimeSpan.FromDays(7)) == 0, "A missing Work folder must be a no-op.");
    return Task.CompletedTask;
}

Task CheckWorkDeletionConfinement()
{
    var data = Path.Combine(checkRoot, "confine-" + Guid.NewGuid().ToString("N"));
    var job = Path.Combine(data, "Work", Guid.NewGuid().ToString("N"));
    var outside = Path.Combine(data, "Catalog");
    var named = Path.Combine(data, "Work", "not-a-job-id");
    foreach (var folder in new[] { job, outside, named }) Directory.CreateDirectory(folder);
    File.WriteAllText(Path.Combine(job, "x.png"), "x");
    Require(!WorkMaintenance.TryDeleteWorkDirectory(data, outside) && Directory.Exists(outside), "A folder outside Work must be refused.");
    Require(!WorkMaintenance.TryDeleteWorkDirectory(data, named) && Directory.Exists(named), "A non-job folder name must be refused.");
    Require(!WorkMaintenance.TryDeleteWorkDirectory(data, Path.Combine(data, "Work")) && Directory.Exists(Path.Combine(data, "Work")),
        "The Work root itself must be refused.");
    Require(WorkMaintenance.TryDeleteWorkDirectory(data, job) && !Directory.Exists(job), "A job folder inside Work must be removed.");
    Require(!WorkMaintenance.TryDeleteWorkDirectory(data, job), "Deleting a missing folder must return false without throwing.");
    return Task.CompletedTask;
}

Task CheckAppLog()
{
    var logs = Path.Combine(checkRoot, "logs-" + Guid.NewGuid().ToString("N"));
    AppLog.UseDirectory(logs);
    AppLog.Info("first\nsecond");
    AppLog.Warn("with exception", new InvalidOperationException("boom"));
    var file = Directory.GetFiles(logs, "raqi-*.log").Single();
    var text = File.ReadAllText(file);
    Require(text.Contains("[INFO] first second") && text.Contains("[WARN] with exception") && text.Contains("boom"),
        "The log did not contain the expected entries.");
    var blocker = Path.Combine(checkRoot, "log-blocker-" + Guid.NewGuid().ToString("N"));
    File.WriteAllText(blocker, "a file where a directory is needed");
    AppLog.UseDirectory(Path.Combine(blocker, "sub"));
    AppLog.Error("must not throw"); // logging failure may never reach the caller
    return Task.CompletedTask;
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static async Task ThrowsAsync(Func<Task> action, string message)
{
    try { await action(); }
    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or JsonException or NotSupportedException) { return; }
    throw new Exception(message);
}

sealed class ObservingStore(IBatchStore inner) : IBatchStore
{
    public Action<IndexedFile>? AfterCompletedSave { get; init; }
    public List<string> CompletedSaveIds { get; } = [];
    public string DataRoot => inner.DataRoot;
    public Task<BatchSnapshot> CreateBatchAsync(string sourceRoot, bool includeSubdirectories = true, CancellationToken cancellationToken = default) => inner.CreateBatchAsync(sourceRoot, includeSubdirectories, cancellationToken);
    public Task<IReadOnlyList<BatchManifest>> ListBatchesAsync(CancellationToken cancellationToken = default) => inner.ListBatchesAsync(cancellationToken);
    public Task<BatchSnapshot> LoadBatchAsync(string batchId, CancellationToken cancellationToken = default) => inner.LoadBatchAsync(batchId, cancellationToken);
    public Task SaveManifestAsync(BatchManifest manifest, CancellationToken cancellationToken = default) => inner.SaveManifestAsync(manifest, cancellationToken);
    public IDisposable AcquireBatchLock(string batchId) => inner.AcquireBatchLock(batchId);
    public async Task SaveFileAsync(string batchId, IndexedFile file, CancellationToken cancellationToken = default)
    {
        await inner.SaveFileAsync(batchId, file, cancellationToken);
        if (file.Status == FileStatus.Completed) { CompletedSaveIds.Add(file.Id); AfterCompletedSave?.Invoke(file); }
    }
}

sealed class InlineProgress(Action<IndexProgress> report) : IProgress<IndexProgress>
{
    public void Report(IndexProgress value) => report(value);
}



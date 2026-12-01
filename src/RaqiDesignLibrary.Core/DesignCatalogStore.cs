using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RaqiDesignLibrary.Core;

public sealed class DesignCatalogStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public string DataRoot { get; }
    private string CatalogDirectory => Path.Combine(DataRoot, "Catalog");
    private string StatePath => Path.Combine(CatalogDirectory, "catalog.json");
    public DesignCatalogStore(string dataRoot) => DataRoot = LocalPathPolicy.EnsureLocalDirectory(dataRoot, false);

    public async Task<IReadOnlyList<DesignCategory>> ListCategoriesAsync(CancellationToken token = default)
    {
        if (!Directory.Exists(CatalogDirectory)) return DesignCategories.All;
        using var lease = await AcquireAsync(token);
        return (await ReadAsync(token)).Categories.ToArray();
    }

    public async Task SaveCategoryAsync(int? id, string code, string name, CancellationToken token = default)
    {
        using var lease = await AcquireAsync(token);
        var state = await ReadAsync(token);
        name = name.Trim();
        code = code.Trim();
        if (name.Length is < 1 or > 80 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.'))
            throw new ArgumentException("أدخل اسم تصنيف صالحًا للمجلد.");
        if (state.Categories.Any(item => item.Id != id && item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("اسم التصنيف مستخدم.");
        if (id is int existing)
        {
            var index = state.Categories.FindIndex(item => item.Id == existing);
            if (index < 0) throw new ArgumentException("التصنيف غير موجود.");
            state.Categories[index] = state.Categories[index] with { Name = name };
        }
        else
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(code, "^[A-Za-z]{1,8}$") ||
                state.Categories.Any(item => item.Code.Equals(code, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("استخدم رمزًا فريدًا من حرف إلى ثمانية أحرف إنجليزية.");
            state.Categories.Add(new(state.Categories.Max(item => item.Id) + 1, code, name, ""));
        }
        await WriteAsync(state, token);
    }

    public async Task<IReadOnlyList<DesignAsset>> ListAsync(CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(CatalogDirectory)) return [];
        using var lease = await AcquireAsync(cancellationToken);
        var state = await ReadAsync(cancellationToken);
        return state.Assets.OrderBy(asset => asset.CategoryId ?? int.MaxValue)
            .ThenBy(asset => asset.Sequence ?? int.MaxValue).ThenBy(asset => asset.Title).ToArray();
    }

    public async Task<IReadOnlyList<DesignAsset>> ImportAsync(BatchSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        using var lease = await AcquireAsync(cancellationToken);
        var state = await ReadAsync(cancellationToken);
        foreach (var file in snapshot.Files.Where(file => file.Status == FileStatus.Completed
            && DesignFilePolicy.IsSupportedDesign(file.FullPath) && !DesignFilePolicy.IsBackup(file.FullPath)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var identity = "file:" + file.Sha256!.ToUpperInvariant();
            var existing = state.Assets.FirstOrDefault(asset => asset.IdentityKey == identity);
            if (existing is not null)
            {
                if (!existing.SourceAliases.Contains(file.FullPath, StringComparer.OrdinalIgnoreCase)
                    && !existing.SourcePath.Equals(file.FullPath, StringComparison.OrdinalIgnoreCase)) existing.SourceAliases.Add(file.FullPath);
                continue;
            }
            state.Assets.Add(new DesignAsset
            {
                Id = IdentityId(identity), IdentityKey = identity, SourcePath = file.FullPath,
                SourceSha256 = file.Sha256!, SourceBatchId = snapshot.Manifest.Id,
                OriginalName = Path.GetFileName(file.FullPath), Title = Path.GetFileNameWithoutExtension(file.FullPath),
                DesignPath = file.FullPath, DesignSha256 = file.Sha256!,
                Extension = Path.GetExtension(file.FullPath).ToLowerInvariant()
            });
        }
        await WriteAsync(state, cancellationToken);
        return state.Assets;
    }

    public async Task<DesignAsset> SaveReviewAsync(string assetId, string title, int categoryId, string keywords,
        bool confirmStandalone, string? previewEntryName, CancellationToken cancellationToken = default)
    {
        using var lease = await AcquireAsync(cancellationToken);
        var state = await ReadAsync(cancellationToken);
        var asset = Find(state, assetId);
        var category = GetCategory(state, categoryId);
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("أدخل اسمًا وصفيًا للتصميم.");
        if (confirmStandalone && asset.Extension == ".pdf" && !asset.IsExtracted)
            throw new InvalidOperationException("حلل الدفعة واعتمد صفحة PDF مستقلة من المراجعة الجماعية.");
        if (confirmStandalone && asset.Extension == ".cdr" && !asset.IsExtracted && string.IsNullOrWhiteSpace(previewEntryName))
            throw new InvalidOperationException("اختر صورة المعاينة المطابقة للتصميم قبل اعتماد ملف CDR مستقلًا.");
        // A previously assigned code belongs permanently to this identity. Reclassification
        // reserves a new code in the destination category and keeps the old code searchable.
        if (asset.Code is not null && asset.CategoryId != categoryId)
        {
            asset.PreviousCodes.Add(asset.Code);
            asset.Code = null;
            asset.Sequence = null;
        }
        asset.CategoryId = categoryId;
        asset.Title = title.Trim();
        asset.Keywords = keywords.Trim();
        asset.IsStandalone = confirmStandalone;
        if (!asset.IsExtracted && !string.Equals(asset.PreviewEntryName, previewEntryName, StringComparison.Ordinal))
            asset.ThumbnailPath = null;
        asset.PreviewEntryName = previewEntryName;
        asset.LastError = null;
        if (confirmStandalone && asset.Code is null) AllocateCode(state, asset, category);
        asset.UpdatedUtc = DateTimeOffset.UtcNow;
        await WriteAsync(state, cancellationToken);
        return asset;
    }

    public async Task<DesignAsset> RegisterExtractedAsync(DesignAsset source, int pageNumber,
        IReadOnlyList<int> shapeIds, int categoryId, string title, string extractedCdrPath, string previewPngPath,
        CancellationToken cancellationToken = default)
    {
        if (pageNumber < 1 || shapeIds.Any(id => id <= 0)) throw new ArgumentException("الصفحة أو العناصر المحددة غير صالحة.");
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("أدخل اسم التصميم المستخرج.");
        var extension = source.Extension == ".pdf" ? ".pdf" : ".cdr";
        ValidateExistingFile(extractedCdrPath, extension);
        ValidateExistingFile(previewPngPath, ".png");
        if (!LocalPathPolicy.IsWithin(extractedCdrPath, Path.Combine(DataRoot, "Work"))
            || !LocalPathPolicy.IsWithin(previewPngPath, Path.Combine(DataRoot, "Work")))
            throw new InvalidOperationException("تُسجّل فقط مخرجات عامل الاستخراج داخل مساحة عمل البرنامج.");
        using var lease = await AcquireAsync(cancellationToken);
        var state = await ReadAsync(cancellationToken);
        var category = GetCategory(state, categoryId);
        var storedSource = Find(state, source.Id);
        if (storedSource.SourceSha256 != source.SourceSha256) throw new InvalidOperationException("تغير مرجع المصدر؛ أعد قراءة الدفعة.");
        var selection = shapeIds.Count == 0 ? "page" : string.Join(",", shapeIds.Distinct().Order());
        var identity = $"extract:{source.SourceSha256}:{pageNumber}:{selection}";
        var existing = state.Assets.FirstOrDefault(asset => asset.IdentityKey == identity);
        if (existing is not null) return existing;
        var id = IdentityId(identity);
        var directory = Path.Combine(CatalogDirectory, "Designs", id);
        LocalPathPolicy.EnsureLocalDirectory(directory, false);
        Directory.CreateDirectory(directory);
        var designPath = Path.Combine(directory, "design" + extension);
        var thumbnailPath = Path.Combine(directory, "preview.png");
        await CopyVerifiedAsync(extractedCdrPath, designPath, cancellationToken);
        await CopyVerifiedAsync(previewPngPath, thumbnailPath, cancellationToken);
        var asset = new DesignAsset
        {
            Id = id, IdentityKey = identity, SourcePath = source.SourcePath, SourceSha256 = source.SourceSha256,
            SourceBatchId = source.SourceBatchId, OriginalName = source.OriginalName,
            DesignPath = designPath, DesignSha256 = await HashAsync(designPath, cancellationToken),
            Extension = extension, Title = title.Trim(), CategoryId = categoryId, IsStandalone = true,
            IsExtracted = true, SourcePage = pageNumber, SourceShapeIds = shapeIds.Distinct().Order().ToList(),
            ThumbnailPath = thumbnailPath
        };
        AllocateCode(state, asset, category);
        state.Assets.Add(asset);
        await WriteAsync(state, cancellationToken);
        return asset;
    }

    public async Task UpdateThumbnailAsync(string id, string path, CancellationToken cancellationToken = default)
    {
        ValidateExistingFile(path, ".png");
        if (!LocalPathPolicy.IsWithin(path, CatalogDirectory)) throw new ArgumentException("المعاينة يجب أن تكون داخل فهرس البرنامج.");
        using var lease = await AcquireAsync(cancellationToken);
        var state = await ReadAsync(cancellationToken);
        var asset = Find(state, id);
        asset.ThumbnailPath = path;
        await WriteAsync(state, cancellationToken);
    }

    public async Task RecordExportAsync(string id, string directory, CancellationToken cancellationToken = default)
    {
        using var lease = await AcquireAsync(cancellationToken);
        var state = await ReadAsync(cancellationToken);
        Find(state, id).LastExportDirectory = directory;
        await WriteAsync(state, cancellationToken);
    }

    private void AllocateCode(CatalogState state, DesignAsset asset, DesignCategory category)
    {
        var reservations = Path.Combine(CatalogDirectory, "Reservations");
        LocalPathPolicy.EnsureLocalDirectory(reservations, false);
        Directory.CreateDirectory(reservations);
        var last = state.Counters.GetValueOrDefault(category.Id);
        foreach (var file in Directory.EnumerateFiles(reservations, category.Id.ToString("D2") + "-*.reserved"))
        {
            if (int.TryParse(Path.GetFileNameWithoutExtension(file).Split('-').Last(), out var sequence)) last = Math.Max(last, sequence);
        }
        last = Math.Max(last, state.Assets.Where(item => item.CategoryId == category.Id).Select(item => item.Sequence ?? 0).DefaultIfEmpty().Max());
        var next = checked(last + 1);
        var code = category.FormatCode(next);
        var reservation = Path.Combine(reservations, $"{category.Id:D2}-{next:D4}.reserved");
        LocalPathPolicy.EnsureNoReparseAncestors(reservation);
        using (var stream = new FileStream(reservation, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(Encoding.UTF8.GetBytes(asset.Id + "\n" + code));
            stream.Flush(true);
        }
        state.Counters[category.Id] = next;
        asset.Sequence = next;
        asset.Code = code;
    }

    private async Task<IDisposable> AcquireAsync(CancellationToken cancellationToken)
    {
        LocalPathPolicy.EnsureLocalDirectory(CatalogDirectory, false);
        Directory.CreateDirectory(CatalogDirectory);
        var lockPath = Path.Combine(CatalogDirectory, ".catalog.lock");
        LocalPathPolicy.EnsureNoReparseAncestors(lockPath);
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 100) { await Task.Delay(100, cancellationToken); }
            catch (IOException ex) { throw new IOException("فهرس التصاميم مشغول في نافذة أخرى؛ حاول بعد انتهاء الحفظ.", ex); }
        }
    }

    private async Task<CatalogState> ReadAsync(CancellationToken cancellationToken)
    {
        LocalPathPolicy.EnsureNoReparseAncestors(StatePath);
        if (!File.Exists(StatePath)) return new CatalogState();
        await using var stream = new FileStream(StatePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var state = await JsonSerializer.DeserializeAsync<CatalogState>(stream, JsonOptions, cancellationToken)
            ?? throw new InvalidDataException("فهرس التصاميم فارغ.");
        if (state.SchemaVersion != 1 || state.Assets is null || state.Counters is null)
            throw new InvalidDataException("إصدار فهرس التصاميم غير مدعوم؛ لم تتم إعادة ضبط العدّادات.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in state.Assets)
        {
            if (!Guid.TryParseExact(asset.Id, "N", out _) || !ids.Add(asset.Id)
                || !DesignFilePolicy.IsSupportedDesign(asset.DesignPath)) throw new InvalidDataException("سجل تصميم غير صالح.");
            if (asset.CategoryId is { } categoryId) asset.Category = GetCategory(state, categoryId);
            if (asset.Code is not null && (asset.Sequence is not { } sequence || asset.CategoryId is not { } id
                || asset.Code != GetCategory(state, id).FormatCode(sequence) || !codes.Add(asset.Code)))
                throw new InvalidDataException("يوجد تعارض في أكواد التصاميم؛ لم يتم تخصيص أرقام جديدة.");
            foreach (var alias in asset.PreviousCodes)
                if (!codes.Add(alias)) throw new InvalidDataException("تعارض في كود سابق؛ راجع الفهرس.");
        }
        return state;
    }

    private async Task WriteAsync(CatalogState state, CancellationToken cancellationToken)
    {
        var temporary = Path.Combine(CatalogDirectory, ".catalog." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                16384, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, state, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            LocalPathPolicy.EnsureNoReparseAncestors(StatePath);
            if (File.Exists(StatePath)) File.Replace(temporary, StatePath, null);
            else File.Move(temporary, StatePath);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static DesignAsset Find(CatalogState state, string id) => state.Assets.FirstOrDefault(asset => asset.Id == id)
        ?? throw new KeyNotFoundException("التصميم غير موجود في الفهرس.");
    private static DesignCategory GetCategory(CatalogState state, int id) =>
        state.Categories.FirstOrDefault(item => item.Id == id) ?? throw new InvalidDataException("التصنيف غير موجود.");
    private static string IdentityId(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32].ToLowerInvariant();
    private static void ValidateExistingFile(string path, string extension)
    {
        LocalPathPolicy.EnsureLocalDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        LocalPathPolicy.EnsureNoReparseAncestors(path);
        if (!Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new FileNotFoundException("ملف النتيجة المطلوب غير موجود أو صيغته غير صحيحة.", path);
    }
    public static async Task<string> HashAsync(string path, CancellationToken cancellationToken = default)
    {
        LocalPathPolicy.EnsureNoReparseAncestors(path);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }
    private static async Task CopyVerifiedAsync(string source, string destination, CancellationToken cancellationToken)
    {
        if (File.Exists(destination))
        {
            if (await HashAsync(source, cancellationToken) != await HashAsync(destination, cancellationToken))
                throw new IOException("توجد نتيجة مختلفة في مساحة التصميم؛ لم تُستبدل.");
            return;
        }
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await input.CopyToAsync(output, cancellationToken);
        await output.FlushAsync(cancellationToken);
        output.Flush(true);
    }
}

public static class DesignCategorySuggester
{
    public static DesignCategory? Suggest(string text)
    {
        var value = text.ToLowerInvariant();
        (int Id, string[] Words)[] rules = [
            (7,["مبخر","مباخر","incense"]), (12,["اسم مكتبي","أسماء مكتبية","اسماء مكتبية","nameplate"]),
            (11,["مدرس","مدرسي","school"]), (3,["قالب علب","قوالب علب","dieline"]),
            (8,["علب","علبة","box"]), (9,["حائط","لوحة","استاند","ستاند","stand"]),
            (10,["توزيع","توزيعات","favor"]), (6,["درع","دروع","award","trophy"]),
            (1,["مخطوط","خط عربي","calligraphy"]), (5,["زخرف","إطار","اطار","ornament","frame"]),
            (4,["كرت","بطاقة","طباعة","مطبوع","print","card"]), (2,["ليزر","قص","حفر","laser","cut","engrave"]),
            (13,["هدية","هدايا","gift"])];
        foreach (var rule in rules) if (rule.Words.Any(word => value.Contains(word))) return DesignCategories.Get(rule.Id);
        return null;
    }
}

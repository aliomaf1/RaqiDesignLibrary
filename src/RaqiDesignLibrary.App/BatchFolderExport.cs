using System.IO;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.App;

internal static class BatchFolderExport
{
    public static async Task<string> WriteAsync(IndexedFile file, string root, CancellationToken token)
    {
        var extension = Path.GetExtension(file.FullPath).ToLowerInvariant();
        if (file.Status != FileStatus.Completed || !PrimaryDesignFormats.Includes(extension))
            throw new InvalidOperationException("يلزم ملف من الصيغ الخمس الأساسية مكتمل الفهرسة.");
        LocalPathPolicy.EnsureLocalDirectory(root);
        LocalPathPolicy.EnsureNoReparseAncestors(file.FullPath);
        var stem = Path.GetFileNameWithoutExtension(file.FullPath);
        var name = (stem.Length > 80 ? stem[..80] : stem) + "-" + file.Id[..12];
        if (extension == ".pdf") name += "-" + file.Sha256![..8];
        var existing = Path.Combine(root, name + extension);
        var existingPreview = Path.Combine(root, name + ".png");
        LocalPathPolicy.EnsureNoReparseAncestors(existing);
        LocalPathPolicy.EnsureNoReparseAncestors(existingPreview);
        if (File.Exists(existing) && File.Exists(existingPreview)
            && string.Equals(await DesignCatalogStore.HashAsync(existing, token), file.Sha256, StringComparison.OrdinalIgnoreCase))
            return existing;
        var stage = Path.Combine(root, ".raqi-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        var copy = Path.Combine(stage, name + extension);
        var png = Path.Combine(stage, name + ".png");
        try
        {
            await using (var input = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            await using (var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await input.CopyToAsync(output, token);
            if (!string.Equals(await DesignCatalogStore.HashAsync(copy, token), file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("تغير الملف منذ فهرسته.");
            if (extension == ".pdf")
            {
                var pages = await PrimaryDesignFormats.SplitPdfAsync(copy, stage, token);
                var pending = new List<(string Design, string Preview)>();
                for (var i = 0; i < pages.Length; i++)
                {
                    var pageFile = Path.Combine(stage, $"{name}-p{i+1:D4}.pdf");
                    File.Move(pages[i], pageFile);
                    var pagePreview = Path.ChangeExtension(pageFile, ".png");
                    var existingPage = Path.Combine(root, Path.GetFileName(pageFile));
                    var existingPng = Path.ChangeExtension(existingPage, ".png");
                    LocalPathPolicy.EnsureNoReparseAncestors(existingPage);
                    LocalPathPolicy.EnsureNoReparseAncestors(existingPng);
                    if (File.Exists(existingPage) && File.Exists(existingPng)) continue;
                    await DesignPngExporter.WriteAsync(pageFile, pagePreview, null, token);
                    pending.Add((pageFile, pagePreview));
                }
                token.ThrowIfCancellationRequested();
                foreach (var item in pending) PublishFiles(item.Design, item.Preview, root);
                return Path.Combine(root, $"{name}-p0001.pdf");
            }
            string? entry = null;
            if (extension == ".cdr")
            {
                var entries = await CdrPreviewReader.ListEntriesAsync(copy, token);
                entry = entries.FirstOrDefault()?.EntryName
                    ?? throw new IOException("لا توجد صورة مضمّنة يمكن إخراجها. يحتاج الملف إلى معالجة عبر CorelDRAW.");
            }
            await DesignPngExporter.WriteAsync(copy, png, entry, token);
            token.ThrowIfCancellationRequested();
            return PublishFiles(copy, png, root);
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                LocalPathPolicy.EnsureNoReparseAncestors(stage);
                foreach (var temporary in Directory.EnumerateFiles(stage)) File.Delete(temporary);
                Directory.Delete(stage);
            }
        }
    }

    internal static string PublishFiles(string design, string? preview, string folder)
    {
        var target = Path.Combine(folder, Path.GetFileName(design));
        var image = preview is null ? null : Path.Combine(folder, Path.GetFileName(preview));
        LocalPathPolicy.EnsureNoReparseAncestors(target);
        if (image is not null) LocalPathPolicy.EnsureNoReparseAncestors(image);
        File.Move(design, target);
        try
        {
            if (image is not null) File.Move(preview!, image);
        }
        catch
        {
            File.Delete(target);
            throw;
        }
        return target;
    }
}

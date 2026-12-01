using System.IO;
using System.IO.Compression;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.App;

internal sealed class DesignLibraryService(DesignCatalogStore store)
{
    public string ClassifiedRoot => Path.Combine(store.DataRoot, "الفرز النهائي", "حسب التصنيف");

    public Task<string> PlaceInCategoryAsync(DesignAsset asset, CancellationToken token)
    {
        LocalPathPolicy.EnsureLocalDirectory(ClassifiedRoot, false);
        Directory.CreateDirectory(ClassifiedRoot);
        return ExportAsync(asset, ClassifiedRoot, token, requirePreview: true);
    }

    public async Task<string> EnsureThumbnailAsync(DesignAsset asset, CancellationToken token)
    {
        if (asset.ThumbnailPath is { } existing && File.Exists(existing)) return existing;
        var directory = Path.Combine(store.DataRoot, "Catalog", "Thumbnails");
        LocalPathPolicy.EnsureLocalDirectory(directory, false);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".png");
        await DesignPngExporter.WriteAsync(asset.DesignPath, path, asset.PreviewEntryName, token);
        await store.UpdateThumbnailAsync(asset.Id, path, token);
        return path;
    }

    public async Task<string> ExportAsync(DesignAsset asset, string outputRoot, CancellationToken token, bool requirePreview = false)
    {
        asset = (await store.ListAsync(token)).Single(item => item.Id == asset.Id);
        if (!asset.CanExport || asset.Category is null) throw new InvalidOperationException("اعتمد التصميم وتصنيفه أولًا.");
        var output = LocalPathPolicy.EnsureLocalDirectory(outputRoot);
        var category = Path.Combine(output, asset.Category.FolderName);
        LocalPathPolicy.EnsureLocalDirectory(category, false);
        Directory.CreateDirectory(category);
        var staging = Path.Combine(category, ".raqi-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        var design = Path.Combine(staging, asset.Code + asset.Extension);
        var png = Path.Combine(staging, asset.Code + ".png");
        if (asset.Extension == ".png") png = Path.Combine(staging, asset.Code + "-preview.png");
        string? warning = null;
        string destination;
        try
        {
            LocalPathPolicy.EnsureNoReparseAncestors(asset.DesignPath);
            await using (var input = new FileStream(asset.DesignPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            await using (var copy = new FileStream(design, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await input.CopyToAsync(copy, token);
            if (!string.Equals(await DesignCatalogStore.HashAsync(design, token), asset.DesignSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("تغير ملف التصميم منذ الفهرسة. حدّث الدفعة أولًا.");
            if (asset.ThumbnailPath is { } thumb && File.Exists(thumb)
                && LocalPathPolicy.IsWithin(thumb, Path.Combine(store.DataRoot, "Catalog")))
            {
                LocalPathPolicy.EnsureNoReparseAncestors(thumb);
                File.Copy(thumb, png);
            }
            else if (DesignPngExporter.SupportsPreview(asset.Extension))
            {
                try { await DesignPngExporter.WriteAsync(design, png, asset.PreviewEntryName, token); }
                catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or FormatException)
                { warning = ex.Message; }
            }
            else warning = "معاينة PNG غير متاحة لهذه الصيغة.";
            if (requirePreview && (warning is not null || !File.Exists(png)))
                throw new InvalidOperationException(warning ?? "تعذر إنشاء صورة PNG لهذا التصميم.");
            token.ThrowIfCancellationRequested();
            destination = BatchFolderExport.PublishFiles(design, File.Exists(png) ? png : null, category);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                LocalPathPolicy.EnsureNoReparseAncestors(staging);
                if (File.Exists(design)) File.Delete(design);
                if (File.Exists(png)) File.Delete(png);
                Directory.Delete(staging);
            }
        }
        await store.RecordExportAsync(asset.Id, category, CancellationToken.None);
        return warning is null ? destination : destination + " — " + warning;
    }

    public Task ExportExcelAsync(string outputPath, IReadOnlyList<DesignAsset> assets, CancellationToken token) =>
        Task.Run(() => WriteWorkbook(outputPath, assets, token), token);

    private static void WriteWorkbook(string path, IReadOnlyList<DesignAsset> assets, CancellationToken token)
    {
        var rows = new List<string[]> { new[] { "الكود", "التسلسل", "الاسم", "الاسم الأصلي", "رقم التصنيف", "التصنيف", "الصيغة", "المصدر", "الصفحة", "مجلد التصدير" } };
        rows.AddRange(assets.Select(a => new[] { a.Code ?? "", a.Sequence?.ToString("D4") ?? "", a.Title, a.OriginalName,
            a.CategoryId?.ToString() ?? "", a.Category?.Name ?? "", a.Extension, a.SourcePath, a.SourcePage?.ToString() ?? "", a.LastExportDirectory ?? "" }));
        WriteRows(path, rows, token);
    }

    internal static void WriteRows(string path, IReadOnlyList<string[]> rows, CancellationToken token)
    {
        LocalPathPolicy.EnsureLocalDirectory(Path.GetDirectoryName(path)!);
        LocalPathPolicy.EnsureNoReparseAncestors(path);
        XNamespace x = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XNamespace rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        var sheet = new XElement(x+"worksheet",
            new XElement(x+"sheetViews", new XElement(x+"sheetView", new XAttribute("workbookViewId", 0), new XAttribute("rightToLeft", 1))),
            new XElement(x+"sheetData", rows.Select((row, i) => new XElement(x+"row", new XAttribute("r", i+1),
                row.Select((cell, j) => new XElement(x+"c", new XAttribute("r", $"{(char)('A'+j)}{i+1}"), new XAttribute("t","inlineStr"),
                    new XElement(x+"is", new XElement(x+"t", new string(cell.Where(System.Xml.XmlConvert.IsXmlChar).ToArray())))))))),
            new XElement(x+"autoFilter", new XAttribute("ref", $"A1:{(char)('A' + rows[0].Length - 1)}{rows.Count}")));
        token.ThrowIfCancellationRequested();
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                void Write(string name, string value) { using var writer = new StreamWriter(zip.CreateEntry(name).Open()); writer.Write(value); }
                Write("[Content_Types].xml", """<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/></Types>""");
                Write("_rels/.rels", """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
                Write("xl/_rels/workbook.xml.rels", """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/></Relationships>""");
                Write("xl/workbook.xml", new XElement(x+"workbook",new XElement(x+"sheets",new XElement(x+"sheet",new XAttribute("name","التصاميم"),new XAttribute("sheetId",1),new XAttribute(rel+"id","rId1")))).ToString());
                Write("xl/worksheets/sheet1.xml", sheet.ToString());
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}


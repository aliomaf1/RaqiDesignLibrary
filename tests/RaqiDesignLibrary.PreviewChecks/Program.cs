using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RaqiDesignLibrary.App;
using RaqiDesignLibrary.Core;

internal static class Program
{
    [STAThread]
    private static int Main() => RunAsync().GetAwaiter().GetResult();

    private static async Task<int> RunAsync()
    {
        var workspace = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var root = Path.Combine(workspace, ".build", "preview-checks", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var checks = new (string Name, Func<Task> Run)[]
        {
            ("folder export preserves page names, fallback cards and manual Excel column", async () =>
            {
                var input = Directory.CreateDirectory(Path.Combine(root, "شهر 6")).FullName;
                var child = Directory.CreateDirectory(Path.Combine(input, "الأسبوع الثاني")).FullName;
                var parent = Directory.CreateDirectory(Path.Combine(root, "copies")).FullName;
                var fixtures = Environment.GetEnvironmentVariable("RAQI_FIVE_FORMAT_FIXTURES");
                var hasPdf = !string.IsNullOrEmpty(fixtures);
                if (hasPdf) File.Copy(Path.Combine(fixtures!, "2026-11-30.pdf"), Path.Combine(input, "1-6-2022.pdf"));
                const string commands = "IN;SP1;PU0,0;PD100,0,100,50,0,50,0,0;PU;";
                await File.WriteAllTextAsync(Path.Combine(input, "1-6-2022.plt"), commands);
                await File.WriteAllTextAsync(Path.Combine(child, "2-6-2022.xyz"), "preserve this");
                await File.WriteAllTextAsync(Path.Combine(input, "THUMBS.DB"), "ignore");
                await File.WriteAllTextAsync(Path.Combine(child, "desktop.ini"), "ignore");
                var run = await FolderPageExport.RunAsync(input, parent, null, CancellationToken.None);
                Require(Path.GetFileName(run.Directory) == "شهر 6", "Root name changed.");
                var plt = hasPdf ? "1-6-2022-plt" : "1-6-2022";
                Require(await File.ReadAllTextAsync(Path.Combine(run.Directory, plt + ".plt")) == commands, "PLT bytes changed.");
                Require(LoadPng(Path.Combine(run.Directory, plt + ".png")).PixelWidth > 0, "PLT preview missing.");
                var branded = BrandedWebpPreview.Read(Path.Combine(run.Directory, plt + ".webp"));
                Require(branded.PixelWidth == 800 && branded.PixelHeight == 800, "Branded preview has incorrect dimensions.");
                var pixels = new byte[800 * 800 * 4];
                branded.CopyPixels(pixels, 3200, 0);
                var darkTop = Enumerable.Range(0, 800 * 628).Where(i => i % 800 >= 114 && i % 800 < 686 && i / 800 >= 56 && pixels[i * 4] < 70 && pixels[i * 4 + 1] < 70 && pixels[i * 4 + 2] < 70).ToArray();
                Require(darkTop.Length > 500 && Math.Abs(darkTop.Average(i => i % 800) - 400) < 10 &&
                    Math.Abs(darkTop.Average(i => i / 800) - 342) < 10, "Design was not centered above the template text.");
                Require(!File.Exists(Path.Combine(run.Directory, "THUMBS.DB")) && !File.Exists(Path.Combine(run.Directory, "THUMBS.webp")), "System file was exported.");
                if (hasPdf)
                {
                    for (var page = 1; page <= 2; page++)
                    {
                        var stem = "1-6-2022-pdf-" + page;
                        var split = await PrimaryDesignFormats.SplitPdfAsync(Path.Combine(run.Directory, stem + ".pdf"),
                            Path.Combine(root, $"verify-folder-pdf-{page}"), CancellationToken.None);
                        Require(split.Length == 1 && LoadPng(Path.Combine(run.Directory, stem + ".png")).PixelWidth > 0, "PDF page and preview did not match.");
                    }
                }
                var nested = Path.Combine(run.Directory, "الأسبوع الثاني");
                Require(File.Exists(Path.Combine(nested, "2-6-2022.xyz")) && LoadPng(Path.Combine(nested, "2-6-2022.png")).PixelWidth == 900, "Unsupported extension was not preserved and marked.");
                foreach (var directory in new[] { run.Directory, nested })
                {
                    using var workbook = ZipFile.OpenRead(Path.Combine(directory, "فهرس الملفات.xlsx"));
                    using var stream = workbook.GetEntry("xl/worksheets/sheet1.xml")!.Open();
                    var sheet = System.Xml.Linq.XDocument.Load(stream);
                    var ns = sheet.Root!.Name.Namespace;
                    var rows = sheet.Descendants(ns + "row").ToArray();
                    Require(rows[0].Elements().ElementAt(5).Value == "التصنيف" && rows.Skip(1).All(row => row.Elements().ElementAt(5).Value == ""), "Manual category cells are not blank.");
                }
                Require(run.WebpCount == (hasPdf ? 3 : 1) && !File.Exists(Path.Combine(nested, "desktop.ini")), "Unexpected branded preview count or nested system file.");
                Require(run.Placeholders == 1, "Expected one fallback card.");
                var customPath = Path.Combine(root, "custom.png");
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32,
                    null, Enumerable.Repeat(new byte[] { 40, 90, 180, 255 }, 4).SelectMany(pixel => pixel).ToArray(), 8)));
                using (var stream = File.Create(customPath)) encoder.Save(stream);
                var customParent = Directory.CreateDirectory(Path.Combine(root, "custom-copies")).FullName;
                var customRun = await FolderPageExport.RunAsync(input, customParent, null, CancellationToken.None,
                    BrandedWebpPreview.LoadCustomTemplate(customPath));
                var custom = BrandedWebpPreview.Read(Path.Combine(customRun.Directory, plt + ".webp"));
                var corner = PixelAt(custom, 20, 20);
                Require(custom.PixelWidth == 800 && custom.PixelHeight == 800 && corner[2] > 160 && corner[0] < 65,
                    "Selected background was not applied to the WebP export.");
                Console.WriteLine("Verified folder output: " + run.Directory);
            }),
            ("visual references persist and compare without a model server", async () =>
            {
                BitmapSource DrawShape(bool horizontal, int offset)
                {
                    var pixels = Enumerable.Repeat((byte)255, 150 * 150 * 4).ToArray();
                    for (var y = 20; y < 100; y++)
                    for (var x = 20; x < 100; x++)
                    {
                        if (horizontal ? y is < 45 or > 50 : x is < 45 or > 50) continue;
                        var index = ((y + offset) * 150 + x + offset) * 4;
                        pixels[index] = pixels[index + 1] = pixels[index + 2] = 0;
                    }
                    var image = BitmapSource.Create(150, 150, 96, 96, PixelFormats.Bgra32, null, pixels, 600);
                    image.Freeze();
                    return image;
                }
                var library = new ReferenceLibrary(root);
                for (var i = 0; i < 2; i++)
                {
                    var path = Path.Combine(root, $"reference-{i}.png");
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(DrawShape(i == 0, 0)));
                    using (var file = File.Create(path)) encoder.Save(file);
                    Require(await library.AddAsync(path, i + 1, CancellationToken.None), "Reference was not saved.");
                    Require(!await library.AddAsync(path, i + 1, CancellationToken.None), "Duplicate reference was added.");
                }
                var saved = new ReferenceLibrary(root).Load();
                var match = ReferenceLibrary.Find(DrawShape(true, 9), saved);
                Require(match is { Accepted: true, Reference.CategoryId: 1 }, "Shifted drawing was not matched.");
                Require(ReferenceLibrary.Find(DrawShape(true, 9), saved.Where(item => item.CategoryId == 1).ToArray()) is { Accepted: false },
                    "Single category should not pass the comparison margin.");
            }),
            ("visual suggestions persist and invalidate when inputs change", async () =>
            {
                var key = VisualSuggestionCache.Key("model:old", "source", 1, "preview", "", DesignCategories.All);
                var cache = new VisualSuggestionCache(root);
                Require(await cache.ReadAsync(key, CancellationToken.None) is null, "Unexpected cache hit.");
                await cache.WriteAsync(key, new(2, "shape evidence"), CancellationToken.None);
                var read = await new VisualSuggestionCache(root).ReadAsync(key, CancellationToken.None);
                Require(read == new VisualSuggestionCache.Result(2, "shape evidence"), "Suggestion did not survive a new cache instance.");
                foreach (var changed in new[]
                {
                    VisualSuggestionCache.Key("model:new", "source", 1, "preview", "", DesignCategories.All),
                    VisualSuggestionCache.Key("model:old", "changed", 1, "preview", "", DesignCategories.All),
                    VisualSuggestionCache.Key("model:old", "source", 2, "preview", "", DesignCategories.All),
                    VisualSuggestionCache.Key("model:old", "source", 1, "preview", "", DesignCategories.All.Skip(1).ToArray())
                })
                    Require(await cache.ReadAsync(changed, CancellationToken.None) is null, "Outdated suggestion was reused.");
            }),
            ("five primary formats through review and independent export", async () =>
            {
                var fixtures = Environment.GetEnvironmentVariable("RAQI_FIVE_FORMAT_FIXTURES");
                if (string.IsNullOrEmpty(fixtures)) return;
                var source = Directory.CreateDirectory(Path.Combine(root, "all-source")).FullName;
                var output = Directory.CreateDirectory(Path.Combine(root, "all-sorted")).FullName;
                var raw = Directory.CreateDirectory(Path.Combine(root, "all-automatic")).FullName;
                var data = Path.Combine(root, "all-index");
                foreach (var extension in new[] { "svg", "dxf", "pdf" })
                    File.Copy(Path.Combine(fixtures, "2026-11-30." + extension), Path.Combine(source, "2026-11-30." + extension));
                await File.WriteAllTextAsync(Path.Combine(source, "2026-11-30.plt"), "IN;SP1;PU0,0;PD100,0,100,50,0,50,0,0;PU;");
                using (var zip = ZipFile.Open(Path.Combine(source, "2026-11-30.cdr"), ZipArchiveMode.Create))
                    WriteSolidPng(zip, "previews/page1.png", 200, 100, 40, 90, 150);
                var batches = new JsonBatchStore(data);
                var batch = await batches.CreateBatchAsync(source);
                batch = await new IndexingEngine(batches).RunAsync(batch.Manifest.Id);
                Require(batch.Files.Count == 5 && batch.Files.All(file => file.Status == FileStatus.Completed), "Five inputs were not indexed.");
                var catalog = new DesignCatalogStore(data);
                await catalog.ImportAsync(batch);
                var library = new DesignLibraryService(catalog);
                foreach (var asset in await catalog.ListAsync())
                {
                    var indexed = batch.Files.Single(file => file.FullPath == asset.SourcePath);
                    var previewCopy = await BatchFolderExport.WriteAsync(indexed, raw, CancellationToken.None);
                    Require(LoadPng(Path.ChangeExtension(previewCopy, ".png")).PixelWidth > 0, "Automatic batch PNG is unreadable.");
                    Require(!asset.CanExport, "The design was approved before review.");
                    if (asset.Extension == ".pdf")
                    {
                        var work = Path.Combine(data, "Work", "pdf-test");
                        var pages = await PrimaryDesignFormats.SplitPdfAsync(asset.DesignPath, work, CancellationToken.None);
                        Require(pages.Length == 2, $"Expected two PDF pages, obtained {pages.Length}.");
                        for (var i = 0; i < pages.Length; i++)
                        {
                            var png = Path.ChangeExtension(pages[i], ".png");
                            await DesignPngExporter.WriteAsync(pages[i], png, null, CancellationToken.None);
                            var reviewed = await catalog.RegisterExtractedAsync(asset, i + 1, [], 3, "صفحة " + (i + 1), pages[i], png);
                            var exported = await library.ExportAsync(reviewed, output, CancellationToken.None, requirePreview: true);
                            var verify = await PrimaryDesignFormats.SplitPdfAsync(exported, Path.Combine(work, "verify-" + i), CancellationToken.None);
                            Require(verify.Length == 1 && LoadPng(Path.ChangeExtension(exported, ".png")).PixelWidth > 0, "Invalid PDF page pair.");
                        }
                    }
                    else
                    {
                        var entry = asset.Extension == ".cdr" ? "previews/page1.png" : null;
                        var approved = await catalog.SaveReviewAsync(asset.Id, "اختبار " + asset.Extension, 3, "", true, entry);
                        var exported = await library.ExportAsync(approved, output, CancellationToken.None, requirePreview: true);
                        Require(await DesignCatalogStore.HashAsync(exported) == asset.SourceSha256, "Source bytes differed for " + asset.Extension);
                        Require(LoadPng(Path.ChangeExtension(exported, ".png")).PixelWidth > 0, "Unreadable preview.");
                    }
                    Require(await DesignCatalogStore.HashAsync(asset.SourcePath) == asset.SourceSha256, "Input changed.");
                    Console.WriteLine("Verified primary format " + asset.Extension);
                }
                Require(Directory.GetFiles(raw, "*.pdf").Length == 2, "Automatic PDF export missed a page.");
                Require(Directory.GetFiles(output, "*.png", SearchOption.AllDirectories).Length == 6, "Expected six reviewed PNG files.");
                Console.WriteLine("Five-format output: " + output);
            }),
            ("scan, approve, export original and PNG, and report", async () =>
            {
                var source = Directory.CreateDirectory(Path.Combine(root, "workflow-source")).FullName;
                var output = Directory.CreateDirectory(Path.Combine(root, "workflow-output")).FullName;
                var data = Path.Combine(root, "workflow-index");
                var path = Path.Combine(source, "laser.plt");
                const string design = "IN;SP1;PU0,0;PD100,0,100,50,0,50,0,0;PU;";
                await File.WriteAllTextAsync(path, design);
                var batches = new JsonBatchStore(data);
                var batch = await batches.CreateBatchAsync(source);
                batch = await new IndexingEngine(batches).RunAsync(batch.Manifest.Id);
                var direct = await BatchFolderExport.WriteAsync(batch.Files.Single(), output, CancellationToken.None);
                Require(File.Exists(direct) && Path.GetDirectoryName(direct) == output && File.Exists(Path.ChangeExtension(direct, ".png")) && Directory.GetDirectories(output).Length == 0,
                    "Direct batch output did not write a PLT and PNG pair.");
                var realCdr = Environment.GetEnvironmentVariable("RAQI_CHECK_CDR");
                if (!string.IsNullOrEmpty(realCdr))
                {
                    var actual = new IndexedFile { FullPath = realCdr, Id = LocalPathPolicy.CreateFileId(realCdr),
                        Status = FileStatus.Completed, Sha256 = await DesignCatalogStore.HashAsync(realCdr) };
                    var actualOutput = await BatchFolderExport.WriteAsync(actual, output, CancellationToken.None);
                    Require(await DesignCatalogStore.HashAsync(actualOutput) == actual.Sha256,
                        "Real CDR copy differed from the source.");
                    Require(LoadPng(Path.ChangeExtension(actualOutput, ".png")).PixelWidth > 0,
                        "Real CDR preview could not be decoded.");
                    Console.WriteLine("Verified real CDR and PNG: " + actualOutput);
                }
                var catalog = new DesignCatalogStore(data);
                await catalog.ImportAsync(batch);
                var asset = (await catalog.ListAsync()).Single();
                asset = await catalog.SaveReviewAsync(asset.Id, "تصميم اختبار", 2, "", true, null);
                var service = new DesignLibraryService(catalog);
                var folder = await service.PlaceInCategoryAsync(asset, CancellationToken.None);
                Require(Path.GetDirectoryName(Path.GetDirectoryName(folder)) == service.ClassifiedRoot, "Automatic placement used the wrong root.");
                Require((await catalog.ListAsync()).Single().LastExportDirectory == Path.GetDirectoryName(folder), "Catalog did not retain the classification folder.");
                Require(Path.GetFileName(folder) == "DL20001.plt" && Path.GetFileName(Path.GetDirectoryName(folder)) == "DL - تصاميم ليزر", "Unexpected export folder.");
                Require(await File.ReadAllTextAsync(folder) == design, "Export changed the original format or content.");
                Require(await File.ReadAllTextAsync(path) == design, "Source changed.");
                Require(File.Exists(Path.ChangeExtension(folder, ".png")), "Missing exported preview.");
                var report = Path.Combine(output, "report.xlsx");
                await service.ExportExcelAsync(report, await catalog.ListAsync(), CancellationToken.None);
                using var workbook = ZipFile.OpenRead(report);
                using var sheet = new StreamReader(workbook.GetEntry("xl/worksheets/sheet1.xml")!.Open());
                var content = await sheet.ReadToEndAsync();
                Require(content.Contains("DL20001") && content.Contains("0001") && content.Contains("تصميم اختبار"), "Missing Excel data.");
            }),
            ("CDR embedded thumbnail and page image", async () =>
            {
                var path = Path.Combine(root, "embedded.cdr");
                using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
                {
                    foreach (var name in new[] { "previews/thumbnail.png", "previews/page1.png" })
                    {
                        using var stream = archive.CreateEntry(name).Open();
                        var image = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null,
                            new byte[] { 0, 0, 255, 255, 0, 255, 0, 255, 255, 0, 0, 255, 255, 255, 255, 255 }, 8);
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(image));
                        using var png = new MemoryStream();
                        encoder.Save(png);
                        png.Position = 0;
                        png.CopyTo(stream);
                    }
                    using var ignored = new StreamWriter(archive.CreateEntry("content/data.xml").Open());
                    ignored.Write("<data />");
                }
                var entries = await CdrPreviewReader.ListEntriesAsync(path);
                Require(entries.Count == 2, "Expected embedded thumbnail and page choices.");
                foreach (var entry in entries)
                {
                    var image = await CdrPreviewReader.LoadImageAsync(path, entry.EntryName);
                    Require(image.IsFrozen && image.PixelWidth == 2 && image.PixelHeight == 2, "Embedded image did not load safely.");
                }
            }),
            ("classification uses embedded CDR pages in numeric order", async () =>
            {
                var path = Path.Combine(root, "classification-pages.cdr");
                using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
                {
                    WriteSolidPng(archive, "previews/thumbnail.png", 12, 12, 0, 0, 0);
                    WriteSolidPng(archive, "previews/page10.png", 16, 16, 0, 0, 255);
                    WriteSolidPng(archive, "previews/page2.png", 24, 20, 0, 255, 0);
                }
                var chosen = CdrPreviewReader.SelectForClassification(await CdrPreviewReader.ListEntriesAsync(path));
                Require(chosen.Select(item => item.Page).SequenceEqual(new int?[] { 2, 10 }), "Embedded pages did not retain page identities.");
                foreach (var item in chosen)
                    Require((await CdrPreviewReader.LoadImageAsync(path, item.Entry.EntryName)).PixelWidth >= 16, "Embedded page could not be read.");
                Require(CdrPreviewReader.SelectForClassification([]).Length == 0, "Missing preview must fall back.");
            }),
            ("legacy CDR reports unsupported preview", async () =>
            {
                var path = Path.Combine(root, "legacy.cdr");
                await File.WriteAllTextAsync(path, "RIFF legacy synthetic CDR");
                await ExpectFailure(() => CdrPreviewReader.ListEntriesAsync(path));
            }),
            ("oversized CDR embedded preview is rejected", async () =>
            {
                var path = Path.Combine(root, "oversized.cdr");
                using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
                using (var stream = archive.CreateEntry("previews/thumbnail.png").Open())
                    stream.Write(new byte[11 * 1024 * 1024]);
                await ExpectFailure(() => CdrPreviewReader.LoadImageAsync(path, "previews/thumbnail.png"));
            }),
            ("HPGL absolute default with space-separated coordinates", async () =>
            {
                var path = Path.Combine(root, "square.plt");
                await File.WriteAllTextAsync(path, "IN;SP1;PU0 0;PD100 0 100 100 0 100 0 0;PU;");
                var result = await HpglPreviewParser.LoadAsync(path, CancellationToken.None);
                Require(result.Drawing.IsFrozen && result.SegmentCount >= 4, "Expected four frozen drawing segments.");
                Require(result.Bounds.Width >= 100 && result.Bounds.Width < 110 && result.Bounds.Height >= 100 && result.Bounds.Height < 110,
                    "HPGL absolute coordinates produced incorrect bounds.");
            }),
            ("HPGL relative coordinates and pre-cancelled read", async () =>
            {
                var path = Path.Combine(root, "relative.plt");
                await File.WriteAllTextAsync(path, "IN;PU0,0;PR;PD100,0,0,100,-100,0,0,-100;PU;");
                var result = await HpglPreviewParser.LoadAsync(path, CancellationToken.None);
                Require(result.SegmentCount >= 4 && result.Bounds.Width >= 100 && result.Bounds.Width < 110, "Relative HPGL shape is wrong.");
                using var cancellation = new CancellationTokenSource();
                cancellation.Cancel();
                try { await HpglPreviewParser.LoadAsync(path, cancellation.Token); }
                catch (OperationCanceledException) { return; }
                throw new InvalidOperationException("Cancelled preview was processed.");
            }),
            ("PLT PNG export preserves aspect with transparent background", async () =>
            {
                var path = Path.Combine(root, "export-rectangle.plt");
                var pngPath = Path.Combine(root, "rectangle.png");
                await File.WriteAllTextAsync(path, "IN;SP1;PU0,0;PD200,0,200,100,0,100,0,0;PU;");
                await DesignPngExporter.WriteAsync(path, pngPath, null, CancellationToken.None);
                Require(File.Exists(pngPath), "PLT PNG was not created.");
                var image = LoadPng(pngPath);
                Require(image.PixelWidth == 1600 && image.PixelHeight <= 1600 && image.PixelHeight > 0, "PNG exceeds expected bounded dimensions.");
                Require(image.PixelWidth / (double)image.PixelHeight is > 1.95 and < 2.05, "PLT PNG distorted the rectangle aspect ratio.");
                Require(PixelAt(image, 0, 0)[3] == 0, "PNG background is not transparent.");
                var pixels = new byte[checked(image.PixelWidth * image.PixelHeight * 4)];
                image.CopyPixels(pixels, image.PixelWidth * 4, 0);
                Require(Enumerable.Range(0, pixels.Length / 4).Any(index => pixels[index * 4 + 3] > 200 && pixels[index * 4 + 2] < 230),
                    "Exported PNG contains no drawing pixels.");
            }),
            ("PNG export does not overwrite an existing file", async () =>
            {
                var path = Path.Combine(root, "overwrite-source.plt");
                var pngPath = Path.Combine(root, "existing.png");
                var existing = new byte[] { 7, 8, 9, 10 };
                await File.WriteAllTextAsync(path, "IN;PU0,0;PD100,100;");
                await File.WriteAllBytesAsync(pngPath, existing);
                await ExpectFailure(() => DesignPngExporter.WriteAsync(path, pngPath, null, CancellationToken.None));
                Require((await File.ReadAllBytesAsync(pngPath)).SequenceEqual(existing), "Existing PNG was overwritten.");
            }),
            ("unsupported PLT geometry leaves no failed PNG", async () =>
            {
                var path = Path.Combine(root, "unsupported-export.plt");
                var pngPath = Path.Combine(root, "unsupported-export.png");
                await File.WriteAllTextAsync(path, "IN;SC0,1,0,1;PU0,0;PD100,0,100,100;");
                await ExpectFailure(() => DesignPngExporter.WriteAsync(path, pngPath, null, CancellationToken.None));
                Require(!File.Exists(pngPath), "Unsupported geometry left an output PNG.");
            }),
            ("CDR PNG export uses only the specified embedded page", async () =>
            {
                var path = Path.Combine(root, "export-pages.cdr");
                var pngPath = Path.Combine(root, "selected-page.png");
                using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
                {
                    WriteSolidPng(archive, "previews/thumbnail.png", 4, 2, 255, 0, 0);
                    WriteSolidPng(archive, "previews/page1.png", 2, 4, 0, 0, 255);
                }
                await DesignPngExporter.WriteAsync(path, pngPath, "previews/page1.png", CancellationToken.None);
                var image = LoadPng(pngPath);
                Require(image.PixelHeight == 1600 && image.PixelWidth == 800, "Selected CDR page aspect was not retained.");
                Require(PixelAt(image, image.PixelWidth / 2, image.PixelHeight / 2).SequenceEqual(new byte[] { 0, 0, 255, 255 }),
                    "Exporter used the document thumbnail instead of the explicitly selected page.");
                Require(PixelAt(image, 0, 0)[3] == 0, "CDR export padding is not transparent.");
                var invalidOutput = Path.Combine(root, "missing-page.png");
                await ExpectFailure(() => DesignPngExporter.WriteAsync(path, invalidOutput, "previews/missing.png", CancellationToken.None));
                Require(!File.Exists(invalidOutput), "Invalid CDR preview left a failed PNG.");
            })
        };
        var failed = 0;
        foreach (var check in checks)
        {
            try { await check.Run(); Console.WriteLine("PASS " + check.Name); }
            catch (Exception ex) { failed++; Console.WriteLine("FAIL " + check.Name + ": " + ex); }
        }
        Console.WriteLine($"{checks.Length - failed}/{checks.Length} preview checks passed. Synthetic fixtures: {root}");
        return failed == 0 ? 0 : 1;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static BitmapSource LoadPng(string path)
    {
        using var stream = File.OpenRead(path);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        var image = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        image.Freeze();
        return image;
    }

    private static byte[] PixelAt(BitmapSource image, int x, int y)
    {
        var pixel = new byte[4];
        image.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return pixel;
    }

    private static void WriteSolidPng(ZipArchive archive, string name, int width, int height, byte blue, byte green, byte red)
    {
        var pixels = new byte[width * height * 4];
        for (var offset = 0; offset < pixels.Length; offset += 4)
        {
            pixels[offset] = blue; pixels[offset + 1] = green; pixels[offset + 2] = red; pixels[offset + 3] = 255;
        }
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var bytes = new MemoryStream();
        encoder.Save(bytes);
        bytes.Position = 0;
        using var stream = archive.CreateEntry(name).Open();
        bytes.CopyTo(stream);
    }

    private static async Task ExpectFailure(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or FileFormatException or IOException) { return; }
        throw new InvalidOperationException("Unsafe or unsupported preview was accepted.");
    }
}





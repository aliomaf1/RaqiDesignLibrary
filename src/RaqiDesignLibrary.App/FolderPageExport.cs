using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.App;

internal static class FolderPageExport
{
    internal sealed record Result(string Directory, int PagesAndFiles, int Placeholders, int Errors, int WebpCount);
    private static readonly string[] Headers = ["الرقم", "الملف الأصلي", "الصفحة", "الملف الناتج", "المعاينة", "التصنيف", "الحالة", "ملاحظات", "WebP بالقالب"];

    private static readonly HashSet<string> SystemFiles = new(StringComparer.OrdinalIgnoreCase)
        { "Thumbs.db", "ehthumbs.db", "ehthumbs_vista.db", "desktop.ini", ".DS_Store" };

    internal static async Task<Result> RunAsync(string source, string destinationParent, IProgress<string>? progress, CancellationToken token, BitmapSource? customTemplate = null)
    {
        source = LocalPathPolicy.EnsureLocalDirectory(source);
        destinationParent = LocalPathPolicy.EnsureLocalDirectory(destinationParent);
        var name = Path.GetFileName(source);
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("اختر مجلدًا مسمى داخل القرص.");
        if (LocalPathPolicy.IsWithin(destinationParent, source) || destinationParent.Equals(source, StringComparison.OrdinalIgnoreCase))
            throw new IOException("اختر مكان إنشاء النسخة خارج المجلد المصدر.");
        var root = Path.Combine(destinationParent, name);
        LocalPathPolicy.EnsureNoReparseAncestors(root);
        if (Directory.Exists(root) || File.Exists(root)) throw new IOException("توجد نسخة بهذا الاسم. اختر مكانًا مختلفًا لحماية النتائج وتصنيفات Excel السابقة.");
        Directory.CreateDirectory(root);
        var scratch = Directory.CreateTempSubdirectory("raqi-pages-").FullName;
        int count = 0, placeholders = 0, errors = 0, webpCount = 0;
        BitmapSource? template = customTemplate;
        string? templateError = null;
        try
        {
            try { if (template is null) await OnStaAsync(() => template = BrandedWebpPreview.LoadTemplate(), token); }
            catch (Exception error) when (error is not OperationCanceledException) { templateError = error.Message; }
            await VisitAsync(source, root);
        }
        finally { DeleteScratch(scratch, scratch); }
        return new(root, count, placeholders, errors, webpCount);

        async Task VisitAsync(string directory, string output)
        {
            token.ThrowIfCancellationRequested();
            LocalPathPolicy.EnsureLocalDirectory(directory);
            LocalPathPolicy.EnsureLocalDirectory(output, false);
            Directory.CreateDirectory(output);
            var rows = new List<string[]> { Headers };
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(directory)
                .Where(path => !SystemFiles.Contains(Path.GetFileName(path)) || Directory.Exists(path)).Order(StringComparer.OrdinalIgnoreCase).ToArray(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Row(rows, Path.GetFileName(directory), null, "", "", "تعذر قراءة المجلد", error.Message);
                errors++;
                entries = [];
            }
            var conflicts = entries.Where(File.Exists).GroupBy(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var path in entries)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    LocalPathPolicy.EnsureNoReparseAncestors(path);
                    if (Directory.Exists(path)) Directory.CreateDirectory(Path.Combine(output, Path.GetFileName(path)));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { Row(rows, Path.GetFileName(path), null, "", "", "تعذر الوصول", error.Message); errors++; }
            }
            foreach (var path in entries)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (LocalPathPolicy.IsReparsePoint(path)) continue; // Already reported above.
                    if (Directory.Exists(path) || rows.Any(row => row[1] == Path.GetFileName(path) && row[6] == "تعذر الوصول")) continue;
                    progress?.Report(Path.GetRelativePath(source, path));
                    var extension = Path.GetExtension(path);
                    var stem = Path.GetFileNameWithoutExtension(path);
                    if (conflicts.Contains(stem)) stem += "-" + (extension.Length == 0 ? "file" : extension[1..].ToLowerInvariant());
                    await ExportFileAsync(path, extension, stem, output, rows);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                { Row(rows, Path.GetFileName(path), null, "", "", "تعذر الإخراج", error.Message); errors++; }
            }
            var report = Path.Combine(output, "فهرس الملفات.xlsx");
            if (File.Exists(report) || Directory.Exists(report))
                report = Path.Combine(output, "فهرس راقي " + Guid.NewGuid().ToString("N")[..8] + ".xlsx");
            DesignLibraryService.WriteRows(report, rows, token);
            foreach (var path in entries.Where(Directory.Exists))
            {
                if (rows.Any(row => row[1] == Path.GetFileName(path) && row[6] == "تعذر الوصول")) continue;
                await VisitAsync(path, Path.Combine(output, Path.GetFileName(path)));
            }
        }

        async Task ExportFileAsync(string path, string extension, string stem, string output, List<string[]> rows)
        {
            var work = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            var original = Path.GetFileName(path);
            try
            {
                if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    var pages = await PrimaryDesignFormats.SplitPdfAsync(path, work, token);
                    for (var i = 0; i < pages.Length; i++) await PublishAsync(pages[i], stem + "-" + (i + 1), i + 1, null);
                }
                else if (extension.Equals(".cdr", StringComparison.OrdinalIgnoreCase))
                {
                    var worker = new CorelWorkerClient(work);
                    var asset = new DesignAsset { SourcePath = path, SourceSha256 = await DesignCatalogStore.HashAsync(path, token) };
                    var inspected = await worker.InspectAsync(asset, "CorelDRAW.Application.27", token);
                    if (!inspected.Success || inspected.Pages.Count == 0) throw new IOException(inspected.Error ?? "تعذر تحديد صفحات CDR.");
                    var pageFailed = false;
                    foreach (var page in inspected.Pages.OrderBy(item => item.Number))
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            var result = await worker.ExtractAsync(asset, page.Number, [], "CorelDRAW.Application.27", token);
                            if (!result.Success || result.OutputCdrPath is null) throw new IOException(result.Error ?? "تعذر استخراج صفحة CDR.");
                            await PublishAsync(result.OutputCdrPath, stem + "-" + page.Number, page.Number, result.OutputPngPath,
                                note: result.OutputPngPath is null ? result.Warning : null, versionNote: result.VersionNote);
                        }
                        catch (Exception error) when (error is not OperationCanceledException)
                        {
                            pageFailed = true;
                            await PlaceholderOnlyAsync(stem + "-" + page.Number, page.Number, error.Message);
                        }
                    }
                    if (pageFailed) await PublishAsync(path, stem, null, null, "احتُفظ بالمصدر الكامل بسبب تعذر استخراج بعض الصفحات.");
                }
                else await PublishAsync(path, stem, null, null);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // Preserve the original document if its pages could not be read.
                await PublishAsync(path, stem, null, null, "لم تُستخرج الصفحات: " + error.Message);
            }
            finally { DeleteScratch(work, scratch); }

            async Task PublishAsync(string design, string outputStem, int? page, string? readyPreview, string? note = null, string? versionNote = null)
            {
                var ext = Path.GetExtension(design);
                outputStem = AvailableStem(output, outputStem, ext);
                var stage = Path.Combine(work, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stage);
                var file = Path.Combine(stage, outputStem + ext);
                var png = Path.Combine(stage, outputStem + (ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ? "-معاينة" : "") + ".png");
                File.Copy(design, file);
                token.ThrowIfCancellationRequested();
                var preview = png;
                var status = note is null ? "مكتمل" : "نسخة المصدر";
                try
                {
                    if (readyPreview is not null && File.Exists(readyPreview)) File.Copy(readyPreview, png);
                    else if (ext.Equals(".cdr", StringComparison.OrdinalIgnoreCase))
                    {
                        var entries = await CdrPreviewReader.ListEntriesAsync(file, token);
                        await DesignPngExporter.WriteAsync(file, png, entries.FirstOrDefault()?.EntryName, token);
                        status = "معاينة مضمّنة للمصدر";
                    }
                    else if (DesignPngExporter.SupportsPreview(ext))
                        await DesignPngExporter.WriteAsync(file, png, null, token);
                    else throw new NotSupportedException("محرك PNG لا يدعم هذه الصيغة مباشرة.");
                }
                catch (Exception failure) when (failure is not OperationCanceledException)
                {
                    note = string.Join(" · ", new[] { note, failure.Message }.Where(value => !string.IsNullOrEmpty(value)));
                    var jpg = Path.ChangeExtension(png, ".jpg");
                    try
                    {
                        await OnStaAsync(() => WriteJpeg(file, jpg), token);
                        preview = jpg;
                        status = "معاينة JPG";
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        if (File.Exists(jpg)) File.Delete(jpg);
                        if (File.Exists(png)) File.Delete(png);
                        await OnStaAsync(() => WritePlaceholder(png, original, page), token);
                        status = "بطاقة تعذر المعاينة";
                    }
                }
                token.ThrowIfCancellationRequested();
                BatchFolderExport.PublishFiles(file, preview, output);
                var webpName = "";
                if (status != "بطاقة تعذر المعاينة")
                {
                    try
                    {
                        if (template is null) throw new IOException(templateError);
                        var webp = Path.Combine(stage, WebpName(outputStem, ext));
                        await OnStaAsync(() => BrandedWebpPreview.Write(template, Path.Combine(output, Path.GetFileName(preview)), webp,
                            removeWhiteBackground: ext.Equals(".cdr", StringComparison.OrdinalIgnoreCase)
                                || ext.Equals(".png", StringComparison.OrdinalIgnoreCase)), token);
                        token.ThrowIfCancellationRequested();
                        var target = Path.Combine(output, Path.GetFileName(webp));
                        LocalPathPolicy.EnsureNoReparseAncestors(target);
                        File.Move(webp, target);
                        webpName = Path.GetFileName(target);
                        webpCount++;
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        note = string.IsNullOrEmpty(note) ? "WebP: " + error.Message : note + " · WebP: " + error.Message;
                    }
                }
                count++;
                if (status == "بطاقة تعذر المعاينة") placeholders++;
                if (note is not null) errors++;
                Row(rows, original, page, Path.GetFileName(file), Path.GetFileName(preview), status, string.Join(" · ", new[] { note, versionNote }.Where(value => !string.IsNullOrEmpty(value))), webpName);
            }

            async Task PlaceholderOnlyAsync(string outputStem, int? page, string message)
            {
                var name = AvailableStem(output, outputStem, "") + ".png";
                var temporary = Path.Combine(work, name);
                await OnStaAsync(() => WritePlaceholder(temporary, original, page), token);
                File.Move(temporary, Path.Combine(output, name));
                placeholders++; errors++;
                Row(rows, original, page, "", name, "تعذر استخراج الصفحة", message);
            }
        }
    }

    private static void Row(List<string[]> rows, string source, int? page, string design, string image, string status, string note, string webp = "") =>
        rows.Add([rows.Count.ToString(CultureInfo.InvariantCulture), source, page?.ToString(CultureInfo.InvariantCulture) ?? "",
            design, image, "", status, note, webp]);

    private static string WebpName(string stem, string extension) =>
        stem + (extension.Equals(".webp", StringComparison.OrdinalIgnoreCase) ? "-قالب" : "") + ".webp";

    private static string AvailableStem(string directory, string stem, string extension)
    {
        for (var n = 1; ; n++)
        {
            var candidate = n == 1 ? stem : stem + "-نسخة-" + n;
            var preview = extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ? candidate + "-معاينة" : candidate;
            if (new[] { candidate + extension, preview + ".png", preview + ".jpg", WebpName(candidate, extension) }.All(name =>
                !File.Exists(Path.Combine(directory, name)) && !Directory.Exists(Path.Combine(directory, name)))) return candidate;
        }
    }

    private static Task OnStaAsync(Action action, CancellationToken token)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { token.ThrowIfCancellationRequested(); action(); completion.SetResult(); }
            catch (OperationCanceledException) { completion.SetCanceled(token); }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static void WriteJpeg(string file, string output)
    {
        // Signature-based allowlist for Windows image codecs.
        using var stream = File.OpenRead(file);
        var header = new byte[12];
        var length = stream.Read(header);
        var bytes = header.AsSpan(0, length);
        if (!(bytes.StartsWith("GIF8"u8) || bytes.StartsWith("BM"u8) ||
              bytes.StartsWith(new byte[] { 0xff, 0xd8 }) || bytes.StartsWith("II*\0"u8) || bytes.StartsWith("MM\0*"u8)
              || (length == 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].SequenceEqual("WEBP"u8))))
            throw new NotSupportedException();
        stream.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = 1600;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var target = File.Create(output);
        encoder.Save(target);
    }

    private static void WritePlaceholder(string path, string name, int? page)
    {
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, 900, 500));
            var text = new FormattedText("المعاينة غير متاحة\n" + name + (page is int number ? "\nالصفحة " + number : ""),
                CultureInfo.GetCultureInfo("ar-SA"), FlowDirection.RightToLeft, new Typeface("Segoe UI"), 30, Brushes.Black, 1)
            { MaxTextWidth = 780, MaxTextHeight = 360, Trimming = TextTrimming.CharacterEllipsis };
            drawing.DrawText(text, new Point(60, 110));
        }
        var bitmap = new RenderTargetBitmap(900, 500, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void DeleteScratch(string path, string root)
    {
        if (!Directory.Exists(path) || (!path.Equals(root, StringComparison.OrdinalIgnoreCase)
            && !LocalPathPolicy.IsWithin(path, root))) return;
        try
        {
            LocalPathPolicy.EnsureNoReparseAncestors(path);
            foreach (var child in Directory.EnumerateDirectories(path)) DeleteScratch(child, root);
            foreach (var file in Directory.EnumerateFiles(path))
            {
                LocalPathPolicy.EnsureNoReparseAncestors(file);
                File.Delete(file);
            }
            Directory.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}

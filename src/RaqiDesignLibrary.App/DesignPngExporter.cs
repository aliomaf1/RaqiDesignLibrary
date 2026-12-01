using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.App;

/// <summary>
/// Exports the supported visual preview. The caller must confirm that a selected CDR
/// preview represents the intended standalone design; this class cannot infer design
/// boundaries or turn a document thumbnail into separated artwork. HPGL uses the
/// preview renderer's readable stroke widths and palette, rather than production settings.
/// </summary>
internal static class DesignPngExporter
{
    internal static bool SupportsPreview(string extension) => PrimaryDesignFormats.UsesRenderer(extension) ||
        extension.ToLowerInvariant() is ".cdr" or ".plt" or ".hpgl" or ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".tif" or ".tiff";
    private const int MaximumSide = 1600;
    private const long MaximumPngBytes = 16 * 1024 * 1024;

    public static async Task WriteAsync(string sourcePath, string pngPath,
        string? cdrPreviewEntryName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = ValidateSourcePath(sourcePath);
        var destination = ValidateDestinationPath(pngPath);
        if (File.Exists(destination)) throw new IOException("ملف PNG موجود بالفعل. اختر اسمًا جديدًا قبل التصدير.");

        ImageSource visual;
        var extension = Path.GetExtension(source);
        var isPlotterFile = extension.Equals(".plt", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".hpgl", StringComparison.OrdinalIgnoreCase);
        if (PrimaryDesignFormats.UsesRenderer(extension))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var rendered = destination + "." + Guid.NewGuid().ToString("N") + ".png";
            try
            {
                await PrimaryDesignFormats.RenderAsync(source, rendered, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(rendered, destination);
                return;
            }
            finally { if (File.Exists(rendered)) File.Delete(rendered); }
        }
        if (extension.Equals(".cdr", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(cdrPreviewEntryName))
                throw new ArgumentException("اختر صورة CDR المضمنة المراد تصديرها بعد مراجعة محتواها.", nameof(cdrPreviewEntryName));
            visual = await CdrPreviewReader.LoadImageAsync(source, cdrPreviewEntryName, cancellationToken);
        }
        else if (isPlotterFile)
        {
            var preview = await HpglPreviewParser.LoadAsync(source, cancellationToken, boldStrokes: true);
            // The preview window can show partial geometry with a warning. Export must
            // not silently turn omitted/transformed/limited geometry into a final image.
            if (preview.SegmentCount == 0 || !string.IsNullOrWhiteSpace(preview.Warning))
                throw new NotSupportedException("لم يُصدّر PNG لأن رسم PLT غير مكتمل أو يتضمن أوامر غير مدعومة. " + preview.Warning);
            var group = new DrawingGroup { Transform = new ScaleTransform(1, -1) };
            group.Children.Add(preview.Drawing);
            group.Freeze();
            var drawingImage = new DrawingImage(group);
            drawingImage.Freeze();
            visual = drawingImage;
        }
        else if (SupportsPreview(extension))
        {
            if (new FileInfo(source).Length > 32 * 1024 * 1024)
                throw new NotSupportedException("ملف الصورة يتجاوز حجم المعاينة المدعوم.");
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(source);
            bitmap.DecodePixelWidth = MaximumSide;
            bitmap.EndInit();
            bitmap.Freeze();
            visual = bitmap;
        }
        else throw new NotSupportedException("معاينة PNG غير متاحة لهذه الصيغة.");

        cancellationToken.ThrowIfCancellationRequested();
        if (!visual.IsFrozen || !double.IsFinite(visual.Width) || !double.IsFinite(visual.Height)
            || visual.Width <= 0 || visual.Height <= 0)
            throw new InvalidDataException("لا توجد مساحة رسم صالحة لتصدير PNG.");

        var pngBytes = await RenderOnStaAsync(visual, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(destination)!;
        LocalPathPolicy.EnsureLocalDirectory(directory, false);
        Directory.CreateDirectory(directory);
        LocalPathPolicy.EnsureNoReparseAncestors(destination);
        var temporaryPath = Path.Combine(directory, ".raqi-png-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            LocalPathPolicy.EnsureNoReparseAncestors(temporaryPath);
            await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await output.WriteAsync(pngBytes, cancellationToken);
                await output.FlushAsync(cancellationToken);
                output.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            LocalPathPolicy.EnsureNoReparseAncestors(destination);
            File.Move(temporaryPath, destination, overwrite: false);
        }
        finally
        {
            // Only this operation's generated temporary file is eligible for cleanup.
            LocalPathPolicy.EnsureNoReparseAncestors(temporaryPath);
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private static string ValidateSourcePath(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("اختر مسار مصدر محليًا كاملًا.", nameof(path));
        var fullPath = Path.GetFullPath(path);
        LocalPathPolicy.EnsureLocalDirectory(Path.GetDirectoryName(fullPath)!);
        LocalPathPolicy.EnsureNoReparseAncestors(fullPath);
        return fullPath;
    }

    private static string ValidateDestinationPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("اختر مسار ملف PNG محليًا كاملًا.", nameof(path));
        var fullPath = Path.GetFullPath(path);
        LocalPathPolicy.EnsureLocalDirectory(Path.GetDirectoryName(fullPath)!, false);
        LocalPathPolicy.EnsureNoReparseAncestors(fullPath);
        if (Directory.Exists(fullPath)) throw new IOException("مسار إخراج PNG يشير إلى مجلد.");
        return fullPath;
    }

    private static Task<byte[]> RenderOnStaAsync(ImageSource source, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var longest = Math.Max(source.Width, source.Height);
                var width = Math.Max(1, (int)Math.Round(MaximumSide * source.Width / longest));
                var height = Math.Max(1, (int)Math.Round(MaximumSide * source.Height / longest));
                var padding = Math.Min(24, Math.Min(width, height) / 12.0);
                var fitScale = Math.Min((width - 2 * padding) / source.Width, (height - 2 * padding) / source.Height);
                var fittedWidth = source.Width * fitScale;
                var fittedHeight = source.Height * fitScale;
                var target = new Rect((width - fittedWidth) / 2, (height - fittedHeight) / 2, fittedWidth, fittedHeight);
                var drawing = new DrawingVisual();
                using (var context = drawing.RenderOpen())
                {
                    context.DrawImage(source, target);
                }
                cancellationToken.ThrowIfCancellationRequested();
                var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(drawing);
                bitmap.Freeze();
                cancellationToken.ThrowIfCancellationRequested();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = new BoundedPngStream(MaximumPngBytes, cancellationToken);
                encoder.Save(output);
                cancellationToken.ThrowIfCancellationRequested();
                completion.TrySetResult(output.ToArray());
            }
            catch (OperationCanceledException) { completion.TrySetCanceled(cancellationToken); }
            catch (Exception error) { completion.TrySetException(error); }
        }) { IsBackground = true, Name = "Raqi PNG renderer" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private sealed class BoundedPngStream(long maximumBytes, CancellationToken cancellationToken) : MemoryStream
    {
        private void EnsureWrite(int count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (count > maximumBytes - Position) throw new IOException("حجم PNG يتجاوز حد التصدير المسموح.");
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            EnsureWrite(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            EnsureWrite(buffer.Length);
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            EnsureWrite(1);
            base.WriteByte(value);
        }

        public override void SetLength(long value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (value > maximumBytes) throw new IOException("حجم PNG يتجاوز حد التصدير المسموح.");
            base.SetLength(value);
        }
    }
}


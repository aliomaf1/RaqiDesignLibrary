using System.Diagnostics;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.App;

internal static class PrimaryDesignFormats
{
    public static bool Includes(string extension) => extension.ToLowerInvariant() is ".cdr" or ".plt" or ".svg" or ".dxf" or ".pdf";
    public static bool UsesRenderer(string extension) => extension.ToLowerInvariant() is ".svg" or ".dxf" or ".pdf";

    public static async Task RenderAsync(string source, string png, CancellationToken token)
    {
        ValidateInput(source);
        var extension = Path.GetExtension(source).ToLowerInvariant();
        var scratch = Directory.CreateTempSubdirectory("raqi-render-").FullName;
        var input = Path.Combine(scratch, "input" + extension);
        var preview = Path.Combine(scratch, "preview.png");
        var intermediate = Path.Combine(scratch, "converted.svg");
        try
        {
            File.Copy(source, input);
            await RenderCoreAsync(input, preview, intermediate, extension, token);
            token.ThrowIfCancellationRequested();
            if (!File.Exists(preview) || new FileInfo(preview).Length == 0) throw new IOException("لم ينتج محرك الرسم صورة PNG.");
            File.Copy(preview, png);
        }
        finally
        {
            foreach (var path in new[] { input, preview, intermediate }) if (File.Exists(path)) File.Delete(path);
            try { Directory.Delete(scratch); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { AppLog.Warn("تعذر تنظيف مجلد المعاينة المؤقت.", error); }
        }
    }

    private static async Task RenderCoreAsync(string source, string png, string intermediate, string extension, CancellationToken token)
    {
        if (extension == ".pdf")
        {
            await RunAsync(Ghostscript(), ["-dSAFER", "-dBATCH", "-dNOPAUSE", "-dPDFSTOPONERROR", "-dFirstPage=1",
                "-dLastPage=1", "-sDEVICE=pngalpha", "-dUseCropBox", "-r110", "-sOutputFile=" + png, "-f", source], token);
        }
        else
        {
            if (extension == ".svg") WriteValidatedSvg(source, intermediate);
            var install = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Inkscape");
            var inkscape = Path.Combine(install, "bin", "inkscape.com");
            string? converted = null;
            try
            {
                if (extension == ".dxf")
                {
                    converted = intermediate;
                    await RunAsync(Path.Combine(install, "bin", "python.exe"),
                        [Path.Combine(install, "share", "inkscape", "extensions", "dxf_input.py"),
                        "--output", converted, "--scalemethod=file", source], token);
                    WriteValidatedSvg(converted, converted);
                }
                await RunAsync(inkscape, [intermediate, "--export-type=png", "--export-area-drawing", "--export-width=1600",
                    "--export-background-opacity=0", "--export-filename=" + png], token);
            }
            finally { if (converted is not null && File.Exists(converted)) File.Delete(converted); }
        }
        if (!File.Exists(png) || new FileInfo(png).Length == 0) throw new IOException("لم ينتج محرك الرسم صورة PNG.");
    }

    public static async Task<string[]> SplitPdfAsync(string source, string directory, CancellationToken token)
    {
        ValidateInput(source);
        LocalPathPolicy.EnsureLocalDirectory(directory, false);
        Directory.CreateDirectory(directory);
        await RunAsync(Ghostscript(), ["-dSAFER", "-dBATCH", "-dNOPAUSE", "-dPDFSTOPONERROR", "-sDEVICE=pdfwrite",
            "-sOutputFile=" + Path.Combine(directory, "page-%04d.pdf"), "-f", source], token);
        var pages = Directory.GetFiles(directory, "page-*.pdf").Order(StringComparer.Ordinal).ToArray();
        if (pages.Length == 0) throw new IOException("تعذر استخراج صفحات PDF.");
        return pages;
    }

    private static void ValidateInput(string source)
    {
        LocalPathPolicy.EnsureNoReparseAncestors(source);
        if (new FileInfo(source).Length > 128 * 1024 * 1024)
            throw new IOException("حجم الملف يتجاوز 128 ميغابايت في مسار المعاينة.");
    }

    private static void WriteValidatedSvg(string source, string output)
    {
        XDocument svg;
        using (var reader = XmlReader.Create(source, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            MaxCharactersInDocument = 32 * 1024 * 1024
        }))
            svg = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        svg.DescendantNodes().OfType<XProcessingInstruction>().Remove();
        if (svg.Root?.Name.LocalName != "svg") throw new IOException("ملف SVG غير صالح.");
        foreach (var element in svg.Root.DescendantsAndSelf())
        {
            var style = element.Name.LocalName == "style" ? element.Value : "";
            if (element.Name.LocalName is "script" or "foreignObject" || HasExternalCss(style) ||
                element.Attributes().Any(attribute =>
                    attribute.Name.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase) ||
                    (attribute.Name.LocalName is "href" or "src" && !attribute.Value.StartsWith('#')
                        && !attribute.Value.StartsWith("data:image/png;base64,", StringComparison.OrdinalIgnoreCase)
                        && !attribute.Value.StartsWith("data:image/jpeg;base64,", StringComparison.OrdinalIgnoreCase)) ||
                    HasExternalCss(attribute.Value)))
                throw new IOException("يتضمن SVG رابطًا أو محتوى خارجيًا. احفظ الموارد داخل الملف قبل المعاينة.");
        }
        svg.Save(output, SaveOptions.DisableFormatting);
    }

    private static bool HasExternalCss(string value) =>
        value.Contains("@import", StringComparison.OrdinalIgnoreCase) ||
        System.Text.RegularExpressions.Regex.Matches(value, @"url\s*\(([^)]*)\)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            .Any(match => !match.Groups[1].Value.Trim().Trim('\'', '"').StartsWith('#'));

    private const long ConverterJobMemoryBytes = 4L * 1024 * 1024 * 1024;
    private static int ghostscriptWarned;

    private static string Ghostscript()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "gs");
        if (!Directory.Exists(root)) throw new IOException("يلزم Ghostscript لقراءة PDF.");
        // Pick the newest by numeric version (text order would prefer gs9.x over gs10.x).
        var install = GhostscriptLocator.FindNewest(root) ?? throw new IOException("لم يُعثر على Ghostscript x64.");
        if (GhostscriptLocator.IsBelowRecommended(install.Version))
        {
            var message = $"نسخة Ghostscript المثبتة ({install.Version?.ToString() ?? "غير معروفة"}) أقدم من النسخة الموصى بها " +
                $"{GhostscriptLocator.RecommendedMinimum}. حدّثها من ghostscript.com قبل فتح ملفات PDF من مصادر غير موثوقة.";
            // Warn-only by default so existing workflows keep working. Set RAQI_ENFORCE_GS_MIN=1 to block old versions.
            if (Interlocked.Exchange(ref ghostscriptWarned, 1) == 0) AppLog.Warn(message);
            if (Environment.GetEnvironmentVariable("RAQI_ENFORCE_GS_MIN") == "1") throw new IOException(message);
        }
        return install.Executable;
    }

    private static async Task RunAsync(string exe, IEnumerable<string> args, CancellationToken cancellationToken)
    {
        if (!File.Exists(exe)) throw new FileNotFoundException("محرك المعاينة غير موجود.", exe);
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("تعذر تشغيل محرك المعاينة.");
        // Cap memory for the whole converter tree and end it with the job. Fail-open: null means run as before.
        using var job = ProcessJob.TryCreate(ConverterJobMemoryBytes);
        job?.Assign(process);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            cancellationToken.ThrowIfCancellationRequested();
            AppLog.Warn($"انتهت مهلة محرك المعاينة: {Path.GetFileName(exe)}.");
            throw new IOException("انتهت مهلة محرك المعاينة.");
        }
        var diagnostic = (await errors + "\n" + await output).Trim();
        if (process.ExitCode != 0 || diagnostic.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
            || diagnostic.Contains("not supported", StringComparison.OrdinalIgnoreCase)
            || diagnostic.Contains("substitut", StringComparison.OrdinalIgnoreCase))
        {
            AppLog.Warn($"فشل محرك المعاينة {Path.GetFileName(exe)} (رمز الخروج {process.ExitCode}): {diagnostic[..Math.Min(diagnostic.Length, 500)]}");
            throw new IOException("راجع توافق الرسم والخطوط: " + diagnostic[..Math.Min(diagnostic.Length, 500)]);
        }
    }
}

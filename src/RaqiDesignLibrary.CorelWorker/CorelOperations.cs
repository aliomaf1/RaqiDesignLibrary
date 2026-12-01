using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.CorelWorker;

internal sealed class CorelOperations(OwnedCorelSession session)
{
    private const int CurrentPage = 1;
    private const int Selection = 2;
    private const int CdrFilter = 1795;
    private const int PngFilter = 802;
    private const int RgbImage = 4;
    private const int NormalAntiAliasing = 1;
    private const int MaximumPages = 1000;
    private const int MaximumShapes = 100_000;

    public void Execute(CorelJobRequest request, CorelJobResult result)
    {
        dynamic document = session.OpenDocument(request.SourcePath);
        if (request.Action.Equals("Inspect", StringComparison.OrdinalIgnoreCase))
            Inspect(document, request.WorkDirectory, result);
        else
            Extract(document, request, result);
    }

    private void Inspect(dynamic document, string work, CorelJobResult result)
    {
        var pageCount = Number(document.Pages.Count);
        if (pageCount is < 1 or > MaximumPages)
            throw new InvalidDataException("عدد صفحات CDR خارج حدود الفحص الآمن (1–1000).");
        var warnings = new List<string>();
        var totalShapes = 0;
        for (var number = 1; number <= pageCount; number++)
        {
            dynamic page = document.Pages[number];
            page.Activate();
            var info = new CorelPageInfo
            {
                Number = number,
                Name = Convert.ToString(page.Name, CultureInfo.InvariantCulture) ?? "",
                Width = Finite(page.SizeWidth),
                Height = Finite(page.SizeHeight)
            };
            var count = Number(page.Shapes.Count);
            totalShapes += count;
            if (count < 0 || totalShapes > MaximumShapes)
                throw new InvalidDataException("عدد عناصر CDR يتجاوز حد الفحص الآمن (100,000).");
            for (var index = 1; index <= count; index++)
            {
                dynamic shape = page.Shapes[index];
                if (Number(shape.Type) == 9) continue; // A guideline is not a design candidate.
                info.Shapes.Add(ReadShape(shape));
            }
            var png = Path.Combine(work, $"page-{number:D4}.png");
            try
            {
                ExportPng(document, png, CurrentPage, info.Width, info.Height);
                info.PreviewPath = png;
            }
            catch (Exception error)
            {
                warnings.Add($"تعذرت معاينة الصفحة {number}: {Program.Describe(error)}");
            }
            result.Pages.Add(info);
        }
        if (warnings.Count > 0) result.Warning = string.Join(" ", warnings.Take(5));
    }

    private void Extract(dynamic document, CorelJobRequest request, CorelJobResult result)
    {
        if (request.PageNumber > Number(document.Pages.Count))
            throw new ArgumentException("رقم الصفحة خارج المستند الحالي.");
        dynamic page = document.Pages[request.PageNumber];
        page.Activate();
        var wanted = request.ShapeIds.ToHashSet();
        var selected = new List<CorelShapeInfo>();
        dynamic range = session.Application.CreateShapeRange();
        var shapeCount = Number(page.Shapes.Count);
        if (shapeCount > MaximumShapes) throw new InvalidDataException("عدد عناصر الصفحة يتجاوز حد المعالجة الآمن.");
        for (var index = 1; index <= shapeCount; index++)
        {
            dynamic shape = page.Shapes[index];
            if (Number(shape.Type) == 9) continue;
            var id = Number(shape.StaticID);
            if (wanted.Count == 0 || wanted.Contains(id))
            {
                range.Add(shape);
                selected.Add(ReadShape(shape));
            }
        }
        if (wanted.Count > 0 && !wanted.SetEquals(selected.Select(shape => shape.Id)))
            throw new InvalidDataException("تغيرت عناصر المصدر أو لا تنتمي جميع العناصر المطلوبة إلى الصفحة؛ أعد فحص الملف.");
        if (selected.Count == 0) throw new InvalidDataException("لا تحتوي الصفحة أو المجموعة المطلوبة عناصر قابلة للاستخراج.");
        var sourceVersion = Number(document.SourceFileVersion);
        var version = sourceVersion is >= 1 and <= 27 or 105 ? sourceVersion : 0;

        // SaveAs rejects CurrentPage for CDR. Isolate the page on the private
        // working copy before saving it as a new document.
        if (wanted.Count == 0)
        {
            for (var number = Number(document.Pages.Count); number >= 1; number--)
                if (number != request.PageNumber) document.Pages[number].Delete();
        }
        else range.CreateSelection();
        dynamic options = session.Application.CreateStructSaveAsOptions();
        options.Filter = CdrFilter;
        options.Range = wanted.Count == 0 ? 0 : Selection;
        options.Version = version;
        options.Overwrite = false;
        options.EmbedVBAProject = false;
        options.EmbedICCProfile = true;
        options.KeepAppearance = false;
        try
        {
            document.SaveAs(request.OutputCdrPath, options);
        }
        catch (System.Runtime.InteropServices.COMException) when (version != 0 && !File.Exists(request.OutputCdrPath))
        {
            version = 0;
            options.Version = version;
            document.SaveAs(request.OutputCdrPath, options);
        }
        RequireNonemptyFile(request.OutputCdrPath);
        session.CloseDocument((object)document);

        // Reopen the saved CDR and verify its independent structure before
        // allowing it into the catalog. PNG comes from this actual result.
        dynamic reopened = session.OpenDocument(request.OutputCdrPath);
        var outputVersion = Number(reopened.SourceFileVersion);
        if (Number(reopened.Pages.Count) != 1 || (version != 0 && outputVersion != version))
            throw new InvalidDataException("لم يجتز CDR الناتج فحص الصفحة المستقلة أو مطابقة إصدار المصدر.");
        dynamic outputPage = reopened.Pages[1];
        outputPage.Activate();
        var outputShapes = new List<CorelShapeInfo>();
        var outputCount = Number(outputPage.Shapes.Count);
        if (outputCount > MaximumShapes) throw new InvalidDataException("عدد عناصر الناتج غير متوقع.");
        for (var index = 1; index <= outputCount; index++)
        {
            dynamic shape = outputPage.Shapes[index];
            if (Number(shape.Type) != 9) outputShapes.Add(ReadShape(shape));
        }
        if (!SameStructure(selected, outputShapes))
            throw new InvalidDataException("اختلفت عناصر CDR الناتج عن العناصر المطلوبة؛ لم يُعتمد الناتج. راجع تجميعات الصفحة أو توافق الإصدار.");
        dynamic outputRange = outputPage.Shapes.All();
        outputRange.CreateSelection();
        var left = outputShapes.Min(shape => shape.Left);
        var bottom = outputShapes.Min(shape => shape.Bottom);
        var width = outputShapes.Max(shape => shape.Left + shape.Width) - left;
        var height = outputShapes.Max(shape => shape.Bottom + shape.Height) - bottom;
        try
        {
            ExportPng(reopened, request.OutputPngPath, Selection, width, height);
            result.OutputPngPath = request.OutputPngPath;
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or IOException or ArgumentException)
        {
            result.Warning = "تعذر إنشاء PNG مباشرة في CorelDRAW: " + Program.Describe(error);
        }
        result.VersionNote = $"رمز إصدار CDR من CorelDRAW: المصدر {sourceVersion}، الناتج {outputVersion}."
            + (version == 0 ? " حُفظت نسخة الصفحة بصيغة CorelDRAW المثبّت." : "");
        result.OutputCdrPath = request.OutputCdrPath;
        result.Warning ??= "استخراج أصلي دون تتبع أو تحويل إلى صورة. راجع النصوص والتأثيرات والروابط الخارجية بصريًا قبل اعتماد التصميم.";
    }

    private static CorelShapeInfo ReadShape(dynamic shape)
    {
        var type = Number(shape.Type);
        return new CorelShapeInfo
        {
            Id = Number(shape.StaticID),
            Name = Convert.ToString(shape.Name, CultureInfo.InvariantCulture) ?? "",
            Type = type switch
            {
                1 => "Rectangle", 2 => "Ellipse", 3 => "Curve", 4 => "Polygon", 5 => "Bitmap",
                6 => "Text", 7 => "Group", 8 => "Selection", 9 => "Guideline", 10 => "Blend group",
                11 => "Extrude group", 12 => "OLE", 13 => "Contour group", 16 => "Shadow group",
                23 => "Symbol", _ => "Shape " + type
            },
            Text = ReadText(shape, 0, new TextBudget()),
            Left = Finite(shape.LeftX),
            Bottom = Finite(shape.BottomY),
            Width = Math.Abs(Finite(shape.SizeWidth)),
            Height = Math.Abs(Finite(shape.SizeHeight))
        };
    }

    private static string ReadText(dynamic shape, int depth, TextBudget budget)
    {
        if (depth > 12 || budget.Nodes++ > 500 || budget.Characters >= 2048) return "";
        try
        {
            if (Number(shape.Type) == 6)
            {
                var value = Convert.ToString(shape.Text.Story.Text, CultureInfo.InvariantCulture) ?? "";
                value = value[..Math.Min(value.Length, 2048 - budget.Characters)];
                budget.Characters += value.Length;
                return value;
            }
            if (Convert.ToBoolean(shape.IsSimpleShape, CultureInfo.InvariantCulture)) return "";
            var parts = new List<string>();
            var count = Math.Min(Number(shape.Shapes.Count), 500);
            for (var index = 1; index <= count && budget.Characters < 2048 && budget.Nodes <= 500; index++)
            {
                string part = ReadText(shape.Shapes[index], depth + 1, budget);
                if (!string.IsNullOrWhiteSpace(part)) parts.Add(part);
            }
            return string.Join(" ", parts);
        }
        catch { return ""; } // Non-text/unsupported effects still remain design candidates.
    }

    private void ExportPng(dynamic document, string path, int range, double width, double height)
    {
        LocalPathPolicy.EnsureNoReparseAncestors(path);
        if (File.Exists(path)) throw new IOException("مسار PNG موجود مسبقًا.");
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 0 || height < 0)
            throw new InvalidDataException("أبعاد المعاينة غير صالحة.");
        var largest = Math.Max(width, height);
        if (largest <= 0) { width = height = largest = 1; }
        var pixelWidth = Math.Clamp((int)Math.Round(width / largest * 1600), 1, 1600);
        var pixelHeight = Math.Clamp((int)Math.Round(height / largest * 1600), 1, 1600);
        dynamic filter = document.ExportBitmap(path, PngFilter, range, RgbImage, pixelWidth, pixelHeight,
            150, 150, NormalAntiAliasing, false, true, true);
        filter.Finish();
        RequireNonemptyFile(path);
        Span<byte> header = stackalloc byte[24];
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        file.ReadExactly(header);
        ReadOnlySpan<byte> pngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!header[..8].SequenceEqual(pngSignature)) throw new InvalidDataException("الناتج ليس PNG صالحًا.");
        var actualWidth = BinaryPrimitives.ReadInt32BigEndian(header[16..20]);
        var actualHeight = BinaryPrimitives.ReadInt32BigEndian(header[20..24]);
        if (actualWidth < 1 || actualHeight < 1 || Math.Max(actualWidth, actualHeight) != 1600)
            throw new InvalidDataException("لم يجتز PNG الناتج فحص أبعاد المعاينة المطلوبة (1600 بكسل).");
    }

    private static bool SameStructure(List<CorelShapeInfo> expected, List<CorelShapeInfo> actual)
    {
        // Saving older CDR versions may legitimately rewrite StaticID values.
        // Compare counts, types, text, names and relative object positions instead.
        if (expected.Count != actual.Count || expected.Count == 0) return false;
        var first = expected.OrderBy(shape => shape.Id).ToArray();
        var second = actual.OrderBy(shape => shape.Id).ToArray();
        var expectedMinX = expected.Min(shape => shape.Left);
        var expectedMinY = expected.Min(shape => shape.Bottom);
        var actualMinX = actual.Min(shape => shape.Left);
        var actualMinY = actual.Min(shape => shape.Bottom);
        var extent = Math.Max(expected.Max(shape => shape.Width), expected.Max(shape => shape.Height));
        var tolerance = Math.Max(0.0001, extent * 0.00001);
        for (var index = 0; index < first.Length; index++)
        {
            var left = first[index];
            var right = second[index];
            if (left.Type != right.Type || left.Name != right.Name || left.Text != right.Text
                || Math.Abs(left.Width - right.Width) > tolerance || Math.Abs(left.Height - right.Height) > tolerance
                || Math.Abs((left.Left - expectedMinX) - (right.Left - actualMinX)) > tolerance
                || Math.Abs((left.Bottom - expectedMinY) - (right.Bottom - actualMinY)) > tolerance)
                return false;
        }
        return true;
    }

    private static void RequireNonemptyFile(string path)
    {
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
            throw new IOException("لم ينشئ CorelDRAW الملف المطلوب: " + Path.GetFileName(path));
    }

    private static int Number(object value) => Convert.ToInt32(value, CultureInfo.InvariantCulture);
    private static double Finite(object value)
    {
        var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
        if (!double.IsFinite(number)) throw new InvalidDataException("يحتوي ملف CDR أبعادًا غير صالحة.");
        return number;
    }
    private sealed class TextBudget { public int Nodes; public int Characters; }
}

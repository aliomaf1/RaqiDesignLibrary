using System.Text;
using System.Text.Json;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.CorelWorker;

internal static class Program
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    [STAThread]
    private static int Main(string[] args)
    {
        string? responsePath = null;
        var result = new CorelJobResult();
        try
        {
            if (args.Length != 4 || args[0] != "--request" || args[2] != "--response")
                throw new ArgumentException("Usage: --request <request.json> --response <response.json>");
            responsePath = Path.GetFullPath(args[3]);
            LocalPathPolicy.EnsureLocalDirectory(Path.GetDirectoryName(responsePath)!);
            LocalPathPolicy.EnsureNoReparseAncestors(responsePath);
            var requestPath = Path.GetFullPath(args[1]);
            LocalPathPolicy.EnsureNoReparseAncestors(requestPath);
            if (new FileInfo(requestPath).Length > 1024 * 1024)
                throw new InvalidDataException("طلب معالجة CorelDRAW أكبر من الحد المسموح.");
            var request = JsonSerializer.Deserialize<CorelJobRequest>(File.ReadAllText(requestPath, Encoding.UTF8), JsonOptions)
                ?? throw new InvalidDataException("طلب معالجة CorelDRAW فارغ.");
            var jobDirectory = Path.GetDirectoryName(requestPath)!;
            if (!string.Equals(Path.GetFullPath(request.WorkDirectory), jobDirectory, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("يجب أن يطابق مجلد العمل مجلد طلب العامل.");
            ValidateRequest(request);
            if (!LocalPathPolicy.IsWithin(responsePath, request.WorkDirectory)
                || string.Equals(responsePath, request.SourcePath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(responsePath, request.OutputCdrPath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(responsePath, request.OutputPngPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("مسار الاستجابة يجب أن يكون داخل مساحة المهمة ومنفصلًا عن ملفات التصميم.");

            using var session = OwnedCorelSession.Create(request.WorkDirectory, request.ProgId);
            result.OwnedProcessId = session.ProcessId;
            try
            {
                new CorelOperations(session).Execute(request, result);
                result.Success = true;
            }
            catch (Exception error)
            {
                result.Success = false;
                result.Error = Describe(error);
            }
            // Cleanup is deliberately performed before the result is returned.
            session.CloseOwnedDocuments();
            if (session.CleanupWarning is { } warning)
                result.Warning = string.Join(" ", new[] { result.Warning, warning }.Where(text => !string.IsNullOrWhiteSpace(text)));
        }
        catch (Exception error)
        {
            result.Success = false;
            result.Error = Describe(error);
        }

        try
        {
            if (responsePath is null) throw new InvalidOperationException(result.Error);
            LocalPathPolicy.EnsureNoReparseAncestors(responsePath);
            File.WriteAllText(responsePath, JsonSerializer.Serialize(result, JsonOptions), new UTF8Encoding(false));
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(Describe(error));
            return 2;
        }
        return result.Success ? 0 : 1;
    }

    private static void ValidateRequest(CorelJobRequest request)
    {
        if (!string.Equals(request.Action, "Inspect", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(request.Action, "Extract", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("إجراء CorelDRAW غير مدعوم.");
        if (!string.Equals(request.ProgId, "CorelDRAW.Application.27", StringComparison.Ordinal))
            throw new ArgumentException("هذه النسخة تستخدم CorelDRAW.Application.27 صراحةً.");
        request.WorkDirectory = LocalPathPolicy.EnsureLocalDirectory(request.WorkDirectory);
        request.SourcePath = ValidateWorkFile(request.SourcePath, request.WorkDirectory, ".cdr", true);
        request.ShapeIds ??= [];
        if (request.ShapeIds.Count > 100_000 || request.ShapeIds.Any(id => id <= 0))
            throw new ArgumentException("قائمة العناصر المطلوبة غير صالحة أو أكبر من الحد المسموح.");
        if (request.Action.Equals("Extract", StringComparison.OrdinalIgnoreCase))
        {
            if (request.PageNumber <= 0) throw new ArgumentException("رقم الصفحة غير صالح.");
            request.OutputCdrPath = ValidateWorkFile(request.OutputCdrPath, request.WorkDirectory, ".cdr", false);
            request.OutputPngPath = ValidateWorkFile(request.OutputPngPath, request.WorkDirectory, ".png", false);
            if (string.Equals(request.SourcePath, request.OutputCdrPath, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("يجب أن يكون ناتج الاستخراج منفصلًا عن نسخة العمل.");
        }
    }

    private static string ValidateWorkFile(string path, string work, string extension, bool mustExist)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("يجب استخدام مسارات محلية كاملة للمهمة.");
        path = Path.GetFullPath(path);
        if (!LocalPathPolicy.IsWithin(path, work)
            || !Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("مسار مهمة CorelDRAW خارج مساحة العمل أو بصيغة غير مطلوبة.");
        LocalPathPolicy.EnsureLocalDirectory(Path.GetDirectoryName(path)!);
        LocalPathPolicy.EnsureNoReparseAncestors(path);
        if (mustExist && !File.Exists(path)) throw new FileNotFoundException("نسخة عمل CDR غير موجودة.", path);
        if (!mustExist && (File.Exists(path) || Directory.Exists(path)))
            throw new IOException("مسار الناتج موجود مسبقًا؛ تُرفض الكتابة فوق الملفات.");
        return path;
    }

    internal static string Describe(Exception error)
    {
        while (error is System.Reflection.TargetInvocationException && error.InnerException is { } inner) error = inner;
        return $"{error.Message} (0x{error.HResult:X8})";
    }
}


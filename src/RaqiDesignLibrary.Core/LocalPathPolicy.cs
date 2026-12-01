using System.Security.Cryptography;
using System.Text;

namespace RaqiDesignLibrary.Core;

public static class LocalPathPolicy
{
    public static string EnsureLocalDirectory(string path, bool mustExist = true)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) || path.IndexOf(':', 2) >= 0)
            throw new ArgumentException("اختر مسار مجلد Windows كاملًا.");

        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        EnsureNoReparseAncestors(normalized);
        if (File.Exists(normalized))
            throw new IOException("المسار المختار ملف؛ اختر مجلدًا.");
        if (mustExist && !Directory.Exists(normalized))
            throw new DirectoryNotFoundException("المجلد غير موجود أو لا يمكن الوصول إليه: " + normalized);
        return normalized;
    }

    public static void EnsureNoReparseAncestors(string path)
    {
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            try
            {
                if (IsReparsePoint(current))
                    throw new IOException("لا تتم معالجة الوصلات أو المجلدات المعاد توجيهها: " + current);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            var parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.OrdinalIgnoreCase)) break;
            current = parent;
        }
    }

    public static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    public static string CreateFileId(string fullPath) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(fullPath).ToUpperInvariant())));

    public static bool IsWithin(string path, string directory)
    {
        var fullDirectory = Path.GetFullPath(directory);
        var prefix = Path.EndsInDirectorySeparator(fullDirectory) ? fullDirectory : fullDirectory + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}

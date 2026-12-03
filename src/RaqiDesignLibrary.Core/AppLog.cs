using System.Text;

namespace RaqiDesignLibrary.Core;

/// <summary>
/// Small local diagnostic log. It never throws and never blocks the caller on failure:
/// logging problems must not change how the application behaves.
/// Files stay on this computer under %LOCALAPPDATA%\RaqiDesignLibrary\Logs.
/// </summary>
public static class AppLog
{
    private const long MaxFileBytes = 5 * 1024 * 1024;
    private const int KeepDays = 14;
    private static readonly object Gate = new();
    private static string? logDirectory;
    private static bool purged;

    public static string LogDirectory
    {
        get
        {
            lock (Gate)
            {
                return logDirectory ??= Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "RaqiDesignLibrary", "Logs");
            }
        }
    }

    /// <summary>Redirects the log (used by tests).</summary>
    public static void UseDirectory(string path)
    {
        lock (Gate) { logDirectory = path; purged = false; }
    }

    public static void Info(string message) => Write("INFO", message, null);
    public static void Warn(string message, Exception? error = null) => Write("WARN", message, error);
    public static void Error(string message, Exception? error = null) => Write("ERROR", message, error);

    private static void Write(string level, string message, Exception? error)
    {
        try
        {
            lock (Gate)
            {
                var directory = logDirectory ??= Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "RaqiDesignLibrary", "Logs");
                System.IO.Directory.CreateDirectory(directory);
                if (!purged) { purged = true; Purge(directory); }
                var file = Path.Combine(directory, $"raqi-{DateTime.Now:yyyyMMdd}.log");
                if (File.Exists(file) && new FileInfo(file).Length > MaxFileBytes) return;
                var line = new StringBuilder()
                    .Append(DateTime.Now.ToString("O")).Append(" [").Append(level).Append("] ")
                    .Append(message.Replace('\r', ' ').Replace('\n', ' '));
                if (error is not null) line.AppendLine().Append(error);
                line.AppendLine();
                File.AppendAllText(file, line.ToString(), new UTF8Encoding(false));
            }
        }
        catch (Exception) { /* Logging must never affect the application. */ }
    }

    private static void Purge(string directory)
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-KeepDays);
            foreach (var old in System.IO.Directory.EnumerateFiles(directory, "raqi-*.log"))
                if (File.GetLastWriteTime(old) < cutoff) File.Delete(old);
        }
        catch (Exception) { }
    }
}

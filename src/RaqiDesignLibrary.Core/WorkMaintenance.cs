using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace RaqiDesignLibrary.Core;

/// <summary>Cleans temporary worker folders while preserving active jobs.</summary>
public static class WorkMaintenance
{
    public const string ProofFileName = "owned-corel.json";
    /// <summary>Cleans temporary worker folders while preserving active jobs.</summary>
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromDays(7);
    private static readonly ConcurrentDictionary<string, byte> Swept = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions ProofOptions = new() { PropertyNameCaseInsensitive = true };

    private sealed class Proof
    {
        public int OwnedProcessId { get; set; }
        public long ProcessStartUtcTicks { get; set; }
        public int WorkerProcessId { get; set; }
        public bool CanTerminate { get; set; }
    }

    public static bool IsWorkId(string name) => name.Length == 32 && name.All(Uri.IsHexDigit);

    /// <summary>Cleans temporary worker folders while preserving active jobs.</summary>
    public static void SweepOnce(string dataRoot)
    {
        try
        {
            var workRoot = Path.GetFullPath(Path.Combine(dataRoot, "Work"));
            if (Swept.TryAdd(workRoot, 0)) Sweep(workRoot, DefaultMaxAge);
        }
        catch (Exception error) { AppLog.Warn("تعذر تنظيف مجلد العمل.", error); }
    }

    /// <summary>Cleans temporary worker folders while preserving active jobs.</summary>
    public static int Sweep(string workRoot, TimeSpan maxAge)
    {
        var removed = 0;
        try
        {
            if (!Directory.Exists(workRoot) || LocalPathPolicy.IsReparsePoint(workRoot)) return 0;
            foreach (var folder in Directory.EnumerateDirectories(workRoot))
            {
                if (!IsWorkId(Path.GetFileName(folder)) || LocalPathPolicy.IsReparsePoint(folder)) continue;
                var idle = DateTime.UtcNow - Directory.GetLastWriteTimeUtc(folder);
                var proof = ReadProof(folder);
                if (proof is not null && IsRunning(proof.WorkerProcessId)) continue;
                if (idle > maxAge && DeleteFolder(folder)) removed++;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("تعذر فحص مجلد العمل.", error);
        }
        if (removed > 0) AppLog.Info($"حُذف {removed} مجلد عمل قديم من {workRoot}.");
        return removed;
    }

    /// <summary>Cleans temporary worker folders while preserving active jobs.</summary>
    public static bool TryDeleteWorkDirectory(string dataRoot, string workDirectory)
    {
        try
        {
            var workRoot = Path.Combine(dataRoot, "Work");
            if (!LocalPathPolicy.IsWithin(workDirectory, workRoot)
                || !IsWorkId(Path.GetFileName(Path.TrimEndingDirectorySeparator(workDirectory)))
                || !Directory.Exists(workDirectory) || LocalPathPolicy.IsReparsePoint(workDirectory))
                return false;
            return DeleteFolder(workDirectory);
        }
        catch (Exception error) { AppLog.Warn("تعذر حذف مجلد عمل المهمة.", error); return false; }
    }

    private static Proof? ReadProof(string folder)
    {
        try
        {
            var path = Path.Combine(folder, ProofFileName);
            if (!File.Exists(path) || new FileInfo(path).Length > 64 * 1024) return null;
            return JsonSerializer.Deserialize<Proof>(File.ReadAllText(path), ProofOptions);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static bool IsRunning(int processId)
    {
        if (processId <= 0) return false;
        try { using var process = Process.GetProcessById(processId); return !process.HasExited; }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return false; }
    }

    private static bool DeleteFolder(string folder)
    {
        try { Directory.Delete(folder, recursive: true); return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}

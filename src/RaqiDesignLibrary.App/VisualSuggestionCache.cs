using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.App;

internal sealed class VisualSuggestionCache(string dataRoot)
{
    internal sealed record Result(int? CategoryId, string Reason);
    private string DirectoryPath => Path.Combine(dataRoot, "Catalog", "VisualSuggestions");

    public static string Key(string model, string source, int? page, string? entry, string evidence,
        IReadOnlyList<DesignCategory> categories)
    {
        var json = JsonSerializer.Serialize(new { Version = 1, model, source, page, entry, evidence, categories });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    public async Task<Result?> ReadAsync(string key, CancellationToken token)
    {
        var path = Path.Combine(DirectoryPath, key + ".json");
        try
        {
            if (!File.Exists(path)) return null;
            LocalPathPolicy.EnsureNoReparseAncestors(path);
            return JsonSerializer.Deserialize<Result>(await File.ReadAllTextAsync(path, token));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public async Task WriteAsync(string key, Result value, CancellationToken token)
    {
        var path = Path.Combine(DirectoryPath, key + ".json");
        var temporary = Path.Combine(DirectoryPath, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            LocalPathPolicy.EnsureLocalDirectory(DirectoryPath, false);
            Directory.CreateDirectory(DirectoryPath);
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(value), token);
            LocalPathPolicy.EnsureNoReparseAncestors(path);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

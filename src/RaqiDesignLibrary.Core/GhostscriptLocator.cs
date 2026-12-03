namespace RaqiDesignLibrary.Core;

public sealed record GhostscriptInstall(string Executable, Version? Version);

/// <summary>
/// Chooses the newest installed Ghostscript by its numeric version.
/// Folder names such as "gs9.56.1" and "gs10.05.1" must not be compared as text,
/// because "gs9..." sorts after "gs10..." alphabetically and would select the older engine.
/// </summary>
public static class GhostscriptLocator
{
    /// <summary>
    /// Oldest release considered current for opening untrusted PDF files.
    /// Review this value when Artifex publishes new security fixes.
    /// </summary>
    public static readonly Version RecommendedMinimum = new(10, 8, 0);

    public static Version? ParseFolderVersion(string folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName)) return null;
        var name = Path.GetFileName(folderName.TrimEnd('\\', '/'));
        if (!name.StartsWith("gs", StringComparison.OrdinalIgnoreCase)) return null;
        var text = name[2..];
        if (text.Length == 0 || !char.IsDigit(text[0])) return null;
        if (!text.Contains('.')) text += ".0";
        return Version.TryParse(text, out var version) ? version : null;
    }

    public static GhostscriptInstall? FindNewest(string ghostscriptRoot)
    {
        if (!Directory.Exists(ghostscriptRoot)) return null;
        return Directory.GetDirectories(ghostscriptRoot, "gs*")
            .Select(directory => new GhostscriptInstall(
                Path.Combine(directory, "bin", "gswin64c.exe"), ParseFolderVersion(directory)))
            .Where(install => File.Exists(install.Executable))
            .OrderByDescending(install => install.Version ?? new Version(0, 0))
            .ThenByDescending(install => install.Executable, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    public static bool IsBelowRecommended(Version? version) => version is null || version < RecommendedMinimum;
}

using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.App;

internal sealed class FileRow : INotifyPropertyChanged
{
    public FileRow(IndexedFile file) => File = file;
    public IndexedFile File { get; private set; }
    public string Name => System.IO.Path.GetFileName(File.FullPath);
    public string RelativePath => File.RelativePath;
    public string FileType => System.IO.Path.GetExtension(File.FullPath).TrimStart('.').ToUpperInvariant();
    public string SizeText => DisplayFormatting.Bytes(File.Length);
    public string StatusText => File.Status switch
    {
        FileStatus.Completed => "مكتمل",
        FileStatus.Failed => "تعذر الفحص",
        FileStatus.Missing => "غير موجود",
        _ => "بانتظار الفحص"
    };
    public bool IsDuplicate { get; private set; }
    public string DuplicateGroupText { get; private set; } = "—";

    public void Update(IndexedFile file)
    {
        File = file;
        OnPropertyChanged("");
    }

    public void SetDuplicate(string? hash)
    {
        var isDuplicate = hash is not null;
        var label = hash is { Length: >= 10 } ? hash[..10] : "—";
        if (IsDuplicate == isDuplicate && DuplicateGroupText == label) return;
        IsDuplicate = isDuplicate;
        DuplicateGroupText = label;
        OnPropertyChanged(nameof(IsDuplicate));
        OnPropertyChanged(nameof(DuplicateGroupText));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

internal sealed record SortSummaryRow(string FileType, int Total, int Completed, int DuplicateGroups, int ExtraCopies, int Errors);
internal sealed record SortPreviewRow(string Name, string FileType, string SourcePath, string StatusText,
    string DuplicateState, string GroupId, string SuggestedPath);

internal sealed class BatchRow(BatchManifest manifest)
{
    public BatchManifest Manifest { get; } = manifest;
    public string Title => System.IO.Path.GetFileName(Manifest.SourceRoot.TrimEnd('\\')) is { Length: > 0 } title ? title : Manifest.SourceRoot;
    public string CreatedText => Manifest.CreatedUtc.ToLocalTime().ToString("yyyy/MM/dd  HH:mm", CultureInfo.InvariantCulture);
    public string StatusText => DisplayFormatting.BatchStatusText(Manifest.Status);
}

internal static class DisplayFormatting
{
    public static string Bytes(long bytes)
    {
        var units = new[] { "B", "KB", "MB", "GB", "TB" };
        var amount = (double)bytes;
        var unit = 0;
        while (amount >= 1024 && unit < units.Length - 1) { amount /= 1024; unit++; }
        return $"{amount.ToString(unit == 0 ? "N0" : "N1", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    public static string BatchStatusText(BatchStatus status) => status switch
    {
        BatchStatus.Ready => "جاهزة للفهرسة",
        BatchStatus.Running => "لم تنتهِ — يمكن الاستكمال",
        BatchStatus.Paused => "متوقفة مؤقتًا",
        BatchStatus.Completed => "مكتملة",
        BatchStatus.CompletedWithErrors => "مكتملة مع مشكلات",
        BatchStatus.Failed => "تحتاج مراجعة",
        _ => status.ToString()
    };
}

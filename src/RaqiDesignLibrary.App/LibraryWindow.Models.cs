using System.ComponentModel;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.App;

internal sealed class LibraryAssetRow(DesignAsset asset) : INotifyPropertyChanged
{
    private ImageSource? _thumbnail;
    private bool _thumbnailRead;
    public DesignAsset Asset { get; } = asset;
    public string Code => Asset.Code ?? "بدون كود";
    public string Title => string.IsNullOrWhiteSpace(Asset.Title) ? Asset.OriginalName : Asset.Title;
    public string FileType => Asset.Extension.TrimStart('.').ToUpperInvariant();
    public string CategoryName => Asset.Category?.Name ?? "غير مصنف";
    public string StateText => Asset.CanExport ? string.IsNullOrWhiteSpace(Asset.LastError) ? "معتمد" : "معتمد · راجع المعاينة"
        : !Asset.IsStandalone && FileType == "CDR" ? "مصدر يحتاج مراجعة" : "بانتظار الاعتماد";
    public ImageSource? Thumbnail
    {
        get
        {
            if (!_thumbnailRead) { _thumbnail = LibraryImageLoader.TryLoad(Asset.ThumbnailPath, 140); _thumbnailRead = true; }
            return _thumbnail;
        }
    }
    public void RefreshThumbnail(string? path)
    {
        Asset.ThumbnailPath = path;
        _thumbnail = null;
        _thumbnailRead = false;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed record LibraryCategoryFilter(int? Id, string Name, string CountLabel);

internal static class LibraryImageLoader
{
    public static BitmapSource? TryLoad(string? path, int pixelWidth = 700)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            LocalPathPolicy.EnsureLocalDirectory(Path.GetDirectoryName(path)!);
            LocalPathPolicy.EnsureNoReparseAncestors(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 32 * 1024 * 1024) return null;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.DecodePixelWidth = pixelWidth;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.IO.FileFormatException)
        { return null; }
    }
}

using System.Text.RegularExpressions;

namespace RaqiDesignLibrary.Core;

/// <summary>
/// Only the requested design formats are indexed. Backup detection is restricted
/// to explicit filename markers; ordinary copies remain eligible for duplicates.
/// </summary>
public static class DesignFilePolicy
{
    private static readonly Regex BackupPrefix = new(
        @"^(?:backup(?:[\s._-]+of)?|auto[\s._-]*backup|automatic[\s._-]+backup)[\s._-]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ArabicBackupPrefix = new(
        @"^(?:النسخة|نسخة)[\s._-]+(?:الاحتياطية|احتياطية)(?:[\s._-]+من)?(?:[\s._-]+|$)",
        RegexOptions.CultureInvariant);

    private static readonly Regex BackupSuffix = new(
        @"(?:^|[\s._-])(?:bak|backup)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> Extensions = new(
        ".cdr,.cdt,.cmx,.ccx,.ai,.ait,.eps,.svg,.svgz,.pdf,.wmf,.emf,.psd,.psb,.cpt,.xcf,.afdesign,.afphoto,.afpub,.indd,.idml,.indt,.jpg,.jpeg,.png,.tif,.tiff,.bmp,.gif,.webp,.avif,.heic,.dxf,.dwg,.ezd,.ez3,.lbrn,.lbrn2,.rd,.rld,.plt,.hpgl,.studio3,.fcm,.scut,.scut4,.scut5,.vdoc,.art,.crv,.crv3d,.stl,.obj,.3mf,.blend,.fbx,.max,.3ds,.c4d,.skp,.3dm,.step,.stp,.iges,.igs,.f3d,.glb,.gltf,.ttf,.otf,.ttc,.woff,.woff2".Split(','),
        StringComparer.OrdinalIgnoreCase);

    public static bool IsSupportedDesign(string path) => Extensions.Contains(Path.GetExtension(path));
    public static bool IsBackup(string path)
    {
        var name = Path.GetFileName(path);
        if (name.StartsWith('~'))
            return true;
        var extension = Path.GetExtension(name);
        if (extension.Equals(".bak", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".backup", StringComparison.OrdinalIgnoreCase))
            return true;
        var stem = Path.GetFileNameWithoutExtension(name);
        return BackupPrefix.IsMatch(stem) || ArabicBackupPrefix.IsMatch(stem)
            || BackupSuffix.IsMatch(stem);
    }
}


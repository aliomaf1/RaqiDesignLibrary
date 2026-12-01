using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Windows.Media.Imaging;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.App;

internal sealed record CdrPreviewEntry(string EntryName, string Label, long ByteLength);

/// <summary>Reads existing raster previews from CDR containers without opening CorelDRAW.</summary>
internal static class CdrPreviewReader
{
    internal static (int? Page, CdrPreviewEntry Entry)[] SelectForClassification(IReadOnlyList<CdrPreviewEntry> entries)
    {
        var pages = new SortedDictionary<int, CdrPreviewEntry>();
        foreach (var entry in entries)
        {
            var stem = Path.GetFileNameWithoutExtension(entry.EntryName);
            if (stem.StartsWith("page", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(stem.AsSpan(4), out var number) && number > 0)
                pages.TryAdd(number, entry);
        }
        if (pages.Count > 1 || (pages.Count == 1 && pages.Keys.First() != 1))
            return pages.Select(page => ((int?)page.Key, page.Value)).ToArray();
        if (pages.Count == 1) return [(null, pages.Values.First())];
        return entries.Count == 0 ? [] : [(null, entries[0])];
    }
    private const long MaxImageBytes = 10 * 1024 * 1024;
    private const int MaxDimension = 4096;
    private const long MaxPixels = 16 * 1024 * 1024;
    private const int MaxEntries = 20_000;
    private const int MaxCentralDirectoryBytes = 16 * 1024 * 1024;
    private const int MaxChoices = 100;

    public static Task<IReadOnlyList<CdrPreviewEntry>> ListEntriesAsync(string fullPath,
        CancellationToken cancellationToken = default) => Task.Run<IReadOnlyList<CdrPreviewEntry>>(() =>
    {
        using var source = OpenValidatedContainer(fullPath, cancellationToken);
        using var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: false);
        if (archive.Entries.Count > MaxEntries) throw new InvalidDataException("عدد عناصر ملف CDR يتجاوز حد المعاينة.");
        var choices = new List<CdrPreviewEntry>();
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsPreviewImage(entry.FullName) || entry.Length <= 0 || entry.Length > MaxImageBytes) continue;
            choices.Add(new CdrPreviewEntry(entry.FullName, MakeLabel(entry.FullName), entry.Length));
        }
        return choices.OrderBy(entry => Rank(entry.EntryName))
            .ThenBy(entry => entry.EntryName, StringComparer.OrdinalIgnoreCase)
            .Take(MaxChoices).ToArray();
    }, cancellationToken);

    public static Task<BitmapSource> LoadImageAsync(string fullPath, string entryName,
        CancellationToken cancellationToken = default) => Task.Run<BitmapSource>(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var source = OpenValidatedContainer(fullPath, cancellationToken);
        using var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: false);
        var entry = archive.GetEntry(entryName) ?? throw new InvalidDataException("لم تعد صورة المعاينة موجودة في ملف CDR.");
        if (!IsPreviewImage(entry.FullName) || entry.Length <= 0 || entry.Length > MaxImageBytes
            || entry.CompressedLength == 0 || entry.Length / (double)entry.CompressedLength > 1000)
            throw new InvalidDataException("صورة المعاينة تتجاوز حدود الحجم الآمن للعرض.");

        using var compressed = entry.Open();
        using var bytes = new MemoryStream((int)entry.Length);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = compressed.Read(buffer, 0, buffer.Length);
            if (count == 0) break;
            if (bytes.Length + count > MaxImageBytes) throw new InvalidDataException("صورة المعاينة أكبر من الحد المسموح.");
            bytes.Write(buffer, 0, count);
        }
        if (bytes.Length != entry.Length) throw new InvalidDataException("بيانات صورة المعاينة غير مكتملة.");
        var (width, height) = ReadDimensions(bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length)));
        if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension || (long)width * height > MaxPixels)
            throw new InvalidDataException("أبعاد صورة المعاينة تتجاوز 4096 بكسل أو حد مساحة الصورة.");
        cancellationToken.ThrowIfCancellationRequested();
        bytes.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bitmap.StreamSource = bytes;
        if (width >= height) bitmap.DecodePixelWidth = Math.Min(width, 2560);
        else bitmap.DecodePixelHeight = Math.Min(height, 2560);
        bitmap.EndInit();
        cancellationToken.ThrowIfCancellationRequested();
        if (bitmap.PixelWidth > MaxDimension || bitmap.PixelHeight > MaxDimension
            || (long)bitmap.PixelWidth * bitmap.PixelHeight > MaxPixels)
            throw new InvalidDataException("أبعاد الصورة المفكوكة تتجاوز حد المعاينة.");
        bitmap.Freeze();
        return bitmap;
    }, cancellationToken);

    private static FileStream OpenValidatedContainer(string path, CancellationToken cancellationToken)
    {
        LocalPathPolicy.EnsureLocalDirectory(Path.GetDirectoryName(path)!);
        LocalPathPolicy.EnsureNoReparseAncestors(path);
        var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            16 * 1024, FileOptions.RandomAccess);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Span<byte> signature = stackalloc byte[4];
            if (source.Length < 22 || source.Read(signature) != 4 || !signature.SequenceEqual("PK\x03\x04"u8))
                throw new NotSupportedException("هذا الإصدار من CDR لا يحتوي حاوية صور مدعومة. لا تتوفر معاينة مباشرة دون تشغيل CorelDRAW.");
            // Bound the ZIP central directory before ZipArchive allocates its entry list.
            var tailLength = (int)Math.Min(source.Length, 65_557);
            var tail = new byte[tailLength];
            source.Position = source.Length - tailLength;
            source.ReadExactly(tail);
            var found = false;
            for (var index = tail.Length - 22; index >= 0; index--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(index, 4)) != 0x06054b50) continue;
                var footer = tail.AsSpan(index);
                var commentBytes = BinaryPrimitives.ReadUInt16LittleEndian(footer.Slice(20, 2));
                if (index + 22 + commentBytes != tail.Length) continue;
                var entriesOnDisk = BinaryPrimitives.ReadUInt16LittleEndian(footer.Slice(8, 2));
                var entries = BinaryPrimitives.ReadUInt16LittleEndian(footer.Slice(10, 2));
                var directoryBytes = BinaryPrimitives.ReadUInt32LittleEndian(footer.Slice(12, 4));
                var directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(footer.Slice(16, 4));
                if (BinaryPrimitives.ReadUInt16LittleEndian(footer.Slice(4, 2)) != 0
                    || BinaryPrimitives.ReadUInt16LittleEndian(footer.Slice(6, 2)) != 0
                    || entriesOnDisk != entries || entries == ushort.MaxValue
                    || directoryBytes == uint.MaxValue || directoryOffset == uint.MaxValue)
                    throw new NotSupportedException("حاوية CDR من نوع ZIP64 أو متعددة الأجزاء غير مدعومة في المعاينة المباشرة.");
                if (entries > MaxEntries || directoryBytes > MaxCentralDirectoryBytes
                    || (long)directoryOffset + directoryBytes > source.Length - tailLength + index)
                    throw new InvalidDataException("فهرس حاوية CDR يتجاوز حدود المعاينة أو يحتوي بيانات غير صالحة.");
                found = true;
                break;
            }
            if (!found) throw new InvalidDataException("تعذر قراءة فهرس حاوية CDR.");
            source.Position = 0;
            return source;
        }
        catch { source.Dispose(); throw; }
    }

    private static bool IsPreviewImage(string name)
    {
        var normalized = name.Replace('\\', '/').ToLowerInvariant();
        var extension = Path.GetExtension(normalized);
        if (extension is not (".png" or ".jpg" or ".jpeg" or ".bmp")) return false;
        return normalized.StartsWith("previews/", StringComparison.Ordinal)
            || normalized.StartsWith("metadata/thumbnails/", StringComparison.Ordinal)
            || normalized.StartsWith("metadata/thumbnail/", StringComparison.Ordinal)
            || normalized.StartsWith("thumbnails/", StringComparison.Ordinal)
            || normalized.StartsWith("thumbnail/", StringComparison.Ordinal);
    }

    private static int Rank(string name)
    {
        var fileName = Path.GetFileName(name).ToLowerInvariant();
        if (fileName.StartsWith("thumbnail", StringComparison.Ordinal)) return 0;
        if (fileName is "page1.png" or "page1.jpg" or "page1.jpeg" or "page1.bmp") return 1;
        return 2;
    }

    private static string MakeLabel(string name)
    {
        var fileName = Path.GetFileName(name);
        if (fileName.StartsWith("thumbnail", StringComparison.OrdinalIgnoreCase)) return "الصورة المصغرة — " + fileName;
        if (fileName.StartsWith("page", StringComparison.OrdinalIgnoreCase)) return "صفحة — " + fileName;
        return fileName;
    }

    private static (int Width, int Height) ReadDimensions(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 24 && bytes[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
        {
            var width = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(16, 4));
            var height = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(20, 4));
            if (width > int.MaxValue || height > int.MaxValue) throw new InvalidDataException("أبعاد PNG غير صالحة.");
            return ((int)width, (int)height);
        }
        if (bytes.Length >= 26 && bytes[0] == 'B' && bytes[1] == 'M')
        {
            var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(14, 4));
            if (headerSize == 12)
                return (BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(18, 2)),
                    BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(20, 2)));
            var width = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(18, 4));
            var height = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(22, 4));
            if (height == int.MinValue) throw new InvalidDataException("أبعاد BMP غير صالحة.");
            return (width, Math.Abs(height));
        }
        if (bytes.Length >= 4 && bytes[0] == 0xff && bytes[1] == 0xd8)
        {
            var position = 2;
            while (position + 3 < bytes.Length)
            {
                if (bytes[position] != 0xff) { position++; continue; }
                while (position < bytes.Length && bytes[position] == 0xff) position++;
                if (position >= bytes.Length) break;
                var marker = bytes[position++];
                if (marker is 0x00 or 0x01 || marker is >= 0xd0 and <= 0xd9) continue;
                if (position + 2 > bytes.Length) break;
                var length = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(position, 2));
                if (length < 2 || position + length > bytes.Length) break;
                if (marker is 0xc0 or 0xc1 or 0xc2 or 0xc3 or 0xc5 or 0xc6 or 0xc7 or 0xc9 or 0xca or 0xcb or 0xcd or 0xce or 0xcf)
                {
                    if (length < 8) break;
                    return (BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(position + 5, 2)),
                        BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(position + 3, 2)));
                }
                position += length;
            }
        }
        throw new InvalidDataException("صيغة صورة المعاينة غير مدعومة أو بيانات أبعادها غير صالحة.");
    }
}

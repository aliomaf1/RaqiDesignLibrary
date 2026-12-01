using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.App;

internal sealed class ReferenceLibrary(string root)
{
    internal sealed record Entry(int CategoryId, string Name, float[] Vector, string ImageHash);
    internal sealed record Match(Entry Reference, double Score, double? Gap, bool Accepted);
    private string DirectoryPath => Path.Combine(root, "Catalog", "References");

    internal Entry[] Load()
    {
        LocalPathPolicy.EnsureNoReparseAncestors(DirectoryPath);
        if (!Directory.Exists(DirectoryPath)) return [];
        return Directory.EnumerateFiles(DirectoryPath, "*.json").Select(path =>
        {
            LocalPathPolicy.EnsureNoReparseAncestors(path);
            return JsonSerializer.Deserialize<Entry>(File.ReadAllText(path));
        }).OfType<Entry>().Where(entry => entry.Vector is { Length: 1024 }).ToArray();
    }

    internal async Task<bool> AddAsync(string path, int categoryId, CancellationToken token)
    {
        LocalPathPolicy.EnsureNoReparseAncestors(path);
        if (new FileInfo(path).Length > 20 * 1024 * 1024) throw new IOException("حجم المرجع يتجاوز 20 ميغابايت.");
        var hash = await DesignCatalogStore.HashAsync(path, token);
        var existing = Load().FirstOrDefault(item => item.ImageHash == hash);
        if (existing is not null)
        {
            if (existing.CategoryId != categoryId) throw new IOException("هذه الصورة مسجلة في تصنيف آخر.");
            return false;
        }
        using var input = File.OpenRead(path);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = 768;
        bitmap.StreamSource = input;
        bitmap.EndInit();
        bitmap.Freeze();
        var vector = await Task.Run(() => Describe(bitmap), token) ?? throw new IOException("لا يظهر رسم واضح في الصورة.");
        LocalPathPolicy.EnsureLocalDirectory(DirectoryPath, false);
        Directory.CreateDirectory(DirectoryPath);
        var target = Path.Combine(DirectoryPath, hash + ".json");
        var temporary = Path.Combine(DirectoryPath, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new Entry(categoryId, Path.GetFileName(path), vector, hash)), token);
            File.Move(temporary, target);
            return true;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static Match? Find(BitmapSource bitmap, IReadOnlyList<Entry> references)
    {
        var vector = Describe(bitmap);
        if (vector is null || references.Count == 0) return null;
        var scores = references.Select(reference => (Reference: reference, Score: Similarity(vector, reference.Vector)))
            .OrderByDescending(item => item.Score).ToArray();
        var best = scores[0];
        double? gap = scores.Where(item => item.Reference.CategoryId != best.Reference.CategoryId)
            .Select(item => (double?)(best.Score - item.Score)).FirstOrDefault();
        return new(best.Reference, best.Score, gap, best.Score >= .88 && gap is >= .12);
    }

    private static double Similarity(float[] lhs, float[] rhs)
    {
        double sum = 0;
        for (var i = 0; i < lhs.Length; i++) sum += lhs[i] * rhs[i];
        return sum;
    }

    internal static float[]? Describe(BitmapSource bitmap)
    {
        var scale = Math.Min(1d, 240d / Math.Max(bitmap.PixelWidth, bitmap.PixelHeight));
        BitmapSource small = scale == 1 ? bitmap : new TransformedBitmap(bitmap, new ScaleTransform(scale, scale));
        var pixels = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
        var width = pixels.PixelWidth;
        var height = pixels.PixelHeight;
        var stride = width * 4;
        var data = new byte[stride * height];
        pixels.CopyPixels(data, stride, 0);
        int minX = width, minY = height, maxX = -1, maxY = -1;
        var mask = new float[width * height];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var index = y * width + x;
            var p = index * 4;
            var ink = (1 - (.0722f * data[p] + .7152f * data[p + 1] + .2126f * data[p + 2]) / 255f) * data[p + 3] / 255f;
            if (ink < .20f) continue;
            mask[index] = ink;
            minX = Math.Min(minX, x); minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y);
        }
        if (maxX < minX || maxY < minY) return null;
        var ratio = 25d / Math.Max(maxX - minX + 1, maxY - minY + 1);
        var centerX = (minX + maxX) / 2d;
        var centerY = (minY + maxY) / 2d;
        var vector = new float[1024];
        for (var y = minY; y <= maxY; y++)
        for (var x = minX; x <= maxX; x++)
        {
            var value = mask[y * width + x];
            if (value == 0) continue;
            var u = (x - centerX) * ratio + 15.5;
            var v = (y - centerY) * ratio + 15.5;
            for (var j = (int)v - 2; j <= (int)v + 2; j++)
            for (var i = (int)u - 2; i <= (int)u + 2; i++)
                if (i is >= 0 and < 32 && j is >= 0 and < 32)
                    vector[j * 32 + i] = Math.Max(vector[j * 32 + i],
                        value * (float)Math.Exp(-((i - u) * (i - u) + (j - v) * (j - v)) / 2));
        }
        var norm = Math.Sqrt(vector.Sum(number => number * number));
        for (var i = 0; i < vector.Length; i++) vector[i] /= (float)norm;
        return vector;
    }
}

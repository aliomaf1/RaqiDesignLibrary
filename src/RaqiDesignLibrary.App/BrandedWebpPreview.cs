using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RaqiDesignLibrary.App;

internal static class BrandedWebpPreview
{
    private const int Size = 800;
    private static readonly Rect DesignArea = new(150, 92, 500, 500);
    private static readonly Lazy<Codec> Webp = new(() => new Codec());

    internal static BitmapSource LoadTemplate() => Read(Path.Combine(AppContext.BaseDirectory, "ExportTemplate.webp"));

    internal static BitmapSource LoadCustomTemplate(string path)
    {
        if (new FileInfo(path).Length > 32 * 1024 * 1024)
            throw new IOException("حجم الخلفية يتجاوز 32 ميغابايت.");
        if (Path.GetExtension(path).Equals(".webp", StringComparison.OrdinalIgnoreCase)) return Read(path);
        using var stream = File.OpenRead(path);
        var image = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        image.Freeze();
        return image;
    }

    internal static BitmapSource Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var bitmap = Webp.Value.Decode(bytes);
        bitmap.Freeze();
        return bitmap;
    }

    internal static void Write(BitmapSource template, string preview, string output, bool removeWhiteBackground = false)
    {
        using var stream = File.OpenRead(preview);
        var image = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var content = CropMargins(removeWhiteBackground ? ClearWhiteEdges(image) : image);
        var scale = Math.Min(DesignArea.Width / content.PixelWidth, DesignArea.Height / content.PixelHeight);
        var width = content.PixelWidth * scale;
        var height = content.PixelHeight * scale;
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var drawing = visual.RenderOpen())
        {
            var backgroundScale = Size / (double)Math.Max(template.PixelWidth, template.PixelHeight);
            var backgroundWidth = template.PixelWidth * backgroundScale;
            var backgroundHeight = template.PixelHeight * backgroundScale;
            drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, Size, Size));
            drawing.DrawImage(template, new Rect((Size - backgroundWidth) / 2, (Size - backgroundHeight) / 2,
                backgroundWidth, backgroundHeight));
            drawing.DrawImage(content, new Rect(DesignArea.X + (DesignArea.Width - width) / 2,
                DesignArea.Y + (DesignArea.Height - height) / 2, width, height));
        }
        var rendered = new RenderTargetBitmap(Size, Size, 96, 96, PixelFormats.Pbgra32);
        rendered.Render(visual);
        var pixels = new byte[Size * Size * 4];
        rendered.CopyPixels(pixels, Size * 4, 0);
        File.WriteAllBytes(output, Webp.Value.Encode(pixels));
    }

    private static BitmapSource ClearWhiteEdges(BitmapSource image)
    {
        var width = image.PixelWidth;
        var height = image.PixelHeight;
        var stride = checked(width * 4);
        var pixels = new byte[checked(stride * height)];
        new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, stride, 0);
        var pending = new Queue<int>();
        var visited = new System.Collections.BitArray(checked(width * height));

        void Visit(int index)
        {
            var offset = index * 4;
            if (visited[index]) return;
            visited[index] = true;
            if (pixels[offset + 3] != 0 &&
                (pixels[offset] < 250 || pixels[offset + 1] < 250 || pixels[offset + 2] < 250))
                return;
            pixels[offset + 3] = 0;
            pending.Enqueue(index);
        }

        for (var x = 0; x < width; x++)
        {
            Visit(x);
            Visit((height - 1) * width + x);
        }
        for (var y = 0; y < height; y++)
        {
            Visit(y * width);
            Visit(y * width + width - 1);
        }
        while (pending.TryDequeue(out var index))
        {
            var x = index % width;
            if (x > 0) Visit(index - 1);
            if (x + 1 < width) Visit(index + 1);
            if (index >= width) Visit(index - width);
            if (index < (height - 1) * width) Visit(index + width);
        }
        return BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
    }

    private static BitmapSource CropMargins(BitmapSource image)
    {
        var width = image.PixelWidth;
        var height = image.PixelHeight;
        var stride = checked(width * 4);
        var pixels = new byte[checked(stride * height)];
        var bitmap = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        bitmap.CopyPixels(pixels, stride, 0);
        int left = width, top = height, right = -1, bottom = -1;
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var offset = y * stride + x * 4;
            if (pixels[offset + 3] == 0 ||
                (pixels[offset + 3] == 255 && pixels[offset] == 255 && pixels[offset + 1] == 255 && pixels[offset + 2] == 255))
                continue;
            left = Math.Min(x, left);
            top = Math.Min(y, top);
            right = Math.Max(x, right);
            bottom = y;
        }
        if (right < left || (left == 0 && top == 0 && right == width - 1 && bottom == height - 1)) return image;
        return new CroppedBitmap(image, new Int32Rect(left, top, right - left + 1, bottom - top + 1));
    }

    private sealed class Codec
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate nint Decoder(byte[] bytes, nuint length, out int width, out int height);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate nuint Encoder(byte[] bytes, int width, int height, int stride, float quality, out nint result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void Release(nint buffer);

        [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint LoadLibraryEx(string path, nint reserved, uint flags);

        private readonly Decoder decode;
        private readonly Encoder encode;
        private readonly Release free;

        internal Codec()
        {
            var library = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Inkscape", "bin", "libwebp-7.dll");
            // Load the codec and its dependencies from the installed application and Windows.
            var handle = LoadLibraryEx(library, 0, 0x00000100 | 0x00000800);
            if (handle == 0)
                throw new IOException("يتطلب إنشاء WebP تثبيت Inkscape في المسار الافتراضي.", new Win32Exception());
            decode = Get<Decoder>("WebPDecodeBGRA");
            encode = Get<Encoder>("WebPEncodeBGRA");
            free = Get<Release>("WebPFree");

            T Get<T>(string name) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(handle, name));
        }

        internal BitmapSource Decode(byte[] bytes)
        {
            var buffer = decode(bytes, (nuint)bytes.Length, out var width, out var height);
            if (buffer == 0) throw new IOException("تعذرت قراءة خلفية WebP.");
            try
            {
                var pixels = new byte[checked(width * height * 4)];
                Marshal.Copy(buffer, pixels, 0, pixels.Length);
                return BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            }
            finally { free(buffer); }
        }

        internal byte[] Encode(byte[] pixels)
        {
            var size = encode(pixels, Size, Size, Size * 4, 92, out var buffer);
            if (buffer == 0) throw new IOException("تعذر ترميز معاينة WebP.");
            try
            {
                var bytes = new byte[checked((int)size)];
                Marshal.Copy(buffer, bytes, 0, bytes.Length);
                return bytes;
            }
            finally { free(buffer); }
        }
    }
}

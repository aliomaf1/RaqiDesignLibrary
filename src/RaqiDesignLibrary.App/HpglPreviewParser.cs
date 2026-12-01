using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.App;

internal sealed record HpglPreviewResult(DrawingGroup Drawing, Rect Bounds, int SegmentCount, string? Warning);

/// <summary>A bounded, read-only preview of basic HP-GL geometry in its original Y-up coordinates.</summary>
internal static class HpglPreviewParser
{
    private const int MaximumBytes = 32 * 1024 * 1024;
    private const int MaximumSegments = 200_000;
    private const double MaximumCoordinate = 1_000_000_000;

    public static Task<HpglPreviewResult> LoadAsync(string path, CancellationToken token, bool boldStrokes = false) =>
        Task.Run(() => Load(path, token, boldStrokes), token);

    private static HpglPreviewResult Load(string path, CancellationToken token, bool boldStrokes)
    {
        LocalPathPolicy.EnsureLocalDirectory(Path.GetDirectoryName(path)!);
        LocalPathPolicy.EnsureNoReparseAncestors(path);
        byte[] bytes;
        using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.SequentialScan))
        {
            if (source.Length > MaximumBytes)
                throw new InvalidDataException("حجم PLT أكبر من حد المعاينة الآمنة (32 MB).");
            using var content = new MemoryStream((int)source.Length);
            var buffer = new byte[128 * 1024];
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = source.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                if (content.Length + read > MaximumBytes)
                    throw new InvalidDataException("تجاوز حجم PLT حد المعاينة الآمنة (32 MB).");
                content.Write(buffer, 0, read);
            }
            bytes = content.ToArray();
        }
        return new Parser(Encoding.ASCII.GetString(bytes), token, boldStrokes).Parse();
    }

    private sealed class Parser(string source, CancellationToken token, bool boldStrokes)
    {
        private readonly Dictionary<int, PlotPath> paths = [];
        private readonly SortedSet<string> unsupported = new(StringComparer.Ordinal);
        private Point position;
        private bool absolute = true;
        private bool penDown;
        private int penNumber = 1;
        private int segments;
        private bool malformed;
        private bool limited;
        private char labelTerminator = '\u0003';
        private double minX = double.PositiveInfinity;
        private double minY = double.PositiveInfinity;
        private double maxX = double.NegativeInfinity;
        private double maxY = double.NegativeInfinity;

        public HpglPreviewResult Parse()
        {
            try
            {
                var cursor = 0;
                while (cursor + 1 < source.Length)
                {
                    token.ThrowIfCancellationRequested();
                    if (!IsLetter(source[cursor]) || !IsLetter(source[cursor + 1]))
                    {
                        cursor++;
                        continue;
                    }
                    var command = source.Substring(cursor, 2).ToUpperInvariant();
                    cursor += 2;
                    if (command == "LB")
                    {
                        unsupported.Add(command);
                        var end = source.IndexOf(labelTerminator, cursor);
                        cursor = end < 0 ? source.Length : end + 1;
                        continue;
                    }
                    if (command is "PE" or "DT")
                    {
                        var end = source.IndexOf(';', cursor);
                        if (end < 0) end = source.Length;
                        if (command == "DT")
                        {
                            var value = source.AsSpan(cursor, end - cursor).Trim();
                            labelTerminator = value.Length == 0 ? '\u0003' : value[0];
                        }
                        else unsupported.Add(command);
                        cursor = Math.Min(end + 1, source.Length);
                        continue;
                    }
                    var start = cursor;
                    while (cursor < source.Length && source[cursor] != ';')
                    {
                        if (cursor + 1 < source.Length && IsLetter(source[cursor]) && IsLetter(source[cursor + 1]))
                            break;
                        cursor++;
                    }
                    var parameters = source.AsSpan(start, cursor - start);
                    if (cursor < source.Length && source[cursor] == ';') cursor++;
                    switch (command)
                    {
                        case "IN":
                            position = new Point();
                            absolute = true;
                            penDown = false;
                            penNumber = 1;
                            break;
                        case "PA":
                            absolute = true;
                            MovePairs(ReadNumbers(parameters));
                            break;
                        case "PR":
                            absolute = false;
                            MovePairs(ReadNumbers(parameters));
                            break;
                        case "PU":
                            penDown = false;
                            MovePairs(ReadNumbers(parameters));
                            break;
                        case "PD":
                            penDown = true;
                            MovePairs(ReadNumbers(parameters));
                            break;
                        case "SP":
                        {
                            var numbers = ReadNumbers(parameters);
                            var value = numbers.Count == 0 ? 0 : numbers[0];
                            if (value < 0 || value > 255 || value != Math.Truncate(value)) malformed = true;
                            else penNumber = (int)value;
                            break;
                        }
                        case "CI": Circle(ReadNumbers(parameters)); break;
                        case "AA": Arc(ReadNumbers(parameters), false); break;
                        case "AR": Arc(ReadNumbers(parameters), true); break;
                        // These settings do not change coordinate positions. The preview
                        // intentionally uses its own readable stroke width and palette.
                        case "VS": case "VE": case "AS": case "FS":
                        case "WU": case "PW": case "LT": case "PC":
                        case "NP": case "LA": case "UL": case "PS":
                        case "OE": case "OI":
                        case "OP": case "OS": case "OT": case "OH":
                            break;
                        default:
                            unsupported.Add(command);
                            break;
                    }
                }
            }
            catch (SegmentLimitException)
            {
                limited = true;
            }
            finally
            {
                foreach (var path in paths.Values) path.Close();
            }

            token.ThrowIfCancellationRequested();
            var bounds = segments == 0 ? Rect.Empty : new Rect(new Point(minX, minY), new Point(maxX, maxY));
            var drawing = new DrawingGroup();
            var thickness = bounds.IsEmpty ? 1 : Math.Max(Math.Max(bounds.Width, bounds.Height) / (boldStrokes ? 440 : 1500), 0.5);
            Color[] colors = [Color.FromRgb(23, 50, 62), Color.FromRgb(21, 103, 145),
                Color.FromRgb(180, 61, 48), Color.FromRgb(37, 126, 83),
                Color.FromRgb(126, 65, 156), Color.FromRgb(174, 108, 20),
                Color.FromRgb(19, 122, 128), Color.FromRgb(86, 88, 104)];
            foreach (var (number, path) in paths)
            {
                path.Geometry.Freeze();
                var brush = new SolidColorBrush(colors[number]);
                brush.Freeze();
                var pen = new Pen(brush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                pen.Freeze();
                drawing.Children.Add(new GeometryDrawing(null, pen, path.Geometry));
            }
            drawing.Freeze();
            var warnings = new List<string>();
            if (unsupported.Count > 0)
                warnings.Add("معاينة تقريبية: لم تُفسر الأوامر " + string.Join("، ", unsupported.Take(12))
                    + (unsupported.Count > 12 ? " وغيرها" : "") + "؛ قد تختلف الأبعاد أو تغيب عناصر.");
            if (malformed)
                warnings.Add("تُجاهلت إحداثيات غير صالحة أو غير مكتملة.");
            if (limited)
                warnings.Add("عرض جزئي: بلغ الرسم حد 200,000 مقطع للمعاينة.");
            if (segments == 0)
                warnings.Add("لم يُعثر على خطوط قابلة للعرض بالأوامر المدعومة.");
            return new HpglPreviewResult(drawing, bounds, segments,
                warnings.Count == 0 ? null : string.Join(" ", warnings));
        }

        private List<double> ReadNumbers(ReadOnlySpan<char> text)
        {
            var values = new List<double>();
            var cursor = 0;
            while (cursor < text.Length)
            {
                if ((cursor & 4095) == 0) token.ThrowIfCancellationRequested();
                while (cursor < text.Length && (char.IsWhiteSpace(text[cursor]) || text[cursor] == ',')) cursor++;
                if (cursor >= text.Length) break;
                var start = cursor;
                if (text[cursor] is '+' or '-') cursor++;
                var digits = false;
                while (cursor < text.Length && char.IsAsciiDigit(text[cursor])) { cursor++; digits = true; }
                if (cursor < text.Length && text[cursor] == '.')
                {
                    cursor++;
                    while (cursor < text.Length && char.IsAsciiDigit(text[cursor])) { cursor++; digits = true; }
                }
                if (digits && cursor < text.Length && text[cursor] is 'e' or 'E')
                {
                    cursor++;
                    if (cursor < text.Length && text[cursor] is '+' or '-') cursor++;
                    while (cursor < text.Length && char.IsAsciiDigit(text[cursor])) cursor++;
                }
                if (!digits || !double.TryParse(text[start..cursor], NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
                {
                    malformed = true;
                    // A malformed coordinate pair must not shift later coordinates.
                    return [];
                }
                values.Add(value);
                if (values.Count > MaximumSegments * 2 + 4)
                {
                    limited = true;
                    break;
                }
            }
            return values;
        }

        private void MovePairs(List<double> values)
        {
            if (values.Count % 2 != 0) malformed = true;
            for (var i = 0; i + 1 < values.Count; i += 2)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                var next = absolute ? new Point(values[i], values[i + 1])
                    : new Point(position.X + values[i], position.Y + values[i + 1]);
                if (!Valid(next)) { malformed = true; continue; }
                if (penDown) AddSegment(position, next);
                position = next;
            }
        }

        private void Circle(List<double> values)
        {
            if (values.Count < 1) { malformed = true; return; }
            var radius = Math.Abs(values[0]);
            if (!double.IsFinite(radius) || radius > MaximumCoordinate) { malformed = true; return; }
            var chord = Chord(values.Count > 1 ? values[1] : 5);
            DrawArc(position, radius, 0, 360, chord, true);
        }

        private void Arc(List<double> values, bool relativeCenter)
        {
            if (values.Count < 3 || Math.Abs(values[2]) > 1_000_000) { malformed = true; return; }
            var center = relativeCenter ? new Point(position.X + values[0], position.Y + values[1])
                : new Point(values[0], values[1]);
            if (!Valid(center)) { malformed = true; return; }
            var dx = position.X - center.X;
            var dy = position.Y - center.Y;
            var radius = Math.Sqrt(dx * dx + dy * dy);
            var angle = Math.Atan2(dy, dx) * 180 / Math.PI;
            var chord = Chord(values.Count > 3 ? values[3] : 5);
            var endpoint = DrawArc(center, radius, angle, values[2], chord, penDown);
            if (Valid(endpoint)) position = endpoint;
        }

        private Point DrawArc(Point center, double radius, double startDegrees, double sweepDegrees,
            double chord, bool draw)
        {
            if (!double.IsFinite(radius) || radius > MaximumCoordinate) { malformed = true; return position; }
            if (!draw || penNumber == 0 || radius == 0)
            {
                var endpoint = ArcPoint(center, radius, startDegrees + sweepDegrees);
                if (Valid(endpoint)) return endpoint;
                malformed = true;
                return position;
            }
            var count = Math.Max(1, (int)Math.Ceiling(Math.Abs(sweepDegrees) / chord));
            var previous = ArcPoint(center, radius, startDegrees);
            if (!Valid(previous)) { malformed = true; return position; }
            for (var i = 1; i <= count; i++)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                var next = ArcPoint(center, radius, startDegrees + sweepDegrees * i / count);
                if (!Valid(next)) { malformed = true; return position; }
                if (draw) AddSegment(previous, next);
                previous = next;
            }
            return previous;
        }

        private void AddSegment(Point start, Point end)
        {
            if (penNumber == 0 || start == end) return;
            if (!Valid(start) || !Valid(end)) { malformed = true; return; }
            if (segments >= MaximumSegments) throw new SegmentLimitException();
            var palette = (penNumber - 1) % 8;
            if (!paths.TryGetValue(palette, out var path)) paths.Add(palette, path = new PlotPath());
            path.Line(start, end);
            minX = Math.Min(minX, Math.Min(start.X, end.X));
            minY = Math.Min(minY, Math.Min(start.Y, end.Y));
            maxX = Math.Max(maxX, Math.Max(start.X, end.X));
            maxY = Math.Max(maxY, Math.Max(start.Y, end.Y));
            segments++;
        }

        private static Point ArcPoint(Point center, double radius, double degrees)
        {
            var radians = degrees * Math.PI / 180;
            return new Point(center.X + radius * Math.Cos(radians), center.Y + radius * Math.Sin(radians));
        }

        private static bool Valid(Point point) => double.IsFinite(point.X) && double.IsFinite(point.Y)
            && Math.Abs(point.X) <= MaximumCoordinate && Math.Abs(point.Y) <= MaximumCoordinate;

        private double Chord(double value)
        {
            if (!double.IsFinite(value) || value <= 0) { malformed = true; return 5; }
            if (value < 0.5) { malformed = true; return 0.5; }
            return Math.Min(value, 45);
        }

        private static bool IsLetter(char value) => value is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
    }

    private sealed class PlotPath
    {
        public StreamGeometry Geometry { get; } = new();
        private readonly StreamGeometryContext context;
        private Point? lastPoint;
        public PlotPath() => context = Geometry.Open();
        public void Line(Point start, Point end)
        {
            if (lastPoint is null || lastPoint.Value != start) context.BeginFigure(start, false, false);
            context.LineTo(end, true, false);
            lastPoint = end;
        }
        public void Close() => context.Close();
    }

    private sealed class SegmentLimitException : Exception { }
}

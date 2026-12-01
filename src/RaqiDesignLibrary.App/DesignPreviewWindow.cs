using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RaqiDesignLibrary.App;

public sealed class DesignPreviewWindow : Window
{
    private readonly string _fullPath;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _imageLoad;
    private readonly Image _image = new() { Stretch = Stretch.Fill, FlowDirection = FlowDirection.LeftToRight };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray };
    private readonly TextBlock _note = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray, FontSize = 12 };
    private readonly TextBlock _zoomLabel = new() { Width = 60, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBox _pages = new() { MinWidth = 190, MaxWidth = 340, DisplayMemberPath = nameof(CdrPreviewEntry.Label), Visibility = Visibility.Collapsed };
    private readonly ProgressBar _busy = new() { Height = 3, IsIndeterminate = true };
    private readonly ScrollViewer _scroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalContentAlignment = HorizontalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center,
        Background = new SolidColorBrush(Color.FromRgb(226, 233, 239)),
        FlowDirection = FlowDirection.LeftToRight
    };
    private readonly Button _previous;
    private readonly Button _next;
    private bool _updatingPages;
    private bool _closed;
    private bool _fitMode = true;
    private double _baseWidth = 1;
    private double _baseHeight = 1;
    private double _zoom = 1;
    private int _loadGeneration;

    public DesignPreviewWindow(string fullPath)
    {
        _fullPath = Path.GetFullPath(fullPath);
        Title = "معاينة التصميم — " + Path.GetFileName(_fullPath);
        Width = 1120;
        Height = 800;
        MinWidth = 760;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FlowDirection = FlowDirection.RightToLeft;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13;
        Foreground = new SolidColorBrush(Color.FromRgb(20, 44, 64));
        Background = new SolidColorBrush(Color.FromRgb(243, 246, 249));

        var layout = new Grid { Margin = new Thickness(20) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Content = layout;

        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        heading.Children.Add(new TextBlock { Text = "معاينة التصميم", FontSize = 23, FontWeight = FontWeights.SemiBold });
        heading.Children.Add(new TextBlock { Text = Path.GetFileName(_fullPath), FontSize = 15, Margin = new Thickness(0, 6, 0, 3), TextWrapping = TextWrapping.Wrap });
        heading.Children.Add(new TextBox
        {
            Text = _fullPath, IsReadOnly = true, FlowDirection = FlowDirection.LeftToRight,
            BorderThickness = new Thickness(0), Background = Brushes.Transparent,
            Padding = new Thickness(0), FontSize = 11, Foreground = Brushes.SlateGray
        });
        layout.Children.Add(heading);

        var toolbar = new WrapPanel { Margin = new Thickness(0, 0, 0, 12), VerticalAlignment = VerticalAlignment.Center };
        toolbar.Children.Add(MakeButton("ملاءمة النافذة", (_, _) => { _fitMode = true; FitImage(); }));
        toolbar.Children.Add(MakeButton("تكبير +", (_, _) => ChangeZoom(1.25)));
        toolbar.Children.Add(MakeButton("تصغير −", (_, _) => ChangeZoom(0.8)));
        toolbar.Children.Add(_zoomLabel);
        _previous = MakeButton("السابق", (_, _) => MovePage(-1));
        _next = MakeButton("التالي", (_, _) => MovePage(1));
        _previous.Visibility = _next.Visibility = Visibility.Collapsed;
        toolbar.Children.Add(_previous);
        _pages.Margin = new Thickness(4, 0, 8, 0);
        _pages.VerticalContentAlignment = VerticalAlignment.Center;
        _pages.Padding = new Thickness(8, 6, 8, 6);
        _pages.SelectionChanged += async (_, _) =>
        {
            if (_updatingPages || _pages.SelectedItem is not CdrPreviewEntry entry) return;
            UpdatePageButtons();
            await LoadCdrImageAsync(entry);
        };
        toolbar.Children.Add(_pages);
        toolbar.Children.Add(_next);
        Grid.SetRow(toolbar, 1);
        layout.Children.Add(toolbar);

        Grid.SetRow(_busy, 2);
        layout.Children.Add(_busy);
        var imageSurface = new Border
        {
            Background = Brushes.White, Padding = new Thickness(14), Margin = new Thickness(14),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Child = _image
        };
        _scroll.Content = imageSurface;
        Grid.SetRow(_scroll, 3);
        layout.Children.Add(_scroll);
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.HighQuality);
        _scroll.SizeChanged += (_, _) => { if (_fitMode) FitImage(); };
        _scroll.PreviewMouseWheel += (_, eventArgs) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            ChangeZoom(eventArgs.Delta > 0 ? 1.2 : 1 / 1.2);
            eventArgs.Handled = true;
        };

        var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        footer.Children.Add(_status);
        _note.Margin = new Thickness(0, 5, 0, 0);
        footer.Children.Add(_note);
        Grid.SetRow(footer, 4);
        layout.Children.Add(footer);
        _status.Text = "جارٍ قراءة المعاينة…";

        Loaded += async (_, _) => await LoadPreviewAsync();
        Closed += (_, _) =>
        {
            _closed = true;
            _lifetime.Cancel();
            _imageLoad?.Cancel();
            _imageLoad?.Dispose();
            _lifetime.Dispose();
        };
    }

    private async Task LoadPreviewAsync()
    {
        try
        {
            var extension = Path.GetExtension(_fullPath);
            if (extension.Equals(".cdr", StringComparison.OrdinalIgnoreCase))
            {
                _note.Text = "صور محفوظة داخل ملف CDR؛ قد لا تتضمن جميع الصفحات أو آخر تعديل. لا يجري تشغيل CorelDRAW.";
                var entries = await CdrPreviewReader.ListEntriesAsync(_fullPath, _lifetime.Token);
                if (_closed) return;
                if (entries.Count == 0)
                {
                    ShowUnavailable("لا توجد صورة معاينة PNG أو JPEG أو BMP مدعومة داخل هذا الملف. يلزم استخراج معاينة عبر CorelDRAW في مرحلة لاحقة.");
                    return;
                }
                _updatingPages = true;
                _pages.ItemsSource = entries;
                _pages.SelectedIndex = 0;
                _updatingPages = false;
                _pages.Visibility = Visibility.Visible;
                _previous.Visibility = _next.Visibility = entries.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
                UpdatePageButtons();
                await LoadCdrImageAsync(entries[0]);
            }
            else if (extension.Equals(".plt", StringComparison.OrdinalIgnoreCase))
            {
                var preview = await HpglPreviewParser.LoadAsync(_fullPath, _lifetime.Token);
                if (_closed) return;
                var drawing = new DrawingGroup { Transform = new ScaleTransform(1, -1) };
                drawing.Children.Add(preview.Drawing);
                drawing.Freeze();
                var drawingImage = new DrawingImage(drawing);
                drawingImage.Freeze();
                SetImage(drawingImage);
                _status.Text = $"معاينة خطوط PLT · {preview.SegmentCount:N0} مقطع";
                _note.Text = string.IsNullOrWhiteSpace(preview.Warning)
                    ? "معاينة متجهية لأوامر HPGL المدعومة. استخدم Ctrl مع عجلة الفأرة للتكبير."
                    : preview.Warning;
                SetBusy(false);
            }
            else if (PrimaryDesignFormats.UsesRenderer(extension))
            {
                var png = Path.Combine(Path.GetTempPath(), "raqi-preview-" + Guid.NewGuid().ToString("N") + ".png");
                try
                {
                    await DesignPngExporter.WriteAsync(_fullPath, png, null, _lifetime.Token);
                    if (_closed) return;
                    using var input = File.OpenRead(png);
                    var bitmap = BitmapFrame.Create(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    bitmap.Freeze();
                    SetImage(bitmap);
                    _status.Text = extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                        ? "معاينة الصفحة الأولى. راجع بقية الصفحات في شاشة تحليل الدفعة."
                        : "معاينة الرسم";
                    SetBusy(false);
                }
                finally { if (File.Exists(png)) File.Delete(png); }
            }
            else ShowUnavailable("المعاينة غير متاحة لهذه الصيغة.");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!_closed) ShowUnavailable(error.Message);
        }
    }

    private async Task LoadCdrImageAsync(CdrPreviewEntry entry)
    {
        _imageLoad?.Cancel();
        _imageLoad?.Dispose();
        _imageLoad = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = _imageLoad.Token;
        var generation = ++_loadGeneration;
        SetBusy(true);
        _status.Text = "جارٍ قراءة " + entry.Label + "…";
        try
        {
            var bitmap = await CdrPreviewReader.LoadImageAsync(_fullPath, entry.EntryName, token);
            if (_closed || token.IsCancellationRequested || generation != _loadGeneration) return;
            SetImage(bitmap);
            _status.Text = $"{entry.Label} · {bitmap.PixelWidth:N0} × {bitmap.PixelHeight:N0} بكسل · صورة مضمنة";
            SetBusy(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!_closed && generation == _loadGeneration) ShowUnavailable(error.Message);
        }
    }

    private void SetImage(ImageSource source)
    {
        if (!double.IsFinite(source.Width) || !double.IsFinite(source.Height) || source.Width <= 0 || source.Height <= 0)
            throw new InvalidDataException("لا توجد مساحة رسم قابلة للعرض في هذا الملف.");
        _image.Source = source;
        // Keep the layout footprint bounded even for very large HPGL coordinates.
        var scale = Math.Min(1, 2000 / Math.Max(source.Width, source.Height));
        _baseWidth = Math.Max(1, source.Width * scale);
        _baseHeight = Math.Max(1, source.Height * scale);
        _fitMode = true;
        FitImage();
    }

    private void FitImage()
    {
        if (_image.Source is null) return;
        var width = Math.Max(100, _scroll.ViewportWidth > 0 ? _scroll.ViewportWidth - 60 : _scroll.ActualWidth - 60);
        var height = Math.Max(100, _scroll.ViewportHeight > 0 ? _scroll.ViewportHeight - 60 : _scroll.ActualHeight - 60);
        _zoom = Math.Clamp(Math.Min(width / _baseWidth, height / _baseHeight), 0.025, 16);
        ApplyZoom();
    }

    private void ChangeZoom(double factor)
    {
        if (_image.Source is null) return;
        _fitMode = false;
        _zoom = Math.Clamp(_zoom * factor, 0.025, 16);
        ApplyZoom();
    }

    private void ApplyZoom()
    {
        _image.Width = _baseWidth * _zoom;
        _image.Height = _baseHeight * _zoom;
        _zoomLabel.Text = $"{_zoom * 100:N0}%";
    }

    private void MovePage(int delta)
    {
        var index = _pages.SelectedIndex + delta;
        if (index >= 0 && index < _pages.Items.Count) _pages.SelectedIndex = index;
    }

    private void UpdatePageButtons()
    {
        _previous.IsEnabled = _pages.SelectedIndex > 0;
        _next.IsEnabled = _pages.SelectedIndex >= 0 && _pages.SelectedIndex < _pages.Items.Count - 1;
    }

    private void SetBusy(bool busy) => _busy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

    private void ShowUnavailable(string message)
    {
        _image.Source = null;
        _zoomLabel.Text = "";
        _status.Text = "المعاينة غير متاحة: " + message;
        SetBusy(false);
    }

    private static Button MakeButton(string text, RoutedEventHandler onClick)
    {
        var button = new Button
        {
            Content = text, Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 6, 0),
            Background = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(220, 229, 236)),
            BorderThickness = new Thickness(1), Cursor = Cursors.Hand
        };
        button.Click += onClick;
        return button;
    }
}

using System.IO;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.App;

internal sealed class ContentReviewWindow : Window
{
    private readonly DesignCatalogStore store;
    private readonly DesignLibraryService library;
    private readonly CorelWorkerClient worker;
    private readonly ObservableCollection<Row> rows = [];
    private readonly SemaphoreSlim corelGate = new(1);
    private readonly TextBlock progressLabel = new() { TextWrapping = TextWrapping.Wrap };
    private readonly List<(Row Row, Func<CancellationToken, Task> Analyze)> pendingVision = [];
    private readonly VisualSuggestionCache suggestions;
    private Row? priorityRow;
    private bool visionPaused;
    private string? modelVersion;
    private ReferenceLibrary.Entry[] referenceImages = [];

    public ContentReviewWindow(DesignCatalogStore store)
    {
        this.store = store;
        library = new(store);
        worker = new(store.DataRoot);
        suggestions = new(store.DataRoot);
        Title = "المراجعة الجماعية للتصنيف";
        Width = 1240;
        Height = 740;
        FlowDirection = FlowDirection.RightToLeft;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
    }

    public async Task AnalyzeAsync(IEnumerable<DesignAsset> assets, IProgress<string> progress, CancellationToken token)
    {
        var categories = await store.ListCategoriesAsync(token);
        referenceImages = new ReferenceLibrary(store.DataRoot).Load()
            .Where(entry => categories.Any(category => category.Id == entry.CategoryId)).ToArray();
        modelVersion = referenceImages.Length == 0 ? await LocalVisualClassifier.GetModelVersionAsync(token) : null;
        var visionReady = modelVersion is not null;
        foreach (var asset in assets)
        {
            token.ThrowIfCancellationRequested();
            progress.Report("تحليل محتوى " + asset.OriginalName);
            try
            {
                if (asset.Extension == ".cdr")
                {
                    if (await TryAnalyzeEmbeddedAsync(asset, categories, visionReady, token)) continue;
                    progress.Report("لا تتوفر معاينة مضمّنة قابلة للقراءة. جارٍ فتح " + asset.OriginalName + " عبر CorelDRAW.");
                    await corelGate.WaitAsync(token);
                    CorelJobResult inspected;
                    try { inspected = await worker.InspectAsync(asset, "CorelDRAW.Application.27", token); }
                    finally { corelGate.Release(); }
                    if (!inspected.Success || inspected.Pages.Count == 0)
                        throw new IOException(inspected.Error ?? "لم تُقرأ صفحات الملف عبر CorelDRAW.");
                    foreach (var page in inspected.Pages)
                    {
                        var text = string.Join(" ", page.Shapes.Select(shape => shape.Text));
                        var groups = page.Shapes.Count(shape => shape.Type == "Group");
                        await AddAsync(asset, page.Number, page.PreviewPath, text,
                            $"{page.Shapes.Count} عنصر، {groups} مجموعة. افحص حدود التصميم قبل اعتماد الصفحة.", categories, visionReady, token);
                    }
                }
                else if (asset.Extension == ".pdf")
                {
                    var work = Path.Combine(store.DataRoot, "Work", Guid.NewGuid().ToString("N"));
                    var pages = await PrimaryDesignFormats.SplitPdfAsync(asset.DesignPath, work, token);
                    for (var index = 0; index < pages.Length; index++)
                    {
                        var png = Path.ChangeExtension(pages[index], ".png");
                        await DesignPngExporter.WriteAsync(pages[index], png, null, token);
                        await AddAsync(asset, index + 1, png, "", "صفحة PDF مستقلة.", categories, visionReady, token,
                            entryName: pages[index], preparedPng: png);
                    }
                }
                else
                {
                    var preview = await library.EnsureThumbnailAsync(asset, token);
                    await AddAsync(asset, null, preview, "", "معاينة التصميم.", categories, visionReady, token);
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                rows.Add(new Row(asset, null, null, null, error.Message, false));
            }
        }
        var total = pendingVision.Count;
        while (pendingVision.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            if (visionPaused)
            {
                progress.Report("الاقتراحات البصرية متوقفة مؤقتًا. المراجعة والحفظ متاحان.");
                await Task.Delay(300, token);
                continue;
            }
            var index = pendingVision.FindIndex(item => item.Row == priorityRow);
            if (index < 0) index = 0;
            var next = pendingVision[index];
            progress.Report($"اقتراح التصنيف البصري {total - pendingVision.Count + 1} من {total} · {next.Row.Label}");
            pendingVision.RemoveAt(index);
            await next.Analyze(token);
        }
        progress.Report($"انتهى التحليل · {rows.Count} نتيجة. راجع النتائج واختر ما تريد حفظه.");
    }

    public async Task ReviewAsync(IReadOnlyList<DesignAsset> assets, IReadOnlyList<DesignCategory> categories, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Prepare(categories);
        Task analysis = Task.CompletedTask;
        Loaded += (_, _) => analysis = RunAnalysisAsync();
        Closed += (_, _) => stop.Cancel();
        ShowDialog();
        await analysis;

        async Task RunAnalysisAsync()
        {
            try { await AnalyzeAsync(assets, new Progress<string>(value => progressLabel.Text = value), stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception error) { progressLabel.Text = "تعذر إكمال التحليل: " + error.Message; }
        }
    }

    private async Task<bool> TryAnalyzeEmbeddedAsync(DesignAsset asset,
        IReadOnlyList<DesignCategory> categories, bool visionReady, CancellationToken token)
    {
        var previews = new List<(int? Page, CdrPreviewEntry Entry, BitmapSource Image)>();
        try
        {
            var entries = await CdrPreviewReader.ListEntriesAsync(asset.DesignPath, token);
            foreach (var (page, entry) in CdrPreviewReader.SelectForClassification(entries))
                previews.Add((page, entry, await CdrPreviewReader.LoadImageAsync(asset.DesignPath, entry.EntryName, token)));
        }
        catch (Exception error) when (error is IOException or NotSupportedException or FormatException or InvalidDataException)
        {
            return false;
        }
        foreach (var preview in previews)
        {
            var detail = preview.Page is int
                ? "مصغّرة صفحة مضمّنة. سيُستدعى CorelDRAW لاستخراج هذه الصفحة عند الاعتماد."
                : "مصغّرة مضمّنة. اعتمد الملف كاملًا فقط إذا كان يمثل تصميمًا واحدًا.";
            await AddAsync(asset, preview.Page, null, "", detail, categories, visionReady, token, preview.Image, preview.Entry.EntryName);
        }
        return previews.Count > 0;
    }

    private async Task AddAsync(DesignAsset asset, int? page, string? preview, string text, string detail,
        IReadOnlyList<DesignCategory> categories, bool visionReady, CancellationToken token,
        BitmapSource? image = null, string? entryName = null, bool canApprove = true, string? preparedPng = null)
    {
        var category = DesignCategorySuggester.Suggest(text);
        var reason = category is null ? "لم يظهر دليل نصي كافٍ." : "اقتراح من النص داخل التصميم: " +
            (text.Length > 160 ? text[..160] : text);
        if (preview is not null && File.Exists(preview))
        {
            using var input = File.OpenRead(preview);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 640;
            bitmap.StreamSource = input;
            bitmap.EndInit();
            bitmap.Freeze();
            image = bitmap;
        }
        var row = new Row(asset, page, image, asset.CategoryId ?? category?.Id,
            reason + " " + detail + (!visionReady && referenceImages.Length == 0 ? " محرك الصور المحلي غير جاهز." : ""),
            image is not null && canApprove, entryName, preparedPng);
        rows.Add(row);
        if (referenceImages.Length > 0 && image is not null)
        {
            var timer = Stopwatch.StartNew();
            var match = await Task.Run(() => ReferenceLibrary.Find(image, referenceImages), token);
            if (match is not null)
            {
                var label = categories.First(category => category.Id == match.Reference.CategoryId).Name;
                row.ApplySuggestion(match.Accepted ? match.Reference.CategoryId : null,
                    $"أقرب مرجع: {match.Reference.Name} · {label} · تشابه {match.Score:P0} · {timer.Elapsed.TotalMilliseconds:0} مللي ثانية" +
                    (match.Accepted ? "" : " · يحتاج مراجعة"));
            }
            else row.ApplySuggestion(null, "تعذر إيجاد شكل واضح للمقارنة.");
            return;
        }
        if (visionReady && image is not null)
        {
            var key = VisualSuggestionCache.Key(modelVersion!, asset.DesignSha256, page, entryName, text, categories);
            var watch = Stopwatch.StartNew();
            var cached = await suggestions.ReadAsync(key, token);
            if (cached is not null)
            {
                row.ApplySuggestion(cached.CategoryId, $"اقتراح محفوظ · {watch.Elapsed.TotalSeconds:0.00} ث · {cached.Reason}");
                return;
            }
            pendingVision.Add((row, async cancellation =>
            {
                if (row.Approved || row.Exported) return;
                var timer = Stopwatch.StartNew();
                var encoder = new PngBitmapEncoder();
                var scale = Math.Min(1d, 384d / Math.Max(image.PixelWidth, image.PixelHeight));
                var modelImage = scale < 1d ? new TransformedBitmap(image, new System.Windows.Media.ScaleTransform(scale, scale)) : image;
                encoder.Frames.Add(BitmapFrame.Create(modelImage));
                using var buffer = new MemoryStream();
                encoder.Save(buffer);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(90));
                try
                {
                    var suggestion = await LocalVisualClassifier.SuggestAsync(buffer.ToArray(), text, categories, deadline.Token);
                    await suggestions.WriteAsync(key, new(suggestion.CategoryId, suggestion.Reason), cancellation);
                    row.ApplySuggestion(suggestion.CategoryId,
                        $"تحليل {timer.Elapsed.TotalSeconds:0.0} ث · " +
                        (suggestion.CategoryId.HasValue ? "اقتراح بصري: " : "يحتاج مراجعة بصرية: ") + suggestion.Reason);
                }
                catch (Exception error) when (!cancellation.IsCancellationRequested)
                {
                    row.ApplySuggestion(null, "تعذر الاقتراح البصري. يمكن اختيار التصنيف يدويًا. " +
                        (error is OperationCanceledException ? "انتهت مهلة التحليل." : error.Message));
                }
            }));
        }
    }

    public void Prepare(IReadOnlyList<DesignCategory> categories)
    {
        var grid = new DataGrid { ItemsSource = rows, AutoGenerateColumns = false, CanUserAddRows = false, RowHeight = 110 };
        grid.SelectionChanged += (_, _) => priorityRow = grid.SelectedItem as Row;
        grid.Columns.Add(new DataGridCheckBoxColumn { Header = "راجعت وأعتمد", Binding = new Binding(nameof(Row.Approved)) });
        var image = new FrameworkElementFactory(typeof(Image));
        image.SetBinding(Image.SourceProperty, new Binding(nameof(Row.Image)));
        grid.Columns.Add(new DataGridTemplateColumn { Header = "المعاينة", Width = 180, CellTemplate = new DataTemplate { VisualTree = image } });
        grid.Columns.Add(new DataGridTextColumn { Header = "الملف والصفحة", Binding = new Binding(nameof(Row.Label)), IsReadOnly = true, Width = 180 });
        grid.Columns.Add(new DataGridTextColumn { Header = "اسم التصميم", Binding = new Binding(nameof(Row.Title)), Width = 190 });
        grid.Columns.Add(new DataGridComboBoxColumn { Header = "التصنيف", ItemsSource = categories,
            DisplayMemberPath = nameof(DesignCategory.Name), SelectedValuePath = nameof(DesignCategory.Id),
            SelectedValueBinding = new Binding(nameof(Row.CategoryId)), Width = 175 });
        grid.Columns.Add(new DataGridTextColumn { Header = "دليل الاقتراح وحالة التحليل", Binding = new Binding(nameof(Row.Detail)), IsReadOnly = true,
            Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        var root = new DockPanel { Margin = new Thickness(16) };
        var header = new StackPanel();
        header.Children.Add(new TextBlock { Text = "اعتمد الصفوف التي راجعتها فقط. اعتماد ملف أو صفحة يعني تأكيد أنها تمثل تصميمًا واحدًا.", TextWrapping = TextWrapping.Wrap });
        header.Children.Add(progressLabel);
        var pause = new Button { Content = "إيقاف الاقتراحات مؤقتًا", HorizontalAlignment = HorizontalAlignment.Right };
        pause.Click += (_, _) =>
        {
            visionPaused = !visionPaused;
            pause.Content = visionPaused ? "استكمال الاقتراحات" : "إيقاف الاقتراحات مؤقتًا";
        };
        header.Children.Add(pause);
        progressLabel.Text = "جارٍ تجهيز أول معاينة…";
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var footer = new StackPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        var save = new Button { Content = "حفظ المعتمد وتصديره مع PNG" };
        var status = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 100, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        footer.Children.Add(save);
        footer.Children.Add(status);
        root.Children.Add(grid);
        Content = root;
        var busy = false;
        Closing += (_, args) => args.Cancel = busy;
        save.Click += async (_, _) =>
        {
            grid.CommitEdit(DataGridEditingUnit.Cell, true);
            grid.CommitEdit(DataGridEditingUnit.Row, true);
            var selected = rows.Where(row => row.Approved && !row.Exported).ToArray();
            if (selected.Length == 0)
            {
                status.Text = "حدد صفوفًا تحتوي معاينة متاحة واسمًا وتصنيفًا بعد مراجعتها.";
                return;
            }
            root.IsEnabled = false;
            busy = true;
            try
            {
                var log = new List<string> { library.ClassifiedRoot };
                foreach (var row in selected)
                {
                    try
                    {
                        if (!row.CanApprove || row.CategoryId is null || string.IsNullOrWhiteSpace(row.Title))
                            throw new InvalidOperationException("أكمل الاسم والتصنيف والمعاينة قبل الاعتماد.");
                        var saveTimer = Stopwatch.StartNew();
                        DesignAsset approved;
                        if (row.Asset.Extension == ".pdf" && row.Page is int pdfPage)
                        {
                            approved = await store.RegisterExtractedAsync(row.Asset, pdfPage, [], row.CategoryId!.Value,
                                row.Title, row.EntryName!, row.PreparedPng!);
                            if (approved.CategoryId != row.CategoryId || approved.Title != row.Title)
                                approved = await store.SaveReviewAsync(approved.Id, row.Title, row.CategoryId.Value, "", true, null);
                        }
                        else if (row.Page is int page)
                        {
                            await corelGate.WaitAsync();
                            CorelJobResult result;
                            try { result = await worker.ExtractAsync(row.Asset, page, [], "CorelDRAW.Application.27", CancellationToken.None); }
                            finally { corelGate.Release(); }
                            if (!result.Success || result.OutputCdrPath is null || result.OutputPngPath is null)
                                throw new IOException(result.Error ?? "تعذر استخراج الصفحة.");
                            approved = await store.RegisterExtractedAsync(row.Asset, page, [], row.CategoryId!.Value,
                                row.Title, result.OutputCdrPath, result.OutputPngPath);
                            if (approved.CategoryId != row.CategoryId || approved.Title != row.Title)
                                approved = await store.SaveReviewAsync(approved.Id, row.Title, row.CategoryId.Value, "", true, null);
                        }
                        else approved = await store.SaveReviewAsync(row.Asset.Id, row.Title, row.CategoryId!.Value, "", true, row.EntryName);
                        var preparation = saveTimer.Elapsed;
                        var destination = await library.PlaceInCategoryAsync(approved, CancellationToken.None);
                        row.Exported = true;
                        row.SetDetail($"تجهيز واعتماد {preparation.TotalSeconds:0.0} ث · إخراج {(saveTimer.Elapsed - preparation).TotalSeconds:0.0} ث · {destination}");
                        log.Add(destination);
                    }
                    catch (Exception error) { row.SetDetail("تعذر الإخراج: " + error.Message); log.Add(row.Label + " · " + error.Message); }
                    status.Text = string.Join(Environment.NewLine, log);
                }
            }
            finally { busy = false; root.IsEnabled = true; }
        };
    }

    private sealed class Row(DesignAsset asset, int? page, BitmapSource? image, int? categoryId, string detail, bool canApprove, string? entryName = null, string? preparedPng = null) : INotifyPropertyChanged
    {
        public DesignAsset Asset { get; } = asset;
        public int? Page { get; } = page;
        public BitmapSource? Image { get; } = image;
        public string? EntryName { get; } = entryName;
        public string? PreparedPng { get; } = preparedPng;
        private int? currentCategory = categoryId;
        private bool categoryEdited;
        public int? CategoryId
        {
            get => currentCategory;
            set { currentCategory = value; categoryEdited = true; PropertyChanged?.Invoke(this, new(nameof(CategoryId))); }
        }
        public string Detail { get; private set; } = detail;
        private readonly string initialDetail = detail;
        public event PropertyChangedEventHandler? PropertyChanged;
        public void SetDetail(string value)
        {
            Detail = value;
            PropertyChanged?.Invoke(this, new(nameof(Detail)));
        }
        public void ApplySuggestion(int? id, string explanation)
        {
            if (Approved || Exported) return;
            if (!categoryEdited && id.HasValue)
            {
                currentCategory = id;
                PropertyChanged?.Invoke(this, new(nameof(CategoryId)));
            }
            SetDetail(explanation + " " + initialDetail);
        }
        public bool CanApprove { get; } = canApprove;
        public bool Approved { get; set; }
        public bool Exported { get; set; }
        public string Label => Asset.OriginalName + (Page is int number ? $" · صفحة {number}" : "");
        public string Title { get; set; } = page is int number ? $"{asset.Title} · صفحة {number}" : asset.Title;
    }
}

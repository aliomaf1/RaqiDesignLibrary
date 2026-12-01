using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.App;

public partial class LibraryWindow : Window
{
    private readonly DesignCatalogStore _store;
    private readonly DesignLibraryService _service;
    private readonly BatchSnapshot? _sourceBatch;
    private readonly ObservableCollection<LibraryAssetRow> _rows = [];
    private readonly ICollectionView _view;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _operation;
    private CancellationTokenSource? _selectionLoad;
    private LibraryAssetRow? _selected;
    private bool _busy;
    private bool _updating;
    private bool _loaded;
    private bool _closeAfterOperation;
    private int _selectionVersion;
    private int _previewVersion;

    public LibraryWindow(string dataRoot, BatchSnapshot? sourceBatch = null)
    {
        _store = new DesignCatalogStore(LocalPathPolicy.EnsureLocalDirectory(dataRoot, false));
        _service = new DesignLibraryService(_store);
        _sourceBatch = sourceBatch;
        InitializeComponent();
        var workArea = SystemParameters.WorkArea;
        Width = Math.Min(1540, workArea.Width - 24);
        Height = Math.Min(950, workArea.Height - 24);
        MinWidth = Math.Min(1060, workArea.Width - 24);
        MinHeight = Math.Min(660, workArea.Height - 24);
        LibraryPathLabel.Text = _store.DataRoot;
        LibraryPathLabel.ToolTip = _store.DataRoot;
        CategoryBox.ItemsSource = DesignCategories.All;
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = MatchesFilter;
        AssetsGrid.ItemsSource = _view;
        SourceBatchLabel.Text = sourceBatch is null ? "لا توجد دفعة حالية. يمكن مراجعة التصاميم المحفوظة في المكتبة."
            : $"دفعة متاحة: {sourceBatch.Manifest.SourceRoot} · {sourceBatch.Files.Count:N0} ملف. الإضافة تسجل المصادر؛ ملفات CDR اليومية تحتاج مراجعة أو استخراجًا مستقلًا.";
        UpdateButtons();
        Closed += (_, _) => { _lifetime.Cancel(); _selectionLoad?.Cancel(); _operation?.Dispose(); _selectionLoad?.Dispose(); _lifetime.Dispose(); };
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        await RunOperationAsync("جارٍ تحميل مكتبة التصاميم…", token => ReloadAssetsAsync(null, token));
    }

    private void OpenExport_Click(object sender, RoutedEventArgs e)
    {
        var path = _selected?.Asset.LastExportDirectory ?? _rows.Select(row => row.Asset.LastExportDirectory)
            .FirstOrDefault(directory => Directory.Exists(directory));
        if (path is null || !Directory.Exists(path))
        {
            OperationStatus.Text = "اختر تصميمًا مصدّرًا أو استخدم «تصدير المحدد» وحدد مجلد الحفظ.";
            return;
        }
        try
        {
            LocalPathPolicy.EnsureLocalDirectory(path);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception error) { ShowError(error); }
    }

    private async void ManageCategories_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        await RunOperationAsync("إدارة التصنيفات", async token =>
        {
            var list = new ComboBox { DisplayMemberPath = nameof(DesignCategory.DisplayName), ItemsSource = await _store.ListCategoriesAsync(token) };
            var name = new TextBox();
            var code = new TextBox { FlowDirection = FlowDirection.LeftToRight };
            var message = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var form = new StackPanel { Margin = new Thickness(20) };
            var dialog = new Window { Title = "إدارة التصنيفات", Owner = this, Width = 540, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, FlowDirection = FlowDirection.RightToLeft, Content = form };
            var create = new Button { Content = "تصنيف جديد" };
            var save = new Button { Content = "حفظ التصنيف" };
            foreach (var element in new UIElement[] { list, create, new TextBlock { Text = "اسم التصنيف" }, name,
                new TextBlock { Text = "الرمز الإنجليزي ثابت بعد الإضافة" }, code, save, message }) form.Children.Add(element);
            list.SelectionChanged += (_, _) =>
            {
                var selected = list.SelectedItem as DesignCategory;
                name.Text = selected?.Name ?? "";
                code.Text = selected?.Code ?? "";
                code.IsReadOnly = selected is not null;
            };
            create.Click += (_, _) => { list.SelectedIndex = -1; name.Clear(); code.Clear(); name.Focus(); };
            var saving = false;
            dialog.Closing += (_, args) => args.Cancel = saving;
            save.Click += async (_, _) =>
            {
                saving = true;
                form.IsEnabled = false;
                try { await _store.SaveCategoryAsync((list.SelectedItem as DesignCategory)?.Id, code.Text, name.Text, token); saving = false; dialog.Close(); }
                catch (Exception error) { message.Text = error.Message; }
                finally { saving = false; form.IsEnabled = true; }
            };
            dialog.ShowDialog();
            await ReloadAssetsAsync(_selected?.Asset.Id, token);
        });
    }

    private bool MatchesFilter(object item)
    {
        if (item is not LibraryAssetRow row) return false;
        var category = CategoriesList.SelectedItem as LibraryCategoryFilter;
        if (category?.Id is -1 && row.Asset.CategoryId is not null) return false;
        if (category?.Id is >= 1 && row.Asset.CategoryId != category.Id) return false;
        var type = (TypeFilterBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (!string.IsNullOrEmpty(type) && !row.Asset.Extension.Equals(type, StringComparison.OrdinalIgnoreCase)) return false;
        var state = (StateFilterBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (state == "approved" && !row.Asset.CanExport) return false;
        if (state == "review" && row.Asset.CanExport) return false;
        if (state == "source" && (row.FileType != "CDR" || row.Asset.IsStandalone)) return false;
        var query = SearchBox.Text.Trim();
        return query.Length == 0 || new[] { row.Code, row.Title, row.CategoryName, row.Asset.Keywords, row.Asset.OriginalName, row.Asset.SourcePath }
            .Any(value => value.Contains(query, StringComparison.OrdinalIgnoreCase)) || row.Asset.PreviousCodes.Any(code => code.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private async Task ReloadAssetsAsync(string? selectedId, CancellationToken token)
    {
        var assets = await _store.ListAsync(token);
        var available = await _store.ListCategoriesAsync(token);
        CategoryBox.ItemsSource = available;
        var selectedType = (TypeFilterBox.SelectedItem as ComboBoxItem)?.Tag as string;
        TypeFilterBox.Items.Clear();
        TypeFilterBox.Items.Add(new ComboBoxItem { Content = "كل الصيغ", Tag = "" });
        foreach (var extension in assets.Select(asset => asset.Extension).Distinct().Order())
            TypeFilterBox.Items.Add(new ComboBoxItem { Content = extension.TrimStart('.').ToUpperInvariant(), Tag = extension });
        TypeFilterBox.SelectedItem = TypeFilterBox.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, selectedType)) ?? TypeFilterBox.Items[0];
        var categoryId = (CategoriesList.SelectedItem as LibraryCategoryFilter)?.Id;
        _updating = true;
        try
        {
            _rows.Clear();
            foreach (var asset in assets.OrderBy(asset => asset.CategoryId ?? int.MaxValue)
                .ThenBy(asset => asset.Sequence ?? int.MaxValue).ThenBy(asset => asset.Title, StringComparer.OrdinalIgnoreCase))
                _rows.Add(new LibraryAssetRow(asset));
            var categories = new List<LibraryCategoryFilter>
            {
                new(null, "كل التصاميم والمصادر", $"{_rows.Count:N0} ملف"),
                new(-1, "غير مصنف", $"{_rows.Count(row => row.Asset.CategoryId is null):N0} ملف")
            };
            categories.AddRange(available.Select(category => new LibraryCategoryFilter(category.Id,
                category.DisplayName, $"{_rows.Count(row => row.Asset.CategoryId == category.Id):N0} تصميم")));
            CategoriesList.ItemsSource = categories;
            CategoriesList.SelectedItem = categories.FirstOrDefault(category => category.Id == categoryId) ?? categories[0];
            _view.Refresh();
            AssetsGrid.SelectedItem = _rows.FirstOrDefault(row => row.Asset.Id == selectedId);
        }
        finally { _updating = false; }
        RefreshCounts();
        await PopulateEditorAsync(AssetsGrid.SelectedItem as LibraryAssetRow);
    }

    private void RefreshCounts()
    {
        if (_view is null) return;
        FilteredCountLabel.Text = $"المعروض: {_view.Cast<object>().Count():N0} من {_rows.Count:N0} · يمكن تحديد عدة تصاميم معتمدة للتصدير.";
        LibraryCountLabel.Text = $"{_rows.Count(row => row.Asset.CanExport):N0} معتمد · {_rows.Count(row => !row.Asset.CanExport):N0} للمراجعة";
    }

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (_updating || _view is null) return;
        _view.Refresh(); RefreshCounts();
    }
    private void Filter_SelectionChanged(object sender, SelectionChangedEventArgs e) => Filter_Changed(sender, e);
    private void CategoryFilter_Changed(object sender, SelectionChangedEventArgs e) => Filter_Changed(sender, e);

    private async void AssetsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating) return;
        await PopulateEditorAsync(AssetsGrid.SelectedItem as LibraryAssetRow);
    }

    private async Task PopulateEditorAsync(LibraryAssetRow? row)
    {
        _selected = row;
        _selectionLoad?.Cancel();
        _selectionLoad?.Dispose();
        _selectionLoad = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = _selectionLoad.Token;
        var version = ++_selectionVersion;
        _updating = true;
        try
        {
            SelectedImage.Source = null;
            TitleBox.Text = row?.Asset.Title ?? "";
            KeywordsBox.Text = row?.Asset.Keywords ?? "";
            CategoryBox.SelectedValue = row?.Asset.CategoryId ?? (row is null ? null : DesignCategorySuggester.Suggest(row.Asset.Title)?.Id);
            StandaloneCheck.IsChecked = row?.Asset.IsStandalone == true;
            SelectionCodeLabel.Text = row?.Asset.Code ?? (row is null ? "حدد تصميمًا من المكتبة" : "يُخصص الكود بعد التصنيف والاعتماد");
            SelectionStateLabel.Text = row?.StateText ?? "";
            SelectionPathLabel.Text = row is null ? "" : $"المصدر: {row.Asset.SourcePath}\nملف التصميم: {row.Asset.DesignPath}";
            PreviewChoicePanel.Visibility = Visibility.Collapsed;
            PreviewChoiceBox.ItemsSource = null;
            ReviewNoteLabel.Text = row?.Asset.LastError ?? (row?.Asset.IsExtracted == true
                ? $"تصميم مستقل مستخرج من الصفحة {row.Asset.SourcePage}. راجع الصورة والاسم والتصنيف."
                : "أكد أن الملف يمثل تصميمًا واحدًا. ملفات CDR اليومية تحتاج استخراج صفحة أو عناصر محددة أولًا.");
        }
        finally { _updating = false; }
        UpdateButtons();
        if (row is null) return;
        try
        {
            var storedImage = await Task.Run(() => LibraryImageLoader.TryLoad(row.Asset.ThumbnailPath), token);
            if (version != _selectionVersion) return;
            SelectedImage.Source = storedImage;
            if (row.FileType == "CDR" && !row.Asset.IsExtracted)
            {
                var entries = await CdrPreviewReader.ListEntriesAsync(DesignPath(row.Asset), token);
                if (version != _selectionVersion) return;
                _updating = true;
                PreviewChoiceBox.ItemsSource = entries;
                PreviewChoiceBox.SelectedItem = entries.FirstOrDefault(entry => entry.EntryName == row.Asset.PreviewEntryName) ?? entries.FirstOrDefault();
                PreviewChoicePanel.Visibility = entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                _updating = false;
                await LoadChosenPreviewAsync(row, token);
                if (entries.Count == 0) ReviewNoteLabel.Text = "لا توجد صورة مضمنة متاحة. استخدم قراءة صفحات CDR لاستخراج تصميم مع صورة جديدة.";
            }
            else if (storedImage is null)
            {
                var path = await _service.EnsureThumbnailAsync(row.Asset, token);
                if (version != _selectionVersion) return;
                row.RefreshThumbnail(path);
                SelectedImage.Source = await Task.Run(() => LibraryImageLoader.TryLoad(path), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { if (version == _selectionVersion) ReviewNoteLabel.Text = "تعذرت المعاينة: " + error.Message; }
        finally { _updating = false; if (version == _selectionVersion) UpdateButtons(); }
    }

    private static string DesignPath(DesignAsset asset) => string.IsNullOrWhiteSpace(asset.DesignPath) ? asset.SourcePath : asset.DesignPath;

    private async void PreviewChoice_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || _selected is null || _selectionLoad is null) return;
        try { await LoadChosenPreviewAsync(_selected, _selectionLoad.Token); }
        catch (OperationCanceledException) { }
        catch (Exception error) { ReviewNoteLabel.Text = "تعذرت قراءة الصورة المختارة: " + error.Message; }
        UpdateButtons();
    }

    private async Task LoadChosenPreviewAsync(LibraryAssetRow row, CancellationToken token)
    {
        if (PreviewChoiceBox.SelectedItem is not CdrPreviewEntry entry) return;
        var version = ++_previewVersion;
        var image = await CdrPreviewReader.LoadImageAsync(DesignPath(row.Asset), entry.EntryName, token);
        if (_selected == row && version == _previewVersion) SelectedImage.Source = image;
    }

    private void Editor_Changed(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        UpdateButtons();
    }
    private void Editor_SelectionChanged(object sender, SelectionChangedEventArgs e) => Editor_Changed(sender, e);

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        if (_sourceBatch is null) return;
        await RunOperationAsync("جارٍ إضافة مصادر الدفعة إلى المكتبة…", async token =>
        {
            await _store.ImportAsync(_sourceBatch, token);
            await ReloadAssetsAsync(_selected?.Asset.Id, token);
            OperationStatus.Text = "أضيفت مصادر الدفعة. اختر تصميمًا للمراجعة؛ مصادر CDR لا تُصدّر قبل تأكيد استقلال التصميم أو استخراجه.";
        });
    }

    private async void Reload_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync("جارٍ تحديث المكتبة…", token => ReloadAssetsAsync(_selected?.Asset.Id, token));

    private async void Save_Click(object sender, RoutedEventArgs e) => await SaveReviewAsync(approve: false);
    private async void Approve_Click(object sender, RoutedEventArgs e) => await SaveReviewAsync(approve: true);

    private async Task SaveReviewAsync(bool approve)
    {
        if (_selected is null || CategoryBox.SelectedItem is not DesignCategory category) return;
        var asset = _selected.Asset;
        var title = TitleBox.Text.Trim();
        var keywords = KeywordsBox.Text.Trim();
        var entry = (PreviewChoiceBox.SelectedItem as CdrPreviewEntry)?.EntryName ?? asset.PreviewEntryName;
        if (approve && StandaloneCheck.IsChecked != true) return;
        await RunOperationAsync(approve ? "جارٍ اعتماد التصميم…" : "جارٍ حفظ بيانات التصميم…", async token =>
        {
            var saved = await _store.SaveReviewAsync(asset.Id, title, category.Id, keywords,
                approve || asset.IsStandalone, entry, token);
            await ReloadAssetsAsync(asset.Id, token);
            if (approve && _selected is not null)
            {
                try
                {
                    var thumbnail = await _service.EnsureThumbnailAsync(_selected.Asset, token);
                    _selected.RefreshThumbnail(thumbnail);
                    SelectedImage.Source = await Task.Run(() => LibraryImageLoader.TryLoad(thumbnail), token);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error) { ReviewNoteLabel.Text = "حُفظ الاعتماد، وتعذر إنشاء PNG: " + error.Message; }
            }
            if (approve)
            {
                try
                {
                    var path = await _service.PlaceInCategoryAsync(saved, token);
                    await ReloadAssetsAsync(saved.Id, token);
                    OperationStatus.Text = "حُفظ التصميم وPNG في " + path;
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    OperationStatus.Text = "حُفظ التصنيف، وتعذر إخراج الملف: " + error.Message;
                    ShowReport("تعذر الحفظ داخل مجلد التصنيف", error.Message);
                }
            }
            else OperationStatus.Text = "حُفظ الاسم والتصنيف والكلمات.";
        });
    }

    private async void Thumbnails_Click(object sender, RoutedEventArgs e)
    {
        var targets = _view.Cast<LibraryAssetRow>().Select(row => row.Asset).ToArray();
        await RunOperationAsync("جارٍ إنشاء الصور المصغرة…", async token =>
        {
            var completed = 0;
            var failures = new List<string>();
            foreach (var asset in targets)
            {
                token.ThrowIfCancellationRequested();
                OperationStatus.Text = $"إنشاء صورة {completed + failures.Count + 1:N0} من {targets.Length:N0} · {asset.Title}";
                try { await _service.EnsureThumbnailAsync(asset, token); completed++; }
                catch (OperationCanceledException) { throw; }
                catch (Exception error) { failures.Add($"{asset.OriginalName}: {error.Message}"); }
            }
            await ReloadAssetsAsync(_selected?.Asset.Id, token);
            OperationStatus.Text = $"أُنشئت {completed:N0} صورة مصغرة · تعذر {failures.Count:N0}.";
            if (failures.Count > 0) ShowReport("نتيجة إنشاء المعاينات", string.Join(Environment.NewLine + Environment.NewLine, failures));
        });
    }

    private async void FinalExport_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var designs = _rows.Select(row => row.Asset).Where(asset =>
            asset.CanExport && PrimaryDesignFormats.Includes(asset.Extension)).ToArray();
        if (designs.Length == 0)
        {
            MessageBox.Show(this, "اعتمد تصنيف تصميم CDR أو PLT أولًا. ملف CDR الذي يضم عدة تصاميم يحتاج استخراج التصميم المطلوب.", "الفرز النهائي");
            return;
        }
        var picker = new OpenFolderDialog { Title = "اختر مكان إنشاء مجلد الفرز النهائي" };
        if (picker.ShowDialog(this) != true) return;
        await RunOperationAsync("جارٍ إنشاء ملفات الفرز النهائي…", async token =>
        {
            var root = Path.Combine(picker.FolderName, "الفرز النهائي", DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6]);
            LocalPathPolicy.EnsureLocalDirectory(root, false);
            Directory.CreateDirectory(root);
            var report = new List<string> { root };
            var count = 0;
            foreach (var asset in designs)
            {
                token.ThrowIfCancellationRequested();
                OperationStatus.Text = $"جارٍ إخراج {asset.Code}";
                try
                {
                    var path = await _service.ExportAsync(asset, root, token, requirePreview: true);
                    report.Add($"{asset.Code} · {Path.GetRelativePath(root, path)}");
                    count++;
                }
                catch (Exception error) when (error is not OperationCanceledException)
                { report.Add($"تعذر إخراج {asset.Code} · {error.Message}"); }
            }
            var pending = _rows.Count(row => !row.Asset.CanExport && PrimaryDesignFormats.Includes(row.Asset.Extension));
            report.Insert(1, $"تم إخراج {count} من {designs.Length} تصميمًا معتمدًا مع PNG. قيد المراجعة: {pending}.");
            await File.WriteAllLinesAsync(Path.Combine(root, "تقرير الفرز.txt"), report, token);
            await ReloadAssetsAsync(_selected?.Asset.Id, token);
            OperationStatus.Text = $"الفرز النهائي · {count} تصميم · {root}";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(root) { UseShellExecute = true });
            ShowReport("نتيجة الفرز النهائي", string.Join(Environment.NewLine, report));
        });
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var selected = AssetsGrid.SelectedItems.OfType<LibraryAssetRow>().Select(row => row.Asset).ToArray();
        if (selected.Length == 0 || selected.Any(asset => !asset.CanExport)) return;
        var picker = new OpenFolderDialog { Title = "اختر المجلد الرئيسي لحفظ التصاميم ومعاينات PNG المتاحة" };
        if (Directory.Exists(_selected?.Asset.LastExportDirectory)) picker.InitialDirectory = _selected!.Asset.LastExportDirectory!;
        if (picker.ShowDialog(this) != true) return;
        var output = picker.FolderName;
        await RunOperationAsync("جارٍ تصدير التصاميم المحددة…", async token =>
        {
            var results = new List<string>();
            var count = 0;
            foreach (var asset in selected)
            {
                token.ThrowIfCancellationRequested();
                OperationStatus.Text = $"تصدير {asset.Code} · {asset.Title}";
                try { var folder = await _service.ExportAsync(asset, output, token); results.Add($"✓ {asset.Code}: {folder}"); count++; }
                catch (OperationCanceledException) { throw; }
                catch (Exception error) { results.Add($"تعذر {asset.Code}: {error.Message}"); }
            }
            await ReloadAssetsAsync(_selected?.Asset.Id, token);
            OperationStatus.Text = $"صُدّر {count:N0} من {selected.Length:N0} تصميم. تفاصيل الملفات والمعاينات في التقرير.";
            ShowReport("نتيجة تصدير التصاميم", string.Join(Environment.NewLine + Environment.NewLine, results));
        });
    }

    private async void Excel_Click(object sender, RoutedEventArgs e)
    {
        var picker = new SaveFileDialog { Title = "حفظ فهرس مكتبة التصاميم", FileName = $"RaqiDesignLibrary-{DateTime.Now:yyyyMMdd-HHmm}.xlsx", Filter = "Excel Workbook (*.xlsx)|*.xlsx", DefaultExt = ".xlsx", AddExtension = true };
        if (picker.ShowDialog(this) != true) return;
        var assets = _rows.Select(row => row.Asset).ToArray();
        await RunOperationAsync("جارٍ إنشاء فهرس Excel…", async token =>
        {
            await _service.ExportExcelAsync(picker.FileName, assets, token);
            OperationStatus.Text = $"حُفظ فهرس Excel: {picker.FileName}";
        });
    }

    private async void References_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        await RunOperationAsync("المراجع البصرية", async token =>
        {
            var categories = await _store.ListCategoriesAsync(token);
            var references = new ReferenceLibrary(_store.DataRoot);
            var asset = _selected?.Asset;
            var category = new ComboBox { ItemsSource = categories, DisplayMemberPath = nameof(DesignCategory.DisplayName),
                SelectedItem = categories.FirstOrDefault(item => item.Id == asset?.CategoryId) };
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var list = new ListBox { Height = 240 };
            var images = new Button { Content = "إضافة صور من الجهاز" };
            var approved = new Button { Content = "إضافة التصميم المعتمد المحدد كمرجع", IsEnabled = asset?.CanExport == true };
            var panel = new StackPanel { Margin = new Thickness(18) };
            foreach (var child in new UIElement[] { new TextBlock { Text = "اختر التصنيف المرجعي" }, category, images, approved,
                new TextBlock { Text = "المراجع المسجلة" }, list, status }) panel.Children.Add(child);
            var dialog = new Window { Title = "المكتبة المرجعية البصرية", Owner = this, Width = 580,
                SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                FlowDirection = FlowDirection.RightToLeft, Content = panel };
            void Refresh() => list.ItemsSource = references.Load().OrderBy(item => item.CategoryId).Select(entry =>
                (categories.FirstOrDefault(item => item.Id == entry.CategoryId)?.Name ?? entry.CategoryId.ToString()) + " · " + entry.Name).ToArray();
            var saving = false;
            dialog.Closing += (_, args) => args.Cancel = saving;
            async Task AddAsync(IEnumerable<string> paths, int categoryId)
            {
                var messages = new List<string>();
                foreach (var path in paths)
                {
                    try { messages.Add(Path.GetFileName(path) + (await references.AddAsync(path, categoryId, token) ? " · أضيف" : " · موجود")); }
                    catch (Exception error) when (error is not OperationCanceledException) { messages.Add(Path.GetFileName(path) + " · " + error.Message); }
                }
                Refresh();
                status.Text = string.Join(Environment.NewLine, messages);
            }
            async Task RunAsync(Func<Task> action)
            {
                saving = true;
                panel.IsEnabled = false;
                try { await action(); }
                catch (Exception error) { status.Text = error.Message; }
                finally { saving = false; panel.IsEnabled = true; }
            }
            images.Click += async (_, _) =>
            {
                if (category.SelectedItem is not DesignCategory selected) { status.Text = "اختر التصنيف أولًا."; return; }
                var picker = new OpenFileDialog { Multiselect = true, Filter = "صور PNG وJPEG وWebP|*.png;*.jpg;*.jpeg;*.webp" };
                if (picker.ShowDialog(dialog) == true)
                    await RunAsync(() => AddAsync(picker.FileNames, selected.Id));
            };
            approved.Click += async (_, _) =>
            {
                if (asset?.CanExport != true || category.SelectedItem is not DesignCategory selected) return;
                await RunAsync(async () =>
                {
                    var preview = await _service.EnsureThumbnailAsync(asset, token);
                    await AddAsync([preview], selected.Id);
                });
            };
            Refresh();
            dialog.ShowDialog();
        });
    }

    private async void AnalyzeContent_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_sourceBatch is null)
        {
            MessageBox.Show(this, "افتح دفعة غير مصنفة من الشاشة الرئيسية أولًا.", "تحليل المحتوى");
            return;
        }
        await RunOperationAsync("جارٍ تجهيز تحليل محتوى الدفعة…", async token =>
        {
            var catalog = await _store.ImportAsync(_sourceBatch, token);
            var hashes = _sourceBatch.Files.Where(file => file.Status == FileStatus.Completed)
                .Select(file => file.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var candidates = catalog.Where(asset => asset.LastExportDirectory is null && !asset.IsExtracted &&
                PrimaryDesignFormats.Includes(asset.Extension) && hashes.Contains(asset.SourceSha256)).ToArray();
            if (candidates.Length == 0)
            {
                OperationStatus.Text = "لا توجد ملفات من الصيغ الخمس الأساسية غير معتمدة في هذه الدفعة.";
                return;
            }
            var review = new ContentReviewWindow(_store) { Owner = this };
            await review.ReviewAsync(candidates, await _store.ListCategoriesAsync(token), token);
            await ReloadAssetsAsync(null, token);
        });
    }

    private async void ReadPages_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null || _selected.FileType != "CDR") return;
        var asset = _selected.Asset;
        var progId = (CorelVersionBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "CorelDRAW.Application.27";
        await RunOperationAsync("جارٍ قراءة صفحات CDR عبر جلسة CorelDRAW مستقلة…", async token =>
        {
            var worker = new CorelWorkerClient(_store.DataRoot);
            var inspected = await worker.InspectAsync(asset, progId, token);
            if (!inspected.Success) throw new IOException(inspected.Error ?? "تعذرت قراءة صفحات CDR.");
            var dialog = new LibraryWindowExtraction(asset, inspected, _store, worker, progId) { Owner = this };
            dialog.ShowDialog();
            await ReloadAssetsAsync(dialog.LastCreatedAssetId ?? asset.Id, token);
            OperationStatus.Text = dialog.HasExtracted ? "أُضيف التصميم المستقل إلى المكتبة. راجع كوده وصورته قبل التصدير." : "أُغلقت مراجعة صفحات CDR.";
        });
    }

    private void ViewDesign_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        try { new DesignPreviewWindow(DesignPath(_selected.Asset)) { Owner = this }.ShowDialog(); }
        catch (Exception error) { ShowError(error); }
    }

    private void UpdateButtons()
    {
        if (ImportButton is null) return;
        var selected = _selected is not null;
        var hasCategoryAndTitle = selected && CategoryBox.SelectedItem is DesignCategory && !string.IsNullOrWhiteSpace(TitleBox.Text);
        var previewReady = _selected?.FileType != "CDR" || _selected.Asset.IsExtracted || PreviewChoiceBox.SelectedItem is CdrPreviewEntry;
        ImportButton.IsEnabled = !_busy && _sourceBatch is not null;
        ReloadButton.IsEnabled = ThumbnailsButton.IsEnabled = ExcelButton.IsEnabled = !_busy;
        FinalExportButton.IsEnabled = !_busy;
        ExportButton.IsEnabled = !_busy && AssetsGrid.SelectedItems.Count > 0 && AssetsGrid.SelectedItems.OfType<LibraryAssetRow>().All(row => row.Asset.CanExport);
        TitleBox.IsEnabled = KeywordsBox.IsEnabled = CategoryBox.IsEnabled = StandaloneCheck.IsEnabled = selected && !_busy;
        SaveButton.IsEnabled = !_busy && hasCategoryAndTitle;
        ApproveButton.IsEnabled = !_busy && hasCategoryAndTitle && StandaloneCheck.IsChecked == true && previewReady;
        ReadPagesButton.IsEnabled = !_busy && _selected?.FileType == "CDR";
        ViewDesignButton.IsEnabled = !_busy && selected;
        CorelVersionBox.IsEnabled = PreviewChoiceBox.IsEnabled = !_busy;
        AssetsGrid.IsEnabled = !_busy;
    }

    private async Task RunOperationAsync(string label, Func<CancellationToken, Task> action)
    {
        if (_busy) return;
        _selectionLoad?.Cancel();
        _busy = true;
        _operation?.Dispose();
        _operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        OperationStatus.Text = label;
        OperationProgress.Visibility = CancelButton.Visibility = Visibility.Visible;
        OperationProgress.IsIndeterminate = true;
        UpdateButtons();
        try { await action(_operation.Token); }
        catch (OperationCanceledException) when (_operation.IsCancellationRequested) { OperationStatus.Text = "توقفت العملية. النتائج التي اكتمل حفظها متاحة في المكتبة."; }
        catch (Exception error) { OperationStatus.Text = "تعذرت العملية: " + error.Message; ShowError(error); }
        finally
        {
            _busy = false;
            OperationProgress.IsIndeterminate = false;
            OperationProgress.Visibility = CancelButton.Visibility = Visibility.Collapsed;
            UpdateButtons();
            if (_closeAfterOperation) Close();
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _operation?.Cancel();
    private void ShowError(Exception error) => MessageBox.Show(this, error.Message, "مكتبة التصاميم", MessageBoxButton.OK, MessageBoxImage.Information);
    private void ShowReport(string title, string report)
    {
        new Window
        {
            Title = title, Owner = this, Width = Math.Min(850, SystemParameters.WorkArea.Width - 40), Height = Math.Min(620, SystemParameters.WorkArea.Height - 40),
            WindowStartupLocation = WindowStartupLocation.CenterOwner, FlowDirection = FlowDirection.RightToLeft,
            Content = new TextBox { Text = report, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(16), Padding = new Thickness(14) }
        }.ShowDialog();
    }
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_busy) return;
        e.Cancel = true;
        _closeAfterOperation = true;
        _operation?.Cancel();
        OperationStatus.Text = "جارٍ إنهاء العملية وحفظ النتائج قبل الإغلاق…";
    }
}




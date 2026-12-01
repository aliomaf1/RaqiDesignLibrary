using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.App;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<FileRow> _files = [];
    private readonly Dictionary<string, FileRow> _filesById = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _refreshTimer;
    private readonly ICollectionView _filesView;
    private IBatchStore? _activeStore;
    private IBatchStore? _listedStore;
    private BatchSnapshot? _snapshot;
    private CancellationTokenSource? _cancellation;
    private bool _busy;
    private bool _running;
    private bool _refreshNeeded;
    private bool _ignoreBatchSelection;
    private bool _closeWhenStopped;

    public MainWindow()
    {
        InitializeComponent();
        var workArea = SystemParameters.WorkArea;
        MinWidth = Math.Min(1000, workArea.Width - 24);
        MinHeight = Math.Min(640, workArea.Height - 24);
        Width = Math.Min(1440, workArea.Width - 24);
        Height = Math.Min(920, workArea.Height - 24);
        _filesView = CollectionViewSource.GetDefaultView(_files);
        _filesView.Filter = MatchesFilter;
        FilesGrid.ItemsSource = _filesView;
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _refreshTimer.Tick += (_, _) => { if (_refreshNeeded) RefreshFilePresentation(); };
        _refreshTimer.Start();
        Closed += (_, _) => { _refreshTimer.Stop(); _cancellation?.Dispose(); };
    }

    private bool MatchesFilter(object item)
    {
        if (item is not FileRow row) return false;
        if (DuplicatesOnlyCheck.IsChecked == true && !row.IsDuplicate) return false;
        var selectedType = (TypeFilterBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (!string.IsNullOrEmpty(selectedType) && !string.Equals(row.FileType, selectedType, StringComparison.OrdinalIgnoreCase)) return false;
        var term = SearchBox.Text.Trim();
        return term.Length == 0 || row.File.RelativePath.Contains(term, StringComparison.OrdinalIgnoreCase)
            || row.File.FullPath.Contains(term, StringComparison.OrdinalIgnoreCase)
            || (row.File.Sha256?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private void BrowseSource_Click(object sender, RoutedEventArgs e)
    {
        var selected = SelectFolder("اختر مجلد دفعة ملفات التصميم", SourcePathBox.Text);
        if (selected is not null) SourcePathBox.Text = selected;
    }

    private void BrowseIndex_Click(object sender, RoutedEventArgs e)
    {
        var selected = SelectFolder("اختر مجلد حفظ الفهرس", IndexPathBox.Text);
        if (selected is not null) IndexPathBox.Text = selected;
    }

    private string? SelectFolder(string title, string path)
    {
        var dialog = new OpenFolderDialog { Title = title, Multiselect = false };
        if (Directory.Exists(path)) dialog.InitialDirectory = path;
        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }

    private IBatchStore CreateStore()
    {
        var path = LocalPathPolicy.EnsureLocalDirectory(IndexPathBox.Text, mustExist: false);
        return new JsonBatchStore(path);
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        SetBusy(true);
        try
        {
            var source = LocalPathPolicy.EnsureLocalDirectory(SourcePathBox.Text);
            var store = CreateStore();
            var snapshot = await store.CreateBatchAsync(source, IncludeSubdirectoriesCheck.IsChecked == true);
            _activeStore = store;
            ApplySnapshot(snapshot);
            await RunBatchAsync();
        }
        catch (Exception ex) { ShowError("تعذر بدء الدفعة", ex); }
        finally { FinishOperation(); }
    }

    private async void Resume_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _snapshot is null || _activeStore is null) return;
        SetBusy(true);
        try { await RunBatchAsync(); }
        catch (Exception ex) { ShowError("تعذر استكمال الدفعة", ex); }
        finally { FinishOperation(); }
    }

    private async Task RunBatchAsync()
    {
        var store = _activeStore!;
        var batchId = _snapshot!.Manifest.Id;
        SourcePathBox.Text = _snapshot.Manifest.SourceRoot;
        IndexPathBox.Text = store.DataRoot;
        IncludeSubdirectoriesCheck.IsChecked = _snapshot.Manifest.IncludeSubdirectories;
        _running = true;
        _cancellation?.Dispose();
        _cancellation = new CancellationTokenSource();
        PauseButton.IsEnabled = true;
        ActivityLabel.Text = "جارٍ فحص الدفعة…";
        WorkProgressBar.IsIndeterminate = true;
        var progress = new Progress<IndexProgress>(OnIndexProgress);
        var engine = new IndexingEngine(store);
        var snapshot = await Task.Run(() => engine.RunAsync(batchId, progress, _cancellation.Token));
        _running = false;
        ApplySnapshot(snapshot);
        await RefreshBatchListAsync(store, batchId);
        if (snapshot.Manifest.Status is BatchStatus.Completed or BatchStatus.CompletedWithErrors)
            await CompleteBatchOutputAsync(store, snapshot, _cancellation.Token);
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (!_running) return;
        PauseButton.IsEnabled = false;
        ActivityLabel.Text = "جارٍ حفظ التقدم والإيقاف…";
        StatusLabel.Text = "انتظر اكتمال حفظ التقدم قبل إغلاق البرنامج.";
        _cancellation?.Cancel();
    }

    private void OnIndexProgress(IndexProgress progress)
    {
        if (!_running) return;
        if (progress.File is not null)
        {
            if (_filesById.TryGetValue(progress.File.Id, out var row)) row.Update(progress.File);
            else
            {
                row = new FileRow(progress.File);
                _filesById.Add(progress.File.Id, row);
                _files.Add(row);
            }
        }
        TotalCountLabel.Text = progress.TotalFiles.ToString("N0");
        CompletedCountLabel.Text = Math.Max(0, progress.ProcessedFiles - progress.ErrorFiles).ToString("N0");
        ErrorCountLabel.Text = progress.ErrorFiles.ToString("N0");
        ActivityLabel.Text = progress.Message;
        ActivityLabel.ToolTip = progress.CurrentPath;
        WorkProgressBar.IsIndeterminate = progress.Stage == IndexStage.Discovering;
        if (!WorkProgressBar.IsIndeterminate)
            WorkProgressBar.Value = progress.TotalFiles == 0 ? 0 : Math.Clamp(100.0 * progress.ProcessedFiles / progress.TotalFiles, 0, 100);
        StatusLabel.Text = progress.Stage == IndexStage.Discovering
            ? $"اكتشاف الملفات · {progress.TotalFiles:N0} ملف"
            : $"فحص {progress.ProcessedFiles:N0} من {progress.TotalFiles:N0} · {DisplayFormatting.Bytes(progress.ProcessedBytes)} من {DisplayFormatting.Bytes(progress.TotalBytes)}";
        _refreshNeeded = true;
    }

    private async void RefreshBatches_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        SetBusy(true);
        try
        {
            var store = CreateStore();
            var selectedId = SameDataRoot(_listedStore, store) ? (BatchesList.SelectedItem as BatchRow)?.Manifest.Id : null;
            if (selectedId is null && SameDataRoot(_activeStore, store)) selectedId = _snapshot?.Manifest.Id;
            var selected = await RefreshBatchListAsync(store, selectedId);
            if (selected is not null)
            {
                await OpenBatchAsync(store, selected.Manifest.Id);
                StatusLabel.Text = $"تم فتح الدفعة · {_files.Count:N0} ملف · {BatchesList.Items.Count:N0} دفعة محفوظة في الفهرس.";
            }
            else
            {
                ClearBatchPresentation();
                StatusLabel.Text = "لا توجد دفعات محفوظة في مجلد الفهرس المحدد. تحقق من اختيار مجلد الفهرس المستخدم سابقًا.";
            }
        }
        catch (Exception ex) { ShowError("تعذرت قراءة الفهرس", ex); }
        finally { FinishOperation(); }
    }

    private static bool SameDataRoot(IBatchStore? left, IBatchStore right) => left is not null
        && string.Equals(Path.TrimEndingDirectorySeparator(left.DataRoot), Path.TrimEndingDirectorySeparator(right.DataRoot), StringComparison.OrdinalIgnoreCase);

    private async Task<BatchRow?> RefreshBatchListAsync(IBatchStore store, string? selectedId = null)
    {
        var manifests = await Task.Run(() => store.ListBatchesAsync());
        _ignoreBatchSelection = true;
        try
        {
            _listedStore = store;
            var rows = manifests.OrderByDescending(item => item.CreatedUtc).Select(item => new BatchRow(item)).ToArray();
            BatchesList.ItemsSource = rows;
            var selected = rows.FirstOrDefault(item => item.Manifest.Id == selectedId) ?? rows.FirstOrDefault();
            BatchesList.SelectedItem = selected;
            return selected;
        }
        finally { _ignoreBatchSelection = false; }
    }

    private async void BatchesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ignoreBatchSelection || _busy || _listedStore is null || BatchesList.SelectedItem is not BatchRow row) return;
        SetBusy(true);
        try
        {
            await OpenBatchAsync(_listedStore, row.Manifest.Id);
        }
        catch (Exception ex) { ShowError("تعذرت قراءة الدفعة", ex); }
        finally { FinishOperation(); }
    }

    private async void BatchesList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_busy || _listedStore is null || BatchesList.SelectedItem is not BatchRow row) return;
        SetBusy(true);
        try { await OpenBatchAsync(_listedStore, row.Manifest.Id); }
        catch (Exception ex) { ShowError("تعذرت قراءة الدفعة", ex); }
        finally { FinishOperation(); }
    }

    private async Task OpenBatchAsync(IBatchStore store, string batchId)
    {
        var snapshot = await Task.Run(() => store.LoadBatchAsync(batchId));
        _activeStore = store;
        ApplySnapshot(snapshot);
    }

    private void ClearBatchPresentation()
    {
        _snapshot = null;
        _activeStore = null;
        _files.Clear();
        _filesById.Clear();
        TotalCountLabel.Text = CompletedCountLabel.Text = DuplicateCountLabel.Text = ErrorCountLabel.Text = "0";
        BatchTitleLabel.Text = "ملفات المكتبة";
        BatchSubtitleLabel.Text = "اختر دفعة محفوظة أو ابدأ دفعة جديدة لعرض ملفات التصميم.";
        ActivityLabel.Text = "لا توجد دفعة مفتوحة";
        WorkProgressBar.Value = 0;
        RefreshFilePresentation();
        UpdateButtons();
    }

    private void ApplySnapshot(BatchSnapshot snapshot)
    {
        _snapshot = snapshot;
        _files.Clear();
        _filesById.Clear();
        foreach (var file in snapshot.Files.OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            var row = new FileRow(file);
            _filesById[file.Id] = row;
            _files.Add(row);
        }
        SourcePathBox.Text = snapshot.Manifest.SourceRoot;
        IncludeSubdirectoriesCheck.IsChecked = snapshot.Manifest.IncludeSubdirectories;
        var title = Path.GetFileName(snapshot.Manifest.SourceRoot.TrimEnd('\\'));
        BatchTitleLabel.Text = string.IsNullOrEmpty(title) ? snapshot.Manifest.SourceRoot : title;
        BatchSubtitleLabel.Text = $"{snapshot.Manifest.CreatedUtc.ToLocalTime():yyyy/MM/dd HH:mm} · {DisplayFormatting.BatchStatusText(snapshot.Manifest.Status)}";
        BatchSubtitleLabel.ToolTip = $"معرّف الدفعة: {snapshot.Manifest.Id}";
        TotalCountLabel.Text = snapshot.Files.Count.ToString("N0");
        CompletedCountLabel.Text = snapshot.Files.Count(file => file.Status == FileStatus.Completed).ToString("N0");
        ErrorCountLabel.Text = (snapshot.Files.Count(file => file.Status is FileStatus.Failed or FileStatus.Missing) + snapshot.Manifest.ScanIssues.Count).ToString("N0");
        WorkProgressBar.IsIndeterminate = false;
        var processed = snapshot.Files.Count(file => file.Status != FileStatus.Pending);
        WorkProgressBar.Value = snapshot.Files.Count == 0 ? 0 : 100.0 * processed / snapshot.Files.Count;
        ActivityLabel.Text = DisplayFormatting.BatchStatusText(snapshot.Manifest.Status);
        ActivityLabel.ToolTip = snapshot.Manifest.LastError;
        StatusLabel.Text = snapshot.Manifest.Status switch
        {
            BatchStatus.Completed => "اكتملت الفهرسة وحُفظت النتائج.",
            BatchStatus.CompletedWithErrors => "اكتملت الدفعة مع مشكلات. راجع الملفات وتفاصيل الدفعة.",
            BatchStatus.Paused => "حُفظ التقدم. اضغط «استكمال الدفعة» للمتابعة.",
            BatchStatus.Running => "الدفعة لم تنتهِ في التشغيل السابق. يمكن استكمالها.",
            BatchStatus.Failed => snapshot.Manifest.LastError ?? "تعذر إكمال الدفعة. راجع التفاصيل ثم أعد الاستكمال.",
            _ => "الدفعة جاهزة."
        };
        RefreshFilePresentation();
        UpdateButtons();
    }

    private void RefreshFilePresentation()
    {
        _refreshNeeded = false;
        var groups = DuplicateFinder.Find(_files.Select(row => row.File));
        var hashes = groups.Select(group => group.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in _files)
            row.SetDuplicate(row.File.Status == FileStatus.Completed && row.File.Sha256 is not null && hashes.Contains(row.File.Sha256) ? row.File.Sha256 : null);
        DuplicateCountLabel.Text = groups.Sum(group => group.Files.Count).ToString("N0");
        DuplicateCountLabel.ToolTip = $"{groups.Count:N0} مجموعة تطابق. تعتمد النتيجة على SHA-256 لمحتوى الملف، ولا تقيس التشابه البصري.";
        TypeCountLabel.Text = $"CDR: {_files.Count(row => row.FileType == "CDR"):N0} · PLT: {_files.Count(row => row.FileType == "PLT"):N0}";
        IgnoredCountLabel.Text = $"متجاهلة: {_snapshot?.Manifest.IgnoredFiles ?? 0:N0} · احتياطية: {_snapshot?.Manifest.IgnoredBackups ?? 0:N0}";
        IgnoredCountLabel.ToolTip = "ملفات بامتدادات أخرى ونسخ احتياطية استُبعدت أثناء آخر فحص. لا يشملها جدول التصاميم.";
        _filesView.Refresh();
        EmptyState.Visibility = _filesView.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        EmptyStateLabel.Text = _files.Count == 0 ? "لا توجد ملفات CDR أو PLT معروضة في الدفعة الحالية." : "لا توجد ملفات تطابق البحث أو الفلتر المحدد.";
        ShowSelectedFile();
    }

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (_filesView is null) return;
        _filesView.Refresh();
        EmptyState.Visibility = _filesView.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        EmptyStateLabel.Text = _files.Count == 0 ? "لا توجد ملفات CDR أو PLT معروضة في الدفعة الحالية." : "لا توجد ملفات تطابق البحث أو الفلتر المحدد.";
    }

    private void TypeFilter_SelectionChanged(object sender, SelectionChangedEventArgs e) => Filter_Changed(sender, e);

    private void FilesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowSelectedFile();

    private void ShowSelectedFile()
    {
        if (FilesGrid.SelectedItem is not FileRow row)
        {
            SelectedPathLabel.Text = "حدد ملفًا لعرض مساره وتفاصيل الفحص.";
            SelectedPathLabel.ToolTip = null;
            SelectedDetailLabel.Text = "";
            SelectedHashLabel.Text = "";
            RevealButton.IsEnabled = false;
            PreviewDesignButton.IsEnabled = false;
            return;
        }
        SelectedPathLabel.Text = row.File.FullPath;
        SelectedPathLabel.ToolTip = row.File.FullPath;
        SelectedDetailLabel.Text = row.File.Error ?? (row.IsDuplicate ? $"ينتمي إلى مجموعة متطابقة: {row.DuplicateGroupText}" : row.StatusText);
        SelectedHashLabel.Text = row.File.Sha256 is null ? "" : $"SHA-256: {row.File.Sha256}";
        RevealButton.IsEnabled = true;
        PreviewDesignButton.IsEnabled = !_busy;
    }

    private void PreviewDesign_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || FilesGrid.SelectedItem is not FileRow row) return;
        try
        {
            if (!File.Exists(row.File.FullPath)) throw new FileNotFoundException("الملف غير موجود في مساره المسجل.");
            new DesignPreviewWindow(row.File.FullPath) { Owner = this }.ShowDialog();
        }
        catch (Exception ex) { ShowError("تعذرت معاينة التصميم", ex); }
    }

    private void Reveal_Click(object sender, RoutedEventArgs e)
    {
        if (FilesGrid.SelectedItem is not FileRow row) return;
        try
        {
            if (!File.Exists(row.File.FullPath)) throw new FileNotFoundException("الملف غير موجود في مساره المسجل.");
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{row.File.FullPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { ShowError("تعذر إظهار الملف", ex); }
    }

    private async Task CompleteBatchOutputAsync(IBatchStore store, BatchSnapshot snapshot, CancellationToken token)
    {
        var catalog = new DesignCatalogStore(store.DataRoot);
        await catalog.ImportAsync(snapshot, token);
        var files = snapshot.Files.Where(file => file.Status == FileStatus.Completed &&
            PrimaryDesignFormats.Includes(Path.GetExtension(file.FullPath))).ToArray();
        if (files.Length == 0)
        {
            StatusLabel.Text = "أضيفت الدفعة إلى المكتبة. لا توجد ملفات من الصيغ الخمس الأساسية للإخراج.";
            return;
        }
        var root = Path.Combine(store.DataRoot, "الفرز النهائي", snapshot.Manifest.Id[..8]);
        LocalPathPolicy.EnsureLocalDirectory(root, false);
        Directory.CreateDirectory(root);
        var report = new List<string>();
        var success = 0;
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            StatusLabel.Text = $"إخراج {success} من {files.Length} · {Path.GetFileName(file.FullPath)}";
            try
            {
                var typeFolder = Path.Combine(root, Path.GetExtension(file.FullPath).TrimStart('.').ToUpperInvariant());
                LocalPathPolicy.EnsureLocalDirectory(typeFolder, false);
                Directory.CreateDirectory(typeFolder);
                var output = await BatchFolderExport.WriteAsync(file, typeFolder, token);
                report.Add(Path.GetRelativePath(root, output));
                success++;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                report.Add($"تعذر إخراج {file.RelativePath}: {error.Message}");
            }
        }
        report.Insert(0, $"نسخ كاملة من الدفعة مع PNG. اكتمل {success} من {files.Length}.");
        var reportPath = Path.Combine(root, "تقرير الفرز.txt");
        LocalPathPolicy.EnsureNoReparseAncestors(reportPath);
        await File.WriteAllLinesAsync(reportPath, report, token);
        StatusLabel.Text = $"أُخرج {success} من {files.Length} ملفًا مع PNG · {root}";
        StatusLabel.ToolTip = root;
    }

    private void OpenBatchOutput_Click(object sender, RoutedEventArgs e)
    {
        if (_snapshot is null || _activeStore is null) return;
        var root = Path.Combine(_activeStore.DataRoot, "الفرز النهائي", _snapshot.Manifest.Id[..8]);
        if (!Directory.Exists(root))
        {
            MessageBox.Show(this, "يظهر مجلد النتائج بعد اكتمال الدفعة. للدفعات السابقة استخدم «تحديث فهرسة الدفعة».", "نتائج الدفعة");
            return;
        }
        try { Process.Start(new ProcessStartInfo(LocalPathPolicy.EnsureLocalDirectory(root)) { UseShellExecute = true }); }
        catch (Exception error) { ShowError("تعذر فتح المجلد", error); }
    }

    private void OpenLibrary_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        try { new LibraryWindow(_activeStore?.DataRoot ?? CreateStore().DataRoot, _snapshot) { Owner = this }.ShowDialog(); }
        catch (Exception error) { ShowError("تعذر فتح المكتبة", error); }
    }

    private void SortPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _snapshot is null) return;
        var files = _files.Select(row => row.File).ToArray();
        var groups = DuplicateFinder.Find(files);
        var groupedFiles = groups.SelectMany(group => group.Files.Select(file => (file.Id, Group: group)))
            .ToDictionary(item => item.Id, item => item.Group, StringComparer.OrdinalIgnoreCase);
        var previewRows = files.OrderBy(file => Path.GetExtension(file.FullPath), StringComparer.OrdinalIgnoreCase)
            .ThenBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(file =>
            {
                var type = Path.GetExtension(file.FullPath).TrimStart('.').ToUpperInvariant();
                var row = new FileRow(file);
                groupedFiles.TryGetValue(file.Id, out var group);
                var extra = group is not null && !string.Equals(group.Files[0].Id, file.Id, StringComparison.OrdinalIgnoreCase);
                var needsReview = file.Status != FileStatus.Completed;
                var duplicateState = needsReview ? "تحتاج مراجعة" : group is null ? "ملف منفرد" : extra ? "نسخة زائدة" : "نسخة مرجعية";
                var name = Path.GetFileNameWithoutExtension(file.FullPath);
                if (name.Length > 70) name = name[..70];
                var suffix = file.Id.Length >= 8 ? file.Id[..8] : file.Id;
                var outputName = $"{name}__{suffix}{Path.GetExtension(file.FullPath).ToLowerInvariant()}";
                var outputFolder = needsReview ? Path.Combine("NeedsReview", type)
                    : extra ? Path.Combine("Duplicates", type) : type;
                var suggestedPath = Path.Combine(outputFolder, outputName);
                return new SortPreviewRow(row.Name, type, file.FullPath, row.StatusText, duplicateState,
                    group?.Sha256[..10] ?? "—", suggestedPath);
            }).ToArray();

        static SortSummaryRow Summary(string label, IEnumerable<IndexedFile> source)
        {
            var rows = source.ToArray();
            var matches = DuplicateFinder.Find(rows);
            return new SortSummaryRow(label, rows.Length, rows.Count(file => file.Status == FileStatus.Completed),
                matches.Count, matches.Sum(group => group.Files.Count - 1), rows.Count(file => file.Status is FileStatus.Failed or FileStatus.Missing));
        }

        var summaryRows = new[]
        {
            Summary("CDR", files.Where(file => Path.GetExtension(file.FullPath).Equals(".cdr", StringComparison.OrdinalIgnoreCase))),
            Summary("PLT", files.Where(file => Path.GetExtension(file.FullPath).Equals(".plt", StringComparison.OrdinalIgnoreCase))),
            Summary("المجموع", files)
        };
        var summaryGrid = CreatePreviewGrid();
        summaryGrid.ItemsSource = summaryRows;
        AddPreviewColumn(summaryGrid, "النوع", nameof(SortSummaryRow.FileType), 100);
        AddPreviewColumn(summaryGrid, "عدد الملفات", nameof(SortSummaryRow.Total), 120);
        AddPreviewColumn(summaryGrid, "اكتمل فحصها", nameof(SortSummaryRow.Completed), 125);
        AddPreviewColumn(summaryGrid, "مجموعات تطابق", nameof(SortSummaryRow.DuplicateGroups), 140);
        AddPreviewColumn(summaryGrid, "نسخ زائدة", nameof(SortSummaryRow.ExtraCopies), 120);
        AddPreviewColumn(summaryGrid, "أخطاء ملفات", nameof(SortSummaryRow.Errors), 120);
        summaryGrid.Height = 168;

        var filesGrid = CreatePreviewGrid();
        filesGrid.ItemsSource = previewRows;
        AddPreviewColumn(filesGrid, "الاسم", nameof(SortPreviewRow.Name), 170);
        AddPreviewColumn(filesGrid, "النوع", nameof(SortPreviewRow.FileType), 60);
        AddPreviewColumn(filesGrid, "الفحص", nameof(SortPreviewRow.StatusText), 100);
        AddPreviewColumn(filesGrid, "نتيجة التطابق", nameof(SortPreviewRow.DuplicateState), 115);
        AddPreviewColumn(filesGrid, "المجموعة", nameof(SortPreviewRow.GroupId), 100);
        AddPreviewColumn(filesGrid, "المسار الحالي", nameof(SortPreviewRow.SourcePath), 280, isPath: true);
        AddPreviewColumn(filesGrid, "المسار المقترح", nameof(SortPreviewRow.SuggestedPath), 360, isPath: true);

        var container = new Grid { Margin = new Thickness(22) };
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        container.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        container.Children.Add(new TextBlock { Text = "معاينة نتائج الفرز", FontSize = 22, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        var explanation = new TextBlock
        {
            Text = "اقتراح تنظيم حسب النوع والتطابق. لا ينشئ هذا العرض مجلدات ولا ينقل أو ينسخ الملفات. النسخ الزائدة = الملفات المتطابقة بعد الاحتفاظ بنسخة مرجعية واحدة لكل مجموعة.",
            TextWrapping = TextWrapping.Wrap, Foreground = (System.Windows.Media.Brush)FindResource("Muted"), Margin = new Thickness(0, 0, 0, 14)
        };
        Grid.SetRow(explanation, 1); container.Children.Add(explanation);
        Grid.SetRow(summaryGrid, 2); container.Children.Add(summaryGrid);
        var ignored = new TextBlock
        {
            Text = $"ملفات أخرى متجاهلة: {_snapshot.Manifest.IgnoredFiles:N0} · نسخ احتياطية مستبعدة: {_snapshot.Manifest.IgnoredBackups:N0} · مشكلات استكشاف المجلدات: {_snapshot.Manifest.ScanIssues.Count:N0}\nهذا الملخص يعرض مسارات نسبية للتوضيح. اختر مجلد الحفظ من مكتبة التصاميم؛ المتعذر فحصه في NeedsReview والنسخ الزائدة في Duplicates. إجمالي التطابق قد يشمل ملفين بامتدادين مختلفين.",
            TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = (System.Windows.Media.Brush)FindResource("Muted"), Margin = new Thickness(0, 12, 0, 12)
        };
        Grid.SetRow(ignored, 3); container.Children.Add(ignored);
        Grid.SetRow(filesGrid, 4); container.Children.Add(filesGrid);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
        var previewButton = new Button { Content = "معاينة التصميم المحدد", IsEnabled = false };
        filesGrid.SelectionChanged += (_, _) => previewButton.IsEnabled = filesGrid.SelectedItem is SortPreviewRow;
        var dialog = new Window
        {
            Title = "معاينة نتائج الفرز — مكتبة راقي", Owner = this,
            Width = Math.Min(1320, SystemParameters.WorkArea.Width - 32),
            Height = Math.Min(820, SystemParameters.WorkArea.Height - 32),
            MinWidth = Math.Min(900, SystemParameters.WorkArea.Width - 32),
            MinHeight = Math.Min(600, SystemParameters.WorkArea.Height - 32),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FlowDirection = FlowDirection.RightToLeft, Content = container
        };
        previewButton.Click += (_, _) =>
        {
            if (filesGrid.SelectedItem is not SortPreviewRow row) return;
            try { new DesignPreviewWindow(row.SourcePath) { Owner = dialog }.ShowDialog(); }
            catch (Exception ex) { ShowError("تعذرت معاينة التصميم", ex); }
        };
        actions.Children.Add(previewButton);
        var closeButton = new Button { Content = "إغلاق المعاينة" };
        closeButton.Click += (_, _) => dialog.Close();
        actions.Children.Add(closeButton);
        Grid.SetRow(actions, 5); container.Children.Add(actions);
        dialog.ShowDialog();
    }

    private static DataGrid CreatePreviewGrid() => new()
    {
        AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, CanUserDeleteRows = false,
        HeadersVisibility = DataGridHeadersVisibility.Column, SelectionMode = DataGridSelectionMode.Single,
        SelectionUnit = DataGridSelectionUnit.FullRow, RowHeight = 38,
        Background = System.Windows.Media.Brushes.White, RowBackground = System.Windows.Media.Brushes.White,
        BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 229, 236)),
        BorderThickness = new Thickness(1), GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
        HorizontalGridLinesBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(238, 242, 245)),
        EnableRowVirtualization = true, EnableColumnVirtualization = true
    };

    private static void AddPreviewColumn(DataGrid grid, string title, string property, double width, bool isPath = false)
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        style.Setters.Add(new Setter(ToolTipProperty, new Binding(property)));
        if (isPath) style.Setters.Add(new Setter(FlowDirectionProperty, FlowDirection.LeftToRight));
        grid.Columns.Add(new DataGridTextColumn { Header = title, Binding = new Binding(property), Width = new DataGridLength(width), ElementStyle = style });
    }

    private void BatchDetails_Click(object sender, RoutedEventArgs e)
    {
        if (_snapshot is null) return;
        var manifest = _snapshot.Manifest;
        var text = new StringBuilder()
            .AppendLine($"الدفعة: {manifest.Id}")
            .AppendLine($"المصدر: {manifest.SourceRoot}")
            .AppendLine($"الفهرس: {_activeStore?.DataRoot}")
            .AppendLine($"الحالة: {DisplayFormatting.BatchStatusText(manifest.Status)}")
            .AppendLine($"المجلدات الفرعية: {(manifest.IncludeSubdirectories ? "مضمنة" : "غير مضمنة")}")
            .AppendLine($"اكتشاف الملفات: {(manifest.DiscoveryComplete ? "مكتمل" : "لم يكتمل")}")
            .AppendLine($"ملفات CDR: {_files.Count(row => row.FileType == "CDR")} · ملفات PLT: {_files.Count(row => row.FileType == "PLT")}")
            .AppendLine($"ملفات أخرى متجاهلة: {manifest.IgnoredFiles} · نسخ احتياطية مستبعدة: {manifest.IgnoredBackups}")
            .AppendLine()
            .AppendLine("التطابق التام يعتمد على SHA-256 والحجم. لا يعني ذلك اكتشاف تصاميم متشابهة بصريًا.")
            .AppendLine("يُعاد اكتشاف الملفات عند الاستكمال. تُستخدم التجزئات المحفوظة عندما يبقى الحجم ووقت التعديل دون تغيير.")
            .AppendLine();
        if (!string.IsNullOrWhiteSpace(manifest.LastError)) text.AppendLine($"خطأ الدفعة: {manifest.LastError}").AppendLine();
        text.AppendLine($"مشكلات استكشاف المجلدات: {manifest.ScanIssues.Count}");
        foreach (var issue in manifest.ScanIssues) text.AppendLine($"• {issue.Path}\n  {issue.Message}");
        var failed = _files.Where(row => row.File.Status is FileStatus.Failed or FileStatus.Missing).ToArray();
        text.AppendLine().AppendLine($"ملفات تحتاج مراجعة: {failed.Length}");
        foreach (var row in failed) text.AppendLine($"• {row.File.FullPath}\n  {row.File.Error ?? row.StatusText}");
        var dialog = new Window
        {
            Title = "تفاصيل الدفعة — مكتبة راقي", Owner = this, Width = 820, Height = 580,
            MinWidth = 520, MinHeight = 360, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FlowDirection = FlowDirection.RightToLeft,
            Content = new TextBox { Text = text.ToString(), IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(16), Padding = new Thickness(14) }
        };
        dialog.ShowDialog();
    }

    private void SetBusy(bool value)
    {
        _busy = value;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        StartButton.IsEnabled = !_busy;
        ResumeButton.IsEnabled = !_busy && _snapshot is not null && _activeStore is not null;
        ResumeButton.Content = _snapshot?.Manifest.Status is BatchStatus.Completed or BatchStatus.CompletedWithErrors ? "تحديث فهرسة الدفعة" : "استكمال الدفعة";
        ResumeButton.ToolTip = "يعيد اكتشاف الملفات ويستكمل فحص الملفات الجديدة أو المتغيرة.";
        PauseButton.IsEnabled = _busy && _running && _cancellation?.IsCancellationRequested == false;
        BrowseSourceButton.IsEnabled = !_busy;
        BrowseIndexButton.IsEnabled = !_busy;
        SourcePathBox.IsReadOnly = _busy;
        IndexPathBox.IsReadOnly = _busy;
        IncludeSubdirectoriesCheck.IsEnabled = !_busy;
        RefreshBatchesButton.IsEnabled = !_busy;
        BatchesList.IsEnabled = !_busy;
        BatchDetailsButton.IsEnabled = _snapshot is not null && !_running;
        SortPreviewButton.IsEnabled = _snapshot is not null && !_busy;
        PreviewDesignButton.IsEnabled = FilesGrid.SelectedItem is FileRow && !_busy;
    }

    private void FinishOperation()
    {
        _running = false;
        WorkProgressBar.IsIndeterminate = false;
        SetBusy(false);
        if (_closeWhenStopped) Close();
    }

    private void ShowError(string heading, Exception exception)
    {
        var message = exception is AggregateException aggregate ? aggregate.GetBaseException().Message : exception.Message;
        if (exception is UnauthorizedAccessException)
            message += $"\n\nيمكن اختيار مجلد قابل للكتابة على C، مثل:\n{Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RaqiDesignLibrary")}";
        ActivityLabel.Text = heading;
        StatusLabel.Text = heading;
        MessageBox.Show(this, message, heading, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_busy) return;
        e.Cancel = true;
        _closeWhenStopped = true;
        _cancellation?.Cancel();
        PauseButton.IsEnabled = false;
        StatusLabel.Text = "جارٍ إيقاف العمل وحفظ التقدم، ثم إغلاق البرنامج…";
    }
}





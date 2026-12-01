using System.IO;
using System.Windows;
using System.Windows.Controls;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.App;

internal sealed class LibraryWindowExtraction : Window
{
    public string? LastCreatedAssetId { get; private set; }
    public bool HasExtracted => LastCreatedAssetId is not null;

    public LibraryWindowExtraction(DesignAsset asset, CorelJobResult result, DesignCatalogStore store, CorelWorkerClient worker, string progId)
    {
        Title = "استخراج تصميم CDR";
        FlowDirection = FlowDirection.RightToLeft;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Width = 780;
        Height = 650;
        var panel = new DockPanel { Margin = new Thickness(20) };
        Content = panel;
        var form = new StackPanel();
        DockPanel.SetDock(form, Dock.Top);
        panel.Children.Add(form);
        var pages = new ComboBox { ItemsSource = result.Pages, DisplayMemberPath = nameof(CorelPageInfo.Name) };
        var categories = new ComboBox { DisplayMemberPath = nameof(DesignCategory.DisplayName) };
        var title = new TextBox { Text = asset.Title };
        var confirm = new CheckBox { Content = "أكدت أن الصفحة أو العناصر المحددة تمثل تصميمًا واحدًا", Margin = new Thickness(0, 8, 0, 8) };
        var button = new Button { Content = "استخراج واعتماد", IsEnabled = false };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var items = new ListBox { SelectionMode = SelectionMode.Extended };
        foreach (var element in new UIElement[] { new TextBlock { Text = "الصفحة" }, pages,
            new TextBlock { Text = "التصنيف" }, categories, new TextBlock { Text = "اسم التصميم" }, title,
            new TextBlock { Text = "حدد العناصر أدناه. ترك القائمة دون تحديد يعني الصفحة كاملة." },
            confirm, button, status }) form.Children.Add(element);
        panel.Children.Add(items);
        pages.SelectionChanged += (_, _) =>
        {
            confirm.IsChecked = false;
            items.ItemsSource = (pages.SelectedItem as CorelPageInfo)?.Shapes.Select(shape =>
                new ShapeRow(shape.Id, $"{shape.Id} · {shape.Name} · {shape.Type} · {shape.Width:N1} × {shape.Height:N1}")).ToArray();
        };
        items.SelectionChanged += (_, _) => confirm.IsChecked = false;
        pages.SelectedIndex = 0;
        confirm.Checked += (_, _) => button.IsEnabled = true;
        confirm.Unchecked += (_, _) => button.IsEnabled = false;
        Loaded += async (_, _) =>
        {
            try
            {
                categories.ItemsSource = await store.ListCategoriesAsync();
                categories.SelectedItem = categories.Items.OfType<DesignCategory>().FirstOrDefault(category =>
                    category.Id == (asset.CategoryId ?? DesignCategorySuggester.Suggest(asset.Title)?.Id));
            }
            catch (Exception error) { status.Text = error.Message; }
        };
        var busy = false;
        Closing += (_, e) => e.Cancel = busy;
        button.Click += async (_, _) =>
        {
            if (pages.SelectedItem is not CorelPageInfo page || categories.SelectedItem is not DesignCategory category
                || string.IsNullOrWhiteSpace(title.Text)) { status.Text = "اختر الصفحة والتصنيف وأدخل اسم التصميم."; return; }
            busy = true;
            panel.IsEnabled = false;
            status.Text = "جارٍ استخراج التصميم…";
            try
            {
                var shapes = items.SelectedItems.Cast<ShapeRow>().Select(item => item.Id).ToArray();
                var extracted = await worker.ExtractAsync(asset, page.Number, shapes, progId, CancellationToken.None);
                if (!extracted.Success || extracted.OutputCdrPath is null || extracted.OutputPngPath is null)
                    throw new IOException(extracted.Error ?? "تعذر استخراج التصميم.");
                var saved = await store.RegisterExtractedAsync(asset, page.Number, shapes, category.Id, title.Text, extracted.OutputCdrPath, extracted.OutputPngPath);
                LastCreatedAssetId = saved.Id;
                busy = false;
                Close();
            }
            catch (Exception error) { status.Text = error.Message; }
            finally { panel.IsEnabled = true; busy = false; }
        };
    }
    private sealed record ShapeRow(int Id, string Label)
    {
        public override string ToString() => Label;
    }
}

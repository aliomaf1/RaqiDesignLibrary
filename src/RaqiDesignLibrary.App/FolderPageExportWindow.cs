using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace RaqiDesignLibrary.App;

internal sealed class FolderPageExportWindow : Window
{
    private readonly TextBox source = new() { FlowDirection = FlowDirection.LeftToRight };
    private readonly TextBox destination = new() { FlowDirection = FlowDirection.LeftToRight };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button start = new() { Content = "استخراج الصفحات والمعاينات" };
    private readonly Button cancel = new() { Content = "إيقاف", IsEnabled = false };
    private readonly Button open = new() { Content = "فتح مجلد النتائج", IsEnabled = false };
    private readonly ProgressBar progress = new() { Height = 5, Visibility = Visibility.Collapsed };
    private CancellationTokenSource? operation;
    private string? output;
    private BitmapSource? customTemplate;

    public FolderPageExportWindow()
    {
        Title = "مكتبة راقي · استخراج الصفحات والمعاينات";
        Width = 740; Height = 475; MinWidth = 530; MinHeight = 395;
        FlowDirection = FlowDirection.RightToLeft;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var panel = new StackPanel { Margin = new Thickness(24) };
        Content = panel;
        panel.Children.Add(new TextBlock { Text = "استخراج الصفحات والمعاينات", FontSize = 24, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = "نسخة بشجرة المجلدات نفسها، مع معاينة WebP بالقالب وتقرير Excel للتصنيف اليدوي.", Margin = new Thickness(0, 5, 0, 14) });
        AddFolder(panel, source, "المجلد المصدر");
        AddFolder(panel, destination, "المجلد الذي تُنشأ داخله النسخة");
        var backgroundActions = new WrapPanel();
        var chooseBackground = new Button { Content = "استبدال الخلفية…" };
        var resetBackground = new Button { Content = "استعادة الخلفية الأصلية", IsEnabled = false };
        var backgroundName = new TextBlock { Text = "الخلفية الأصلية", Margin = new Thickness(8, 4, 8, 0), MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis };
        backgroundActions.Children.Add(chooseBackground);
        backgroundActions.Children.Add(resetBackground);
        backgroundActions.Children.Add(backgroundName);
        panel.Children.Add(backgroundActions);
        chooseBackground.Click += (_, _) =>
        {
            var picker = new OpenFileDialog { Title = "اختر خلفية معاينة WebP", Filter = "صور الخلفيات|*.webp;*.png;*.jpg;*.jpeg" };
            if (picker.ShowDialog(this) != true) return;
            try
            {
                customTemplate = BrandedWebpPreview.LoadCustomTemplate(picker.FileName);
                backgroundName.Text = Path.GetFileName(picker.FileName);
                resetBackground.IsEnabled = true;
            }
            catch (Exception error)
            {
                MessageBox.Show(this, error.Message, "تعذّر فتح الخلفية", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        };
        resetBackground.Click += (_, _) =>
        {
            customTemplate = null;
            backgroundName.Text = "الخلفية الأصلية";
            resetBackground.IsEnabled = false;
        };
        var actions = new WrapPanel { Margin = new Thickness(0, 14, 0, 10) };
        actions.Children.Add(start); actions.Children.Add(cancel); actions.Children.Add(open);
        panel.Children.Add(actions);
        panel.Children.Add(progress);
        panel.Children.Add(status);
        start.Click += async (_, _) => await StartAsync();
        cancel.Click += (_, _) => operation?.Cancel();
        open.Click += (_, _) =>
        {
            if (output is { } directory && Directory.Exists(directory))
                Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        };
        Closing += (_, e) =>
        {
            if (operation is null) return;
            e.Cancel = true;
            status.Text = "جارٍ إيقاف الاستخراج…";
            operation.Cancel();
        };
    }

    private void AddFolder(Panel panel, TextBox field, string label)
    {
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 5) });
        var line = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var browse = new Button { Content = "استعراض…" };
        DockPanel.SetDock(browse, Dock.Left);
        line.Children.Add(browse);
        line.Children.Add(field);
        panel.Children.Add(line);
        browse.Click += (_, _) =>
        {
            if (operation is not null) return;
            var picker = new OpenFolderDialog { Title = label };
            if (Directory.Exists(field.Text)) picker.InitialDirectory = field.Text;
            if (picker.ShowDialog(this) == true) field.Text = picker.FolderName;
        };
    }

    private async Task StartAsync()
    {
        if (operation is not null) return;
        using var token = new CancellationTokenSource();
        operation = token;
        start.IsEnabled = open.IsEnabled = false;
        cancel.IsEnabled = source.IsReadOnly = destination.IsReadOnly = true;
        progress.Visibility = Visibility.Visible;
        progress.IsIndeterminate = true;
        var template = customTemplate;
        var input = source.Text.Trim();
        var parent = destination.Text.Trim();
        var updates = new Progress<string>(file => status.Text = "جارٍ معالجة " + file);
        try
        {
            var result = await Task.Run(() => FolderPageExport.RunAsync(input, parent, updates, token.Token, template));
            output = result.Directory;
            open.IsEnabled = true;
            status.Text = $"أُخرج {result.PagesAndFiles} ملفًا وصفحة. صور WebP {result.WebpCount} · بطاقات التعذر {result.Placeholders} · ملاحظات وأخطاء {result.Errors}.\n{output}";
        }
        catch (OperationCanceledException) { status.Text = "توقفت المعالجة. راجع الملفات التي حُفظت بالفعل في مجلد الوجهة."; }
        catch (Exception error) { status.Text = error.Message; }
        finally
        {
            operation = null;
            progress.IsIndeterminate = false;
            progress.Visibility = Visibility.Collapsed;
            start.IsEnabled = true;
            cancel.IsEnabled = source.IsReadOnly = destination.IsReadOnly = false;
        }
    }
}

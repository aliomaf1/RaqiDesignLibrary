using System.Windows;
using System.Windows.Threading;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Diagnostics only: none of these handlers swallow an exception, so application behavior is unchanged.
        AppLog.Info($"بدء مكتبة راقي للتصاميم {typeof(App).Assembly.GetName().Version}.");
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            AppLog.Error($"خطأ غير معالج (إنهاء={args.IsTerminating}).", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
            AppLog.Error("استثناء مهمة غير مُراقَب.", args.Exception);

        base.OnStartup(e);
        MainWindow = new FolderPageExportWindow();
        MainWindow.Show();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs args)
    {
        AppLog.Error("خطأ غير معالج في واجهة التطبيق.", args.Exception);
        try
        {
            MessageBox.Show("حدث خطأ غير متوقع وسيُغلق البرنامج.\nتفاصيله محفوظة في:\n" + AppLog.LogDirectory,
                "مكتبة راقي للتصاميم", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception) { /* The message must never hide the original failure. */ }
        // args.Handled stays false: the default behavior (close) is kept.
    }
}

using System.Diagnostics;
using System.IO;
using System.Text.Json;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.App;

internal sealed class CorelWorkerClient(string dataRoot)
{
    public Task<CorelJobResult> InspectAsync(DesignAsset asset, string progId, CancellationToken token) =>
        RunAsync(asset, progId, "Inspect", 1, [], token);

    public Task<CorelJobResult> ExtractAsync(DesignAsset asset, int page, IReadOnlyList<int> shapes, string progId, CancellationToken token) =>
        RunAsync(asset, progId, "Extract", page, shapes, token);

    private async Task<CorelJobResult> RunAsync(DesignAsset asset, string progId, string action, int page, IReadOnlyList<int> shapes, CancellationToken token)
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "CorelWorker", "RaqiDesignLibrary.CorelWorker.exe");
        if (!File.Exists(exe)) throw new FileNotFoundException("عامل CorelDRAW غير موجود في حزمة التطبيق.", exe);
        LocalPathPolicy.EnsureNoReparseAncestors(asset.SourcePath);
        WorkMaintenance.SweepOnce(dataRoot);
        var work = Path.Combine(dataRoot, "Work", Guid.NewGuid().ToString("N"));
        LocalPathPolicy.EnsureLocalDirectory(work, false);
        Directory.CreateDirectory(work);
        // A successful job keeps its folder: callers still read the PNG/CDR files it produced.
        // Any other outcome (error, timeout, cancel) releases CorelDRAW and removes the folder with the customer's copy.
        var keepWork = false;
        try
        {
            var source = Path.Combine(work, "source.cdr");
            await using (var input = new FileStream(asset.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            await using (var output = new FileStream(source, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await input.CopyToAsync(output, token);
            if (!string.Equals(await DesignCatalogStore.HashAsync(source, token), asset.SourceSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("تغير المصدر منذ الفهرسة.");
            var request = new CorelJobRequest
            {
                Action = action, SourcePath = source, WorkDirectory = work, ProgId = progId, PageNumber = page,
                ShapeIds = shapes.ToList(), OutputCdrPath = Path.Combine(work, "design.cdr"), OutputPngPath = Path.Combine(work, "preview.png")
            };
            var requestPath = Path.Combine(work, "request.json");
            var responsePath = Path.Combine(work, "response.json");
            await File.WriteAllTextAsync(requestPath, JsonSerializer.Serialize(request), token);
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "--request", requestPath, "--response", responsePath }) start.ArgumentList.Add(arg);
            using var worker = Process.Start(start) ?? throw new IOException("تعذر تشغيل عامل CorelDRAW.");
            // Let the worker finish cleaning up its own session before honoring cancellation.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            try { await worker.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException)
            {
                if (!worker.HasExited) worker.Kill();
                await worker.WaitForExitAsync();
                token.ThrowIfCancellationRequested();
                AppLog.Warn("تجاوز عامل CorelDRAW مهلة 60 ثانية وأُنهي.");
                throw new IOException("تجاوز عامل CorelDRAW مهلة 60 ثانية. ستُجرّب المعاينة المضمّنة إن توفرت.");
            }
            token.ThrowIfCancellationRequested();
            if (!File.Exists(responsePath)) throw new IOException("لم يرجع عامل CorelDRAW نتيجة.");
            var result = JsonSerializer.Deserialize<CorelJobResult>(await File.ReadAllTextAsync(responsePath, token))
                ?? throw new IOException("استجابة عامل CorelDRAW فارغة.");
            File.Delete(source);
            keepWork = result.Success;
            return result;
        }
        finally
        {
            if (!keepWork)
            {

                WorkMaintenance.TryDeleteWorkDirectory(dataRoot, work);
            }
        }
    }
}

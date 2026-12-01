using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.CorelWorker;

/// <summary>Never operates on, closes, or quits a CorelDRAW process present before activation.</summary>
internal sealed class OwnedCorelSession : IDisposable
{
    private readonly object applicationObject;
    private readonly Process process;
    private readonly DateTime processStartUtc;
    private readonly string proofPath;
    private readonly List<object> documents = [];
    private bool disposed;
    private bool mayQuit = true;

    public dynamic Application => applicationObject;
    public int ProcessId => process.Id;
    public string? CleanupWarning { get; private set; }

    private OwnedCorelSession(object application, Process process, DateTime startUtc, string proofPath)
    {
        applicationObject = application;
        this.process = process;
        processStartUtc = startUtc;
        this.proofPath = proofPath;
    }

    public static OwnedCorelSession Create(string workDirectory, string progId)
    {
        var before = new HashSet<int>();
        foreach (var existing in Process.GetProcessesByName("CorelDRW"))
        {
            using (existing) before.Add(existing.Id);
        }
        var activationStart = DateTime.UtcNow;
        var type = Type.GetTypeFromProgID(progId, throwOnError: true)
            ?? throw new InvalidOperationException("CorelDRAW 2026 غير مسجل لأتمتة COM.");
        object? instance = null;
        try
        {
            instance = Activator.CreateInstance(type)
                ?? throw new InvalidOperationException("لم ينشئ CorelDRAW جلسة أتمتة.");
            dynamic application = instance;
            // AppWindow.Handle is documented by Corel. Application.ProcessID is
            // deliberately not assumed to exist in this automation interface.
            var rawHandle = Convert.ToInt64(application.AppWindow.Handle, CultureInfo.InvariantCulture);
            var handle = rawHandle < 0 ? new IntPtr(unchecked((long)(uint)rawHandle)) : new IntPtr(rawHandle);
            if (handle == IntPtr.Zero || GetWindowThreadProcessId(handle, out var pid) == 0 || pid == 0
                || before.Contains(checked((int)pid)))
                throw new InvalidOperationException("أعادت الأتمتة جلسة CorelDRAW قائمة أو تعذر إثبات ملكيتها. لم تُفتح ملفات ولم تُغلق جلسة المستخدم.");
            var process = Process.GetProcessById(checked((int)pid));
            var started = process.StartTime.ToUniversalTime();
            if (!process.ProcessName.Equals("CorelDRW", StringComparison.OrdinalIgnoreCase)
                || started < activationStart.AddSeconds(-1)
                || process.SessionId != Process.GetCurrentProcess().SessionId)
            {
                process.Dispose();
                throw new InvalidOperationException("تعذر إثبات أن عملية CorelDRAW أُنشئت لهذه المهمة. لم تُنفذ المعالجة.");
            }
            // A newly activated process must have no documents before we use it.
            // An unknown startup/user document makes ownership insufficient.
            if (Convert.ToInt32(application.Documents.Count, CultureInfo.InvariantCulture) != 0)
            {
                process.Dispose();
                throw new InvalidOperationException("جلسة CorelDRAW تحتوي مستندًا لم ينشئه العامل؛ لم تُستخدم أو تُغلق.");
            }
            var proofPath = Path.Combine(workDirectory, "owned-corel.json");
            LocalPathPolicy.EnsureNoReparseAncestors(proofPath);
            var proof = new
            {
                OwnedProcessId = process.Id,
                ProcessStartUtcTicks = started.Ticks,
                WorkerProcessId = Environment.ProcessId,
                ProgId = progId,
                CanTerminate = true
            };
            File.WriteAllText(proofPath, JsonSerializer.Serialize(proof, Program.JsonOptions), new UTF8Encoding(false));
            var session = new OwnedCorelSession(instance, process, started, proofPath);
            instance = null;
            // Only change application properties after process ownership is proven.
            session.Application.Visible = false;
            return session;
        }
        finally
        {
            // Releasing an unproven COM reference is safe; calling Quit is not.
            if (instance is not null && Marshal.IsComObject(instance)) Marshal.FinalReleaseComObject(instance);
        }
    }

    public object OpenDocument(string path)
    {
        EnsureOwnedProcess();
        LocalPathPolicy.EnsureNoReparseAncestors(path);
        object document = Application.OpenDocument(path);
        documents.Add(document);
        return document;
    }

    public void CloseDocument(object document)
    {
        if (!documents.Contains(document)) throw new InvalidOperationException("لن يُغلق مستند لا يملكه العامل.");
        EnsureOwnedProcess();
        dynamic ownDocument = document;
        ownDocument.Dirty = false;
        ownDocument.Close();
        documents.Remove(document);
    }

    public void CloseOwnedDocuments()
    {
        if (disposed) return;
        foreach (var document in documents.ToArray().Reverse())
        {
            try { CloseDocument(document); }
            catch (Exception error)
            {
                mayQuit = false;
                CleanupWarning = "تعذر إغلاق مستند العامل بأمان: " + Program.Describe(error);
            }
        }
        try
        {
            EnsureOwnedProcess();
            if (Convert.ToInt32(Application.Documents.Count, CultureInfo.InvariantCulture) != 0)
            {
                mayQuit = false;
                CleanupWarning = "بقي مستند غير مملوك للعامل في جلسة CorelDRAW؛ تُركت الجلسة مفتوحة لحمايته.";
                File.WriteAllText(proofPath, JsonSerializer.Serialize(new
                {
                    OwnedProcessId = ProcessId, ProcessStartUtcTicks = processStartUtc.Ticks,
                    WorkerProcessId = Environment.ProcessId, CanTerminate = false
                }, Program.JsonOptions), new UTF8Encoding(false));
            }
        }
        catch (Exception error)
        {
            mayQuit = false;
            CleanupWarning ??= "تعذر التحقق من الجلسة عند التنظيف: " + Program.Describe(error);
        }
    }

    private void EnsureOwnedProcess()
    {
        process.Refresh();
        if (process.HasExited || process.StartTime.ToUniversalTime() != processStartUtc)
            throw new InvalidOperationException("لم تعد جلسة CorelDRAW المملوكة للعامل متاحة.");
    }

    public void Dispose()
    {
        if (disposed) return;
        CloseOwnedDocuments();
        try
        {
            if (mayQuit)
            {
                EnsureOwnedProcess();
                Application.Quit();
            }
        }
        catch (Exception error) { CleanupWarning ??= "تعذر إنهاء جلسة العامل: " + Program.Describe(error); }
        finally
        {
            disposed = true;
            if (Marshal.IsComObject(applicationObject)) Marshal.FinalReleaseComObject(applicationObject);
            process.Dispose();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}

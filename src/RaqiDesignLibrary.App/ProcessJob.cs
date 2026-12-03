using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using RaqiDesignLibrary.Core;

namespace RaqiDesignLibrary.App;

/// <summary>
/// Windows Job Object for the external converters (Ghostscript, Inkscape, Python for DXF).
/// Limits the memory of the whole process tree and guarantees that every process in it ends
/// when the job is released, including when this application crashes.
/// Fail-open by design: if the job cannot be created the converter still runs exactly as before.
/// </summary>
internal sealed class ProcessJob : IDisposable
{
    private const uint LimitJobMemory = 0x00000200;
    private const uint LimitDieOnUnhandledException = 0x00000400;
    private const uint LimitKillOnJobClose = 0x00002000;
    private const int ExtendedLimitInformation = 9;

    private nint handle;

    private ProcessJob(nint handle) => this.handle = handle;

    public static ProcessJob? TryCreate(long jobMemoryLimitBytes)
    {
        nint created = 0;
        try
        {
            created = CreateJobObjectW(0, null);
            if (created == 0) throw new Win32Exception();
            var limits = new ExtendedLimits { JobMemoryLimit = (nuint)jobMemoryLimitBytes };
            limits.Basic.LimitFlags = LimitJobMemory | LimitKillOnJobClose | LimitDieOnUnhandledException;
            if (!SetInformationJobObject(created, ExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()))
                throw new Win32Exception();
            var job = new ProcessJob(created);
            created = 0;
            return job;
        }
        catch (Exception error) when (error is Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        {
            AppLog.Warn("تعذر إنشاء Job Object لعزل برنامج المعاينة؛ سيعمل بدون حدود ذاكرة.", error);
            return null;
        }
        finally { if (created != 0) CloseHandle(created); }
    }

    public void Assign(Process process)
    {
        try
        {
            if (handle == 0 || process.HasExited) return;
            if (!AssignProcessToJobObject(handle, process.Handle)) throw new Win32Exception();
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            AppLog.Warn("تعذر إدخال عملية المعاينة في Job Object.", error);
        }
    }

    public void Dispose()
    {
        var current = Interlocked.Exchange(ref handle, 0);
        if (current != 0) CloseHandle(current);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BasicLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateJobObjectW(nint attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(nint job, int informationClass, ref ExtendedLimits information, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(nint job, nint process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MCPanel;

// Closing the service's last job handle also releases HTTP.sys listeners
// if the supervisor terminates before it can run OnStop.
internal sealed class ExpressWorkerJob : IDisposable
{
    private readonly SafeFileHandle _handle = CreateJobObject(IntPtr.Zero, null);

    public ExpressWorkerJob()
    {
        const uint killOnJobClose = 0x2000;
        const int extendedLimitInformation = 9;
        var limits = new Limits { Flags = killOnJobClose };
        if (_handle.IsInvalid || !SetInformationJobObject(_handle, extendedLimitInformation,
                ref limits, Marshal.SizeOf(typeof(Limits))))
        {
            var error = new Win32Exception();
            _handle.Dispose();
            throw error;
        }
    }

    internal void Add(Process process)
    {
        if (!AssignProcessToJobObject(_handle, process.Handle)) throw new Win32Exception();
    }

    public void Dispose() => _handle.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct Limits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcesses;
        public UIntPtr Affinity;
        public uint Priority, Scheduling;
        public ulong Reads, Writes, Other, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcess, PeakJob;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref Limits limits, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
}

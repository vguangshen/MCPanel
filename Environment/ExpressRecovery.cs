using System.ComponentModel;
using System.Runtime.InteropServices;
using System.ServiceProcess;

namespace MCPanel;

internal sealed class ExpressRecovery
{
    private readonly WatchdogRecoveryBudget _budget = new();
    private DateTime _next;
    internal bool Paused { get; private set; }
    internal void Pause() => Paused = true;
    internal bool Ready(DateTime now) => !Paused && now >= _next;

    internal bool Schedule(DateTime now)
    {
        var count = _budget.AttemptsInWindow(now);
        if (WatchdogRecoveryBudget.ShouldEscalate(count))
        {
            Paused = true;
            return false;
        }
        _next = now + WatchdogRecoveryBudget.GetDelay(count);
        _budget.Record(now);
        return true;
    }

    // SCM repeats its last action indefinitely. End the list with SC_ACTION_NONE.
    [StructLayout(LayoutKind.Sequential)]
    private struct FailureActions
    {
        internal uint ResetSeconds;
        internal IntPtr RebootMessage, Command;
        internal uint Count;
        internal IntPtr Actions;
    }

    [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", SetLastError = true)]
    private static extern bool ChangeFailureActions(SafeHandle service, uint level, ref FailureActions actions);

    internal static void ConfigureService(string name)
    {
        using var controller = new ServiceController(name);
        using var handle = controller.ServiceHandle;
        var actions = new int[] { 1, 5000, 1, 15000, 1, 30000, 0, 0 };
        var pin = GCHandle.Alloc(actions, GCHandleType.Pinned);
        try
        {
            var policy = new FailureActions { ResetSeconds = 86400, Count = 4, Actions = pin.AddrOfPinnedObject() };
            if (!ChangeFailureActions(handle, 2, ref policy)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { pin.Free(); }
    }
}

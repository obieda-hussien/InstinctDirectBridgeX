using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Bridge.Mcp.Runtime;

/// <summary>
/// Makes the operating system, not our own code, responsible for the tunnel client's lifetime.
///
/// A polite shutdown stops the tunnel from inside the host. That covers a normal exit and the
/// dashboard's kill switch, but not a crash, a Task Manager kill or a power loss: in those cases our
/// shutdown code never runs and a detached child process would keep the machine reachable. So on
/// Windows the child is placed in a job object with KILL_ON_JOB_CLOSE. When the host process dies for
/// any reason, its handles close, the job closes, and the kernel terminates every process in it. The
/// tunnel cannot outlive the bridge.
///
/// On other platforms this is a no-op and lifetime is managed by DisposeAsync; that path is what the
/// Linux integration tests exercise.
/// </summary>
public sealed class ChildProcessGuard : IDisposable
{
    private IntPtr _job;
    private readonly bool _active;

    private ChildProcessGuard(IntPtr job, bool active)
    {
        _job = job;
        _active = active;
    }

    public static ChildProcessGuard Create()
    {
        if (!OperatingSystem.IsWindows()) return new ChildProcessGuard(IntPtr.Zero, false);
        return CreateWindows();
    }

    [SupportedOSPlatform("windows")]
    private static ChildProcessGuard CreateWindows()
    {
        var job = NativeMethods.CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return new ChildProcessGuard(IntPtr.Zero, false);

        var limits = new NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new NativeMethods.JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = NativeMethods.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            }
        };

        var size = Marshal.SizeOf<NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var pointer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(limits, pointer, false);
            if (!NativeMethods.SetInformationJobObject(job, NativeMethods.JobObjectExtendedLimitInformation, pointer, (uint)size))
            {
                NativeMethods.CloseHandle(job);
                return new ChildProcessGuard(IntPtr.Zero, false);
            }
        }
        finally { Marshal.FreeHGlobal(pointer); }

        return new ChildProcessGuard(job, true);
    }

    /// <summary>True when the kernel will reap the child if the host dies.</summary>
    public bool Active => _active;

    /// <summary>Puts a started process inside the guard. Returns false when the assignment failed.</summary>
    public bool Attach(Process process)
    {
        if (!_active || !OperatingSystem.IsWindows()) return false;
        try { return NativeMethods.AssignProcessToJobObject(_job, process.Handle); }
        catch { return false; }
    }

    public void Dispose()
    {
        if (_job == IntPtr.Zero || !OperatingSystem.IsWindows()) return;
        // Closing the handle is the kill: every process still in the job is terminated.
        NativeMethods.CloseHandle(_job);
        _job = IntPtr.Zero;
    }

    [SupportedOSPlatform("windows")]
    private static class NativeMethods
    {
        public const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
        public const int JobObjectExtendedLimitInformation = 9;

        [StructLayout(LayoutKind.Sequential)]
        public struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateJobObject(IntPtr securityAttributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr handle);
    }
}

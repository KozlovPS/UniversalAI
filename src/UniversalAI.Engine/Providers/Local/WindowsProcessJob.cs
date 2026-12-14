using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace UniversalAI.Providers.Local;

/// <summary>Windows closes the last job handle even when the owner is terminated by Task Manager.</summary>
internal static class WindowsProcessJob
{
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimits info, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    public static SafeFileHandle Attach(Process child)
    {
        const uint killOnJobClose = 0x2000;
        const int extendedLimitInfo = 9;
        var handle = CreateJobObjectW(IntPtr.Zero, null);
        try
        {
            var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = killOnJobClose } };
            if (handle.IsInvalid || !SetInformationJobObject(handle, extendedLimitInfo, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>())
                || !AssignProcessToJobObject(handle, child.SafeHandle))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }
}

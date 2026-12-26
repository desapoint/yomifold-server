using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace MangaOrganizer.Server;

// Resource control for trusted verifier code only. A job does not grant filesystem
// or network isolation and must never be used as authority to run extension code.
[SupportedOSPlatform("windows")]
internal static class VerifierJob
{
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, nint name);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits limits, uint size);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    internal static SafeFileHandle Restrict(Process child)
    {
        const uint activeProcess = 0x8, processMemory = 0x100, killOnClose = 0x2000;
        const int extendedLimitInformation = 9;
        var limits = new ExtendedLimits
        {
            Basic = new BasicLimits { Flags = activeProcess | processMemory | killOnClose, ActiveProcesses = 1 },
            ProcessMemory = 512 * 1024 * 1024
        };
        var job = CreateJobObjectW(0, 0);
        if (!job.IsInvalid &&
            SetInformationJobObject(job, extendedLimitInformation, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()) &&
            AssignProcessToJobObject(job, child.SafeHandle))
            return job;
        job.Dispose();
        throw new NativeExtensionFailure(409, "Cannot apply private verifier resource limits.");
    }
}

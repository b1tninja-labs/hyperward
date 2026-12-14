using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HyperWard.Core;

/// <summary>
/// A Windows job object that holds one child process and everything it starts. Closing the job, or <see cref="Terminate"/>,
/// kills every process in it, so no exit path of the supervisor leaves a descendant running. It also caps the memory of each
/// process in it and the number of processes alive at once. The signatures are source-generated and blittable, so they work
/// under NativeAOT.
/// </summary>
internal sealed partial class JobObject : IDisposable
{
    private const int JobObjectBasicAccountingInformation = 1;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint LimitActiveProcess = 0x00000008;
    private const uint LimitProcessMemory = 0x00000100;
    private const uint LimitKillOnJobClose = 0x00002000;

    private readonly SafeJobHandle _handle;

    private JobObject(SafeJobHandle handle) => _handle = handle;

    /// <summary>Makes a job that kills its processes when closed, caps each process's memory and caps how many may be alive.</summary>
    /// <param name="memoryLimitBytes">The most committed memory one process may use.</param>
    /// <param name="activeProcesses">The most processes alive in the job at once (1 means the child cannot start another).</param>
    /// <exception cref="HyperWardException">The job could not be made or configured; running without it would leave descendants unsupervised.</exception>
    public static unsafe JobObject Create(long memoryLimitBytes, int activeProcesses)
    {
        var handle = CreateJobObjectW(0, null);
        if (handle.IsInvalid)
        {
            throw Failed("created", Marshal.GetLastPInvokeError());
        }

        var info = default(ExtendedLimitInformation);
        info.Basic.LimitFlags = LimitKillOnJobClose | LimitProcessMemory | LimitActiveProcess;
        info.Basic.ActiveProcessLimit = (uint)activeProcesses;
        info.ProcessMemoryLimit = (nuint)memoryLimitBytes;
        if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, &info, (uint)sizeof(ExtendedLimitInformation)))
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw Failed("configured", error);
        }

        return new JobObject(handle);
    }

    /// <summary>The job's handle, for the attribute list that creates a process inside the job.</summary>
    internal nint DangerousHandle => _handle.DangerousGetHandle();

    /// <summary>How many processes are alive in the job now.</summary>
    public unsafe int ActiveProcesses
    {
        get
        {
            var info = default(BasicAccountingInformation);
            return QueryInformationJobObject(_handle, JobObjectBasicAccountingInformation, &info, (uint)sizeof(BasicAccountingInformation), 0)
                ? (int)info.ActiveProcesses
                : throw Failed("queried", Marshal.GetLastPInvokeError());
        }
    }

    /// <summary>Puts an already running process in the job. Fails closed if Windows refuses.</summary>
    public void Assign(Process process)
    {
        if (!AssignProcessToJobObject(_handle, process.SafeHandle))
        {
            throw Failed("joined by the inspector process", Marshal.GetLastPInvokeError());
        }
    }

    /// <summary>Kills every process in the job. Safe to call twice and after the processes exited.</summary>
    public void Terminate()
    {
        if (!_handle.IsClosed)
        {
            _ = TerminateJobObject(_handle, 1);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _handle.Dispose();

    private static HyperWardException Failed(string what, int error) =>
        new(ErrorCode.BackendFailure, $"The job object that confines the VHD inspector could not be {what} (error {error}), so the inspector was not run.");

    private sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeJobHandle()
            : base(true)
        {
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicAccountingInformation
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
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
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation Basic;
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeJobHandle CreateJobObjectW(nint attributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetInformationJobObject(SafeJobHandle job, int informationClass, void* information, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryInformationJobObject(SafeJobHandle job, int informationClass, void* information, uint length, nint returnLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(SafeJobHandle job, SafeHandle process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(SafeJobHandle job, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}

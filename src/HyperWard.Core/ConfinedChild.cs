using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HyperWard.Core;

/// <summary>
/// A child process that is a member of its job object from the moment it exists. <see cref="System.Diagnostics.Process"/> cannot
/// ask for that (it can only be assigned to a job after it is already running), and a child that is assigned late can start a
/// descendant outside the job, or finish first, in which case Windows refuses the assignment with error 5. So this calls
/// CreateProcessW with the job in the process attribute list. The child inherits exactly two handles, named in the same list:
/// the write end of its standard output pipe, and NUL for standard input and standard error.
/// </summary>
internal sealed partial class ConfinedChild : IDisposable
{
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint StartfUseStdHandles = 0x00000100;
    private const nuint ProcThreadAttributeHandleList = 0x00020002;
    private const nuint ProcThreadAttributeJobList = 0x0002000D;
    private const uint WaitObject0 = 0;

    private readonly SafeProcessHandle _process;

    private ConfinedChild(SafeProcessHandle process, int id, AnonymousPipeServerStream output)
    {
        _process = process;
        Id = id;
        Output = output;
    }

    /// <summary>The process id.</summary>
    public int Id { get; }

    /// <summary>The read end of the child's standard output.</summary>
    public Stream Output { get; }

    /// <summary>Whether the child has ended.</summary>
    public bool HasExited => WaitForSingleObject(_process, 0) == WaitObject0;

    /// <summary>The exit code; meaningful once the child has ended.</summary>
    public int ExitCode => GetExitCodeProcess(_process, out var code) ? (int)code : throw new Win32Exception(Marshal.GetLastPInvokeError());

    /// <summary>Waits for the child to end; false when it is still running after <paramref name="timeout"/>.</summary>
    public bool WaitForExit(TimeSpan timeout) => WaitForSingleObject(_process, (uint)Math.Ceiling(Math.Max(0, timeout.TotalMilliseconds))) == WaitObject0;

    /// <inheritdoc />
    public void Dispose()
    {
        Output.Dispose();
        _process.Dispose();
    }

    /// <summary>
    /// Starts <paramref name="exe"/> inside <paramref name="job"/> with exactly the environment variables given.
    /// <paramref name="afterStart"/> (for tests) runs while this process still holds the pipe end the child was given.
    /// </summary>
    /// <exception cref="Win32Exception">The process could not be created, which includes not being able to put it in the job.</exception>
    public static unsafe ConfinedChild Start(
        string exe, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, string workingDirectory, JobObject job, Action<int>? afterStart)
    {
        var commandLine = (CommandLine(exe, arguments) + "\0").ToCharArray();
        var block = EnvironmentBlock(environment);
        var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var attributes = nint.Zero;
        var initialized = false;
        try
        {
            using var nul = File.OpenHandle("NUL", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Inheritable);
            var handles = stackalloc nint[] { nul.DangerousGetHandle(), output.ClientSafePipeHandle.DangerousGetHandle() };
            var jobs = stackalloc nint[] { job.DangerousHandle };

            nuint size = 0;
            _ = InitializeProcThreadAttributeList(0, 2, 0, &size);
            attributes = Marshal.AllocHGlobal(checked((nint)size));
            if (!InitializeProcThreadAttributeList(attributes, 2, 0, &size))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            initialized = true;
            if (!UpdateProcThreadAttribute(attributes, 0, ProcThreadAttributeHandleList, handles, (nuint)(2 * sizeof(nint)), 0, 0)
                || !UpdateProcThreadAttribute(attributes, 0, ProcThreadAttributeJobList, jobs, (nuint)sizeof(nint), 0, 0))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            var startup = default(StartupInfoEx);
            startup.Info.Cb = (uint)sizeof(StartupInfoEx);
            startup.Info.Flags = StartfUseStdHandles;
            startup.Info.StdInput = handles[0];
            startup.Info.StdOutput = handles[1];
            startup.Info.StdError = handles[0];
            startup.AttributeList = attributes;

            ProcessInformation created;
            fixed (char* commandLinePointer = commandLine)
            fixed (char* environmentPointer = block)
            {
                if (!CreateProcessW(exe, commandLinePointer, 0, 0, true, CreateNoWindow | CreateUnicodeEnvironment | ExtendedStartupInfoPresent, environmentPointer, workingDirectory, &startup, &created))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                }
            }

            GC.KeepAlive(job);
            _ = CloseHandle(created.Thread);
            var process = new SafeProcessHandle(created.Process, ownsHandle: true);
            try
            {
                afterStart?.Invoke((int)created.ProcessId);
            }
            catch
            {
                // The job ends the child; only the handle is this method's to release.
                process.Dispose();
                throw;
            }

            // Closed here, so the read end reports end of stream once the child and its descendants have closed theirs.
            output.DisposeLocalCopyOfClientHandle();
            var child = new ConfinedChild(process, (int)created.ProcessId, output);
            output = null!;
            return child;
        }
        finally
        {
            if (initialized)
            {
                DeleteProcThreadAttributeList(attributes);
            }

            if (attributes != 0)
            {
                Marshal.FreeHGlobal(attributes);
            }

            output?.Dispose();
        }
    }

    /// <summary>
    /// The command line that CommandLineToArgvW and the C runtime split back into <paramref name="exe"/> and exactly
    /// <paramref name="arguments"/> (the same quoting that ProcessStartInfo.ArgumentList does).
    /// </summary>
    internal static string CommandLine(string exe, IReadOnlyList<string> arguments)
    {
        var line = new StringBuilder().Append('"').Append(exe).Append('"');
        foreach (var argument in arguments)
        {
            line.Append(' ');
            if (argument.Length > 0 && !argument.Any(c => char.IsWhiteSpace(c) || c == '"'))
            {
                line.Append(argument);
                continue;
            }

            line.Append('"');
            var backslashes = 0;
            foreach (var c in argument)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }

                // Backslashes are literal except before a quote, where each one is doubled and the quote gets one of its own.
                line.Append('\\', c == '"' ? (2 * backslashes) + 1 : backslashes).Append(c);
                backslashes = 0;
            }

            // Those before the closing quote are doubled, so that the quote still closes.
            line.Append('\\', 2 * backslashes).Append('"');
        }

        return line.ToString();
    }

    private static char[] EnvironmentBlock(IReadOnlyDictionary<string, string> environment)
    {
        var block = new StringBuilder();
        foreach (var (name, value) in environment.OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase))
        {
            block.Append(name).Append('=').Append(value).Append('\0');
        }

        // The block ends with an empty string; one with no variables at all is two terminators.
        return block.Append(environment.Count == 0 ? "\0\0" : "\0").ToString().ToCharArray();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Cb;
        public nint Reserved;
        public nint Desktop;
        public nint Title;
        public uint X;
        public uint Y;
        public uint XSize;
        public uint YSize;
        public uint XCountChars;
        public uint YCountChars;
        public uint FillAttribute;
        public uint Flags;
        public ushort ShowWindow;
        public ushort Reserved2Size;
        public nint Reserved2;
        public nint StdInput;
        public nint StdOutput;
        public nint StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo Info;
        public nint AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process;
        public nint Thread;
        public uint ProcessId;
        public uint ThreadId;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool InitializeProcThreadAttributeList(nint list, int count, uint flags, nuint* size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, void* value, nuint size, nint previous, nint returnSize);

    [LibraryImport("kernel32.dll")]
    private static partial void DeleteProcThreadAttributeList(nint list);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CreateProcessW(
        string applicationName,
        char* commandLine,
        nint processAttributes,
        nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags,
        char* environment,
        string currentDirectory,
        StartupInfoEx* startupInfo,
        ProcessInformation* processInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(SafeProcessHandle handle, out uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}

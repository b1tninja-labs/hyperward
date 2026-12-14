using HyperWard.Guest;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HyperWard.Agent;

/// <summary>A process the agent started, in pipe or pseudo-console mode.</summary>
public interface IChildProcess : IDisposable
{
    /// <summary>Process id.</summary>
    int Pid { get; }

    /// <summary>Writes stdin bytes. Empty means end of input.</summary>
    Task WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken ct);

    /// <summary>Changes the terminal size. Ignored in pipe mode.</summary>
    void Resize(PtySize size);

    /// <summary>Terminates the process.</summary>
    void Kill();

    /// <summary>
    /// Streams output to <paramref name="onOutput"/> (stream 1 stdout, 2 stderr) until the process
    /// has exited and its output is drained, then returns the exit code.
    /// </summary>
    Task<int> RunAsync(Func<int, ReadOnlyMemory<byte>, Task> onOutput, CancellationToken ct);
}

/// <summary>Separate stdin, stdout and stderr pipes. Console programs that read the console directly won't see stdin.</summary>
public sealed class PipeProcess : IChildProcess
{
    private readonly Process _process;

    /// <summary>Starts the process.</summary>
    public PipeProcess(StartMessage start)
    {
        var psi = new ProcessStartInfo(start.File, start.Args ?? string.Empty)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (!string.IsNullOrEmpty(start.Cwd))
        {
            psi.WorkingDirectory = start.Cwd;
        }

        _process = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {start.File}.");
    }

    /// <inheritdoc />
    public int Pid => _process.Id;

    /// <inheritdoc />
    public async Task WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var stdin = _process.StandardInput.BaseStream;
        if (data.IsEmpty)
        {
            _process.StandardInput.Close();
            return;
        }

        await stdin.WriteAsync(data, ct);
        await stdin.FlushAsync(ct);
    }

    /// <inheritdoc />
    public void Resize(PtySize size)
    {
    }

    /// <inheritdoc />
    public void Kill()
    {
        try
        {
            _process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or Win32Exception)
        {
            // Already exited, or already disposed: a kill that arrives late is not an error.
        }
    }

    /// <inheritdoc />
    public async Task<int> RunAsync(Func<int, ReadOnlyMemory<byte>, Task> onOutput, CancellationToken ct)
    {
        await Task.WhenAll(
            Pump(_process.StandardOutput.BaseStream, 1, onOutput, ct),
            Pump(_process.StandardError.BaseStream, 2, onOutput, ct),
            _process.WaitForExitAsync(ct));
        return _process.ExitCode;
    }

    internal static async Task Pump(Stream source, int stream, Func<int, ReadOnlyMemory<byte>, Task> onOutput, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        while (true)
        {
            int n;
            try
            {
                n = await source.ReadAsync(buffer, ct);
            }
            catch (IOException)
            {
                return; // Broken pipe: the writer went away.
            }

            if (n == 0)
            {
                return;
            }

            await onOutput(stream, buffer.AsMemory(0, n));
        }
    }

    /// <inheritdoc />
    public void Dispose() => _process.Dispose();
}

/// <summary>
/// A process attached to a Windows pseudo console (ConPTY), so interactive console programs work.
/// All output, including stderr, arrives on one stream as terminal text with VT sequences.
/// </summary>
public sealed partial class PtyProcess : IChildProcess
{
    private readonly FileStream _input;
    private readonly FileStream _output;
    private readonly SafeProcessHandle _processHandle;
    private nint _console;
    private readonly Lock _consoleLock = new();

    /// <summary>Creates an anonymous pipe. Tests pass a faulting one to <see cref="PtyProcess(StartMessage, PipeFactory)"/>.</summary>
    internal delegate bool PipeFactory(out SafeFileHandle read, out SafeFileHandle write);

    /// <summary>The OS pipe.</summary>
    internal static bool CreateOsPipe(out SafeFileHandle read, out SafeFileHandle write) => CreatePipe(out read, out write, 0, 0);

    /// <summary>Starts the process under a new pseudo console.</summary>
    public PtyProcess(StartMessage start)
        : this(start, CreateOsPipe)
    {
    }

    internal PtyProcess(StartMessage start, PipeFactory createPipe)
    {
        var size = start.Pty ?? throw new ArgumentException("Pty size is required.", nameof(start));
        SafeFileHandle? inputRead = null, outputWrite = null, outputRead = null, inputWrite = null;
        var consoleOpen = false;
        SafeProcessHandle? process = null;
        try
        {
            Check(createPipe(out inputRead, out inputWrite), "CreatePipe");
            Check(createPipe(out outputRead, out outputWrite), "CreatePipe");

            var hr = CreatePseudoConsole(new Coord(size.Cols, size.Rows), inputRead, outputWrite, 0, out _console);
            if (hr != 0)
            {
                throw new Win32Exception(hr, "CreatePseudoConsole failed");
            }

            consoleOpen = true;
            // The pseudo console holds its own references; the agent keeps only its ends.
            inputRead.Dispose();
            outputWrite.Dispose();
            process = StartAttached(start, _console, out var pid);
            Pid = pid;
            _processHandle = process;
            _input = new FileStream(inputWrite, FileAccess.Write, 1, isAsync: false);
            _output = new FileStream(outputRead, FileAccess.Read, 1, isAsync: false);
        }
        catch
        {
            // Every failure gives back whatever was opened so far, rather than waiting for finalizers.
            if (consoleOpen)
            {
                ClosePseudoConsole(_console);
            }

            if (process is not null)
            {
                TerminateProcess(process, 1);
                process.Dispose();
            }

            inputRead?.Dispose();
            outputWrite?.Dispose();
            inputWrite?.Dispose();
            outputRead?.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public int Pid { get; }

    /// <inheritdoc />
    public async Task WriteStdinAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (data.IsEmpty)
        {
            // A terminal has no end of input; programs expect Ctrl+Z or Ctrl+D typed into it.
            return;
        }

        await _input.WriteAsync(data, ct);
        await _input.FlushAsync(ct);
    }

    /// <inheritdoc />
    public void Resize(PtySize size)
    {
        lock (_consoleLock)
        {
            if (_console != 0)
            {
                ResizePseudoConsole(_console, new Coord(size.Cols, size.Rows));
            }
        }
    }

    /// <inheritdoc />
    public void Kill()
    {
        try
        {
            TerminateProcess(_processHandle, 1);
        }
        catch (ObjectDisposedException)
        {
            // The process ended and was disposed while the kill was on its way.
        }
    }

    /// <inheritdoc />
    public async Task<int> RunAsync(Func<int, ReadOnlyMemory<byte>, Task> onOutput, CancellationToken ct)
    {
        // Synchronous pipe reads, so they run on their own thread.
        var pump = Task.Run(() => PipeProcess.Pump(_output, 1, onOutput, ct), ct);

        using (var exited = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(_processHandle.DangerousGetHandle(), ownsHandle: false) })
        {
            await WaitAsync(exited, ct);
        }

        Check(GetExitCodeProcess(_processHandle, out var code), "GetExitCodeProcess");

        // Closing the pseudo console flushes what's left and ends the output pipe, which ends the pump.
        CloseConsole();
        await pump;
        return unchecked((int)code);
    }

    private void CloseConsole()
    {
        lock (_consoleLock)
        {
            if (_console != 0)
            {
                ClosePseudoConsole(_console);
                _console = 0;
            }
        }
    }

    private static Task WaitAsync(WaitHandle handle, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => tcs.TrySetResult(), null, Timeout.Infinite, executeOnlyOnce: true);
        ct.Register(() => tcs.TrySetCanceled(ct));
        return tcs.Task.ContinueWith(t => { registration.Unregister(null); return t; }, TaskScheduler.Default).Unwrap();
    }

    private static unsafe SafeProcessHandle StartAttached(StartMessage start, nint console, out int pid)
    {
        nint attrSize = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref attrSize);
        var attrList = Marshal.AllocHGlobal(attrSize);
        try
        {
            Check(InitializeProcThreadAttributeList(attrList, 1, 0, ref attrSize), "InitializeProcThreadAttributeList");
            try
            {
                // For this attribute the value is the HPCON itself, not a pointer to it.
                Check(UpdateProcThreadAttribute(attrList, 0, ProcThreadAttributePseudoConsole, console, sizeof(nint), 0, 0), "UpdateProcThreadAttribute");

                var si = new StartupInfoEx();
                si.StartupInfo.Cb = sizeof(StartupInfoEx);
                // Without this, a child can inherit the agent's own std handles instead of the pseudo console.
                si.StartupInfo.Flags = StartfUseStdHandles;
                si.AttributeList = attrList;

                var commandLine = Quote(start.File) + (string.IsNullOrEmpty(start.Args) ? string.Empty : " " + start.Args);
                var mutable = (commandLine + "\0").ToCharArray();
                fixed (char* cmd = mutable)
                {
                    Check(
                        CreateProcessW(null, cmd, 0, 0, false, ExtendedStartupInfoPresent | CreateUnicodeEnvironment, 0, string.IsNullOrEmpty(start.Cwd) ? null : start.Cwd, ref si, out var pi),
                        $"CreateProcess {start.File}");
                    CloseHandle(pi.Thread);
                    pid = pi.ProcessId;
                    return new SafeProcessHandle(pi.Process, ownsHandle: true);
                }
            }
            finally
            {
                DeleteProcThreadAttributeList(attrList);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(attrList);
        }
    }

    private static string Quote(string file) => file.Contains(' ') && !file.StartsWith('"') ? $"\"{file}\"" : file;

    private static void Check(bool ok, string what)
    {
        if (!ok)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"{what} failed");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        CloseConsole();
        _input.Dispose();
        _output.Dispose();
        _processHandle.Dispose();
    }

    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const int StartfUseStdHandles = 0x00000100;
    private const nint ProcThreadAttributePseudoConsole = 0x00020016;

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Coord(short x, short y)
    {
        public readonly short X = x;
        public readonly short Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Cb;
        public nint Reserved;
        public nint Desktop;
        public nint Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2Count;
        public nint Reserved2;
        public nint StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public nint AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process;
        public nint Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, nint attributes, int size);

    [LibraryImport("kernel32.dll")]
    private static partial int CreatePseudoConsole(Coord size, SafeFileHandle input, SafeFileHandle output, uint flags, out nint console);

    [LibraryImport("kernel32.dll")]
    private static partial int ResizePseudoConsole(nint console, Coord size);

    [LibraryImport("kernel32.dll")]
    private static partial void ClosePseudoConsole(nint console);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(nint list, uint flags, nint attribute, nint value, nint size, nint previous, nint returnSize);

    [LibraryImport("kernel32.dll")]
    private static partial void DeleteProcThreadAttributeList(nint list);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CreateProcessW(
        string? application, char* commandLine, nint processAttributes, nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, nint environment, string? cwd,
        ref StartupInfoEx startupInfo, out ProcessInformation processInformation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HyperWard.Core;

/// <summary>
/// What one open handle on an existing file says about it: its hard link count and the path the handle really
/// leads to. The handle is opened with no access rights and every share mode, so reading these cannot block or be
/// blocked by anything that has the file open. The signatures are source-generated and blittable, so they work under NativeAOT.
/// </summary>
internal static partial class FileHandleInfo
{
    private const uint ShareAll = 0x7; // FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000; // lets a directory be opened; harmless for a file

    /// <summary>The count of hard links to the file (1 for an ordinary file) and the final path of the open handle without its "\\?\" prefix.</summary>
    /// <exception cref="IOException">The file could not be opened or queried. Callers treat that as a refusal.</exception>
    public static (uint Links, string FinalPath) Inspect(string path)
    {
        using var handle = CreateFileW(path, 0, ShareAll, 0, OpenExisting, BackupSemantics, 0);
        if (handle.IsInvalid)
        {
            throw new IOException($"{path} could not be opened to read its identity (error {Marshal.GetLastPInvokeError()}).");
        }

        if (!GetFileInformationByHandle(handle, out var info))
        {
            throw new IOException($"The hard link count of {path} could not be read (error {Marshal.GetLastPInvokeError()}).");
        }

        return (info.NumberOfLinks, FinalPath(handle, path));
    }

    /// <summary>Only the final path, for a directory such as a root.</summary>
    public static string FinalPathOf(string path) => Inspect(path).FinalPath;

    private static unsafe string FinalPath(SafeFileHandle handle, string path)
    {
        var size = 520;
        while (true)
        {
            var buffer = new char[size];
            uint length;
            fixed (char* p = buffer)
            {
                length = GetFinalPathNameByHandleW(handle, p, (uint)buffer.Length, 0);
            }

            if (length == 0)
            {
                throw new IOException($"The final path of {path} could not be read (error {Marshal.GetLastPInvokeError()}).");
            }

            if (length < buffer.Length)
            {
                var text = new string(buffer, 0, (int)length);
                if (text.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
                {
                    return @"\\" + text[8..];
                }

                return text.StartsWith(@"\\?\", StringComparison.Ordinal) ? text[4..] : text;
            }

            size = checked((int)length + 1);
            if (size > 32768)
            {
                throw new IOException($"The final path of {path} is too long.");
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationLow;
        public uint CreationHigh;
        public uint AccessLow;
        public uint AccessHigh;
        public uint WriteLow;
        public uint WriteHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(SafeFileHandle file, char* buffer, uint length, uint flags);
}

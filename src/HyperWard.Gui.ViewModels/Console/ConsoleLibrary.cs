using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace HyperWard.Gui.ViewModels;

/// <summary>
/// Finds and loads <c>rdpvm_ffi.dll</c>. The rules are those the repository applies to its own native DLL
/// (<c>python/hyperward/_native.py</c>): the copy beside the program wins; an override (<c>--console-dll</c> or
/// <c>HYPERWARD_GUI_CONSOLE_DLL</c>) is used when there is none, or when <c>HYPERWARD_ALLOW_UNSAFE_DLL=1</c> says so, and must be an
/// absolute local path that only administrators can change. The PATH and the working directory are never searched. The DLL is never
/// unloaded, because its threads may still be running.
/// </summary>
public static class ConsoleLibrary
{
    public const string FileName = "rdpvm_ffi.dll";
    public const string PathVariable = "HYPERWARD_GUI_CONSOLE_DLL";
    public const string AllowUnsafeVariable = "HYPERWARD_ALLOW_UNSAFE_DLL";

    private static readonly object Gate = new();
    private static nint _module;

    /// <summary>The library, or null and why the console cannot be offered. Never throws for a missing or unfit DLL.</summary>
    public static (IRdpvmApi? Api, string? Unavailable) Load(string? configured, Func<string, string?> environment, string appDirectory)
    {
        var (path, why) = Find(configured, environment, appDirectory);
        if (path is null)
        {
            return (null, why);
        }

        lock (Gate)
        {
            try
            {
                var module = NativeLibrary.Load(path, typeof(ConsoleLibrary).Assembly, DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
                if (_module == 0)
                {
                    _module = module;
                    NativeLibrary.SetDllImportResolver(typeof(ConsoleLibrary).Assembly, Resolve);
                }
                else if (module != _module)
                {
                    return (null, $"Another copy of {FileName} is already loaded by this program.");
                }

                var version = RdpvmApi.rdpvm_abi_version();
                return version == RdpvmApi.AbiVersion
                    ? (new RdpvmApi(NativeLibrary.TryGetExport(module, "rdpvm_copy_audio", out _)), null)
                    : (null, $"{FileName} has ABI version {version}; this program needs {RdpvmApi.AbiVersion}.");
            }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or FileLoadException)
            {
                return (null, $"{path} could not be loaded: {ex.GetType().Name}.");
            }
        }
    }

    /// <summary>Which file would be loaded, or null and why none is.</summary>
    public static (string? Path, string? Why) Find(string? configured, Func<string, string?> environment, string appDirectory)
    {
        var packaged = System.IO.Path.Combine(appDirectory, FileName);
        var chosen = configured ?? environment(PathVariable);
        var allowUnsafe = environment(AllowUnsafeVariable) == "1";
        var hasPackaged = File.Exists(packaged);
        if (string.IsNullOrEmpty(chosen) || (hasPackaged && !allowUnsafe))
        {
            return hasPackaged
                ? (packaged, null)
                : (null, $"{FileName} is not beside this program. Build it with scripts\\build-console-dll.ps1.");
        }

        // A configured path that does not qualify is not replaced by another.
        if (!System.IO.Path.IsPathFullyQualified(chosen) || chosen.StartsWith(@"\\", StringComparison.Ordinal)
            || !chosen.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || !File.Exists(chosen))
        {
            return (null, $"The console library path must be the absolute path of an existing local .dll file (--console-dll or {PathVariable}).");
        }

        var full = System.IO.Path.GetFullPath(chosen);
        return allowUnsafe || OnlyAdministratorsCanChange(full)
            ? (full, null)
            : (null, $"Refusing to load {full}: it or its directory is not on a fixed disk or can be changed by accounts other than administrators.");
    }

    // Like the Python check, best effort: the file's and its directory's own owner and allow entries. It fails closed.
    private static bool OnlyAdministratorsCanChange(string file)
    {
        const FileSystemRights Writes = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete
            | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership
            | (FileSystemRights)0x50000000; // GENERIC_WRITE and GENERIC_ALL
        const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

        static bool Trusted(IdentityReference? who) => who is SecurityIdentifier sid
            && (sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || sid.Value == TrustedInstaller);

        static bool Closed(FileSystemSecurity security) =>
            Trusted(security.GetOwner(typeof(SecurityIdentifier)))
            && security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .Where(r => r.AccessControlType == AccessControlType.Allow && (r.PropagationFlags & PropagationFlags.InheritOnly) == 0)
                .All(r => (r.FileSystemRights & Writes) == 0 || Trusted(r.IdentityReference));

        try
        {
            var info = new FileInfo(file);
            return new DriveInfo(info.Directory!.Root.FullName).DriveType == DriveType.Fixed
                && Closed(info.GetAccessControl())
                && Closed(info.Directory!.GetAccessControl());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    // Zero for any other name means the default resolution; this name is only ever the module loaded above.
    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? search) => name == RdpvmApi.Library ? _module : 0;
}

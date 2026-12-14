using System.Diagnostics;

namespace HyperWard.Core.Tests;

/// <summary>
/// The one place tests get scratch directories. Every run owns a unique root (<c>hw-run-&lt;pid&gt;-&lt;id&gt;</c>) under the real
/// temp directory, so runs from other worktrees never touch each other's files. The process temp variables are pointed at that
/// root, which means even code under test that calls <see cref="Path.GetTempPath"/> lands inside it. The root is removed when the
/// process exits, and a root that cannot be removed fails the run loudly instead of being left to pile up.
/// </summary>
internal static class TestTemp
{
    private const string RootPrefix = "hw-run-";
    private static string? _root;

    /// <summary>This run's private root. Created and registered by <see cref="TestAssemblyInit"/> before any test runs.</summary>
    internal static string Root => _root ?? throw new InvalidOperationException("The test temp root is not initialised.");

    /// <summary>A fresh, unique, not yet created path under this run's root.</summary>
    internal static string NewPath(string prefix) => Path.Combine(Root, prefix + "-" + Guid.NewGuid().ToString("N")[..12]);

    /// <summary>A fresh, unique directory under this run's root.</summary>
    internal static string Create(string prefix)
    {
        var path = NewPath(prefix);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    /// Deletes a file or directory tree, retrying while something (a scanner, a handle still closing) holds it. Never throws:
    /// whatever cannot be removed here is reported by the end-of-run check.
    /// </summary>
    internal static bool Delete(string path)
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    ClearReadOnly(path);
                    Directory.Delete(path, true);
                }
                else if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }

                return !Directory.Exists(path) && !File.Exists(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 5)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }

                Thread.Sleep(25 * (attempt + 1));
            }
        }

        return !Directory.Exists(path) && !File.Exists(path);
    }

    private static void ClearReadOnly(string dir)
    {
        try
        {
            foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
            {
                if ((entry.Attributes & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) == FileAttributes.ReadOnly)
                {
                    entry.Attributes &= ~FileAttributes.ReadOnly;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static void Initialise()
    {
        var parent = Path.GetTempPath();
        SweepStaleRoots(parent);
        _root = Path.Combine(parent, RootPrefix + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable("TMP", _root);
        Environment.SetEnvironmentVariable("TEMP", _root);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Finish();
    }

    /// <summary>Removes roots left by runs whose process is gone (a killed test host). Never touches a live run's root.</summary>
    private static void SweepStaleRoots(string parent)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(parent, RootPrefix + "*"))
            {
                var rest = Path.GetFileName(dir)[RootPrefix.Length..];
                var dash = rest.IndexOf('-');
                if (dash <= 0 || !int.TryParse(rest[..dash], out var pid) || IsAlive(pid))
                {
                    continue;
                }

                Delete(dir);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static void Finish()
    {
        if (_root is null)
        {
            return;
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        if (Delete(_root))
        {
            return;
        }

        string[] left;
        try
        {
            left = Directory.Exists(_root) ? Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories).Take(20).ToArray() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            left = ["(unreadable)"];
        }

        Console.Error.WriteLine($"HYPERWARD TEST TEMP LEAK: {_root} could not be removed. Entries left (first 20):");
        foreach (var entry in left)
        {
            Console.Error.WriteLine("  " + entry);
        }

        Environment.ExitCode = 1;
    }
}

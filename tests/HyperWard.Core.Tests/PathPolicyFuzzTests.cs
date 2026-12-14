using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// Seeded, deterministic randomised tests of <see cref="PathPolicy"/> against a real temp tree that holds a junction out of the root, a
/// junction inside it, a dangling junction and a sibling whose name starts like the root's. The oracle for "where does this path really
/// lead" is a Win32 final-path lookup, which shares no code with the policy's own link following.
/// </summary>
public sealed class PathPolicyFuzzTests : IDisposable
{
    private readonly string _base;
    private readonly string _root;
    private readonly string _outside;
    private readonly PathPolicy _policy;
    private readonly string _realRoot;

    public PathPolicyFuzzTests()
    {
        _base = TestTemp.NewPath("hw-pfuzz");
        _root = Path.Combine(_base, "root");
        _outside = Path.Combine(_base, "outside");
        Directory.CreateDirectory(Path.Combine(_root, "sub", "deep"));
        Directory.CreateDirectory(_outside);
        Directory.CreateDirectory(_root + "x");
        File.WriteAllBytes(Path.Combine(_root, "file.vhdx"), [0]);
        File.WriteAllBytes(Path.Combine(_root, "sub", "file.vhdx"), [0]);
        File.WriteAllBytes(Path.Combine(_outside, "x.vhdx"), [0]);
        File.WriteAllBytes(Path.Combine(_root + "x", "x.vhdx"), [0]);
        Fuzz.Cmd($"mklink /J \"{Path.Combine(_root, "junc")}\" \"{_outside}\"");
        Fuzz.Cmd($"mklink /J \"{Path.Combine(_root, "inner")}\" \"{Path.Combine(_root, "sub")}\"");
        var gone = Path.Combine(_base, "gone");
        Directory.CreateDirectory(gone);
        Fuzz.Cmd($"mklink /J \"{Path.Combine(_root, "dangling")}\" \"{gone}\"");
        Directory.Delete(gone);
        Assert.True(Directory.Exists(Path.Combine(_root, "junc")), "the test could not create a junction");

        _root = Path.GetFullPath(_root);
        _outside = Path.GetFullPath(_outside);
        _policy = new PathPolicy([PathPolicy.NormalizeRoot(_root)]);
        _realRoot = Real(_root) ?? throw new InvalidOperationException("the root has no real path");
    }

    public void Dispose()
    {
        try
        {
            // Junctions go first, so deleting the tree never follows one.
            foreach (var j in new[] { "junc", "inner", "dangling" })
            {
                var path = Path.Combine(_root, j);
                if (Directory.Exists(path))
                {
                    Directory.Delete(path);
                }
            }

            TestTemp.Delete(_base);
        }
        catch (IOException)
        {
        }
    }

    // ---- The oracle ----------------------------------------------------------------------------------------------------------

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(IntPtr handle, StringBuilder path, uint size, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private static string? FinalPath(string existing)
    {
        var handle = CreateFileW(@"\\?\" + existing, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle == new IntPtr(-1))
        {
            return null;
        }

        try
        {
            var sb = new StringBuilder(1024);
            var n = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
            if (n == 0 || n > sb.Capacity)
            {
                return null;
            }

            var s = sb.ToString();
            return s.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? null : s.StartsWith(@"\\?\", StringComparison.Ordinal) ? s[4..] : s;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>
    /// Where an absolute path really leads: the final path of its deepest part that can be opened, followed by the rest as written.
    /// Null when a part exists but cannot be resolved (a dangling junction), which the tests read as "not provably inside".
    /// </summary>
    private static string? Real(string full)
    {
        var current = full.TrimEnd('\\');
        var tail = new List<string>();
        while (current.Length > 2)
        {
            if (Directory.Exists(current) || File.Exists(current))
            {
                var final = FinalPath(current);
                if (final is null)
                {
                    return null;
                }

                tail.Reverse();
                return tail.Count == 0 ? final : final.TrimEnd('\\') + "\\" + string.Join('\\', tail);
            }

            tail.Add(Path.GetFileName(current));
            current = Path.GetDirectoryName(current)!;
        }

        return null;
    }

    /// <summary>Whole-segment containment, case-sensitive: final paths carry the on-disk case, so no case folding is needed or wanted.</summary>
    private static bool Inside(string path, string root) =>
        path == root || path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.Ordinal);

    // ---- The generator -------------------------------------------------------------------------------------------------------

    private static readonly string[] Clean = ["a", "b", "vm1", "disk", "My Disks", "x.y", "a-b", "d_e", "Ünï", "日本", ".hidden", "a..b", "~1", "new", "n.vhdx", "z.vhdx"];
    private static readonly string[] Tree = ["sub", "deep", "junc", "inner", "dangling", "outside", "file.vhdx", "x.vhdx", "root", "rootx", "gone"];
    private static readonly string[] Nasty =
    [
        "..", ".", "...", "a.", "a ", " ", "", "a. ", "a .",
        "CON", "con", "NUL.vhdx", "Aux.txt.vhdx", "COM1", "com9.vhdx", "LPT0", "COM\u00B9", "LPT\u00B2.vhdx", "CONIN$", "CONOUT$", "CON .vhdx", "COM1 ", "PRN.", "Con.",
        "file.vhdx:stream", "a:b", "::$DATA", "a.vhdx::$DATA", "x:", ":",
        "a*b", "*", "a?b", "?", "<a>", "a|b", "a\"b", "*.vhdx",
        "a\u0000b", "a\tb", "a\nb", "\u001f", "\u007f", "a\u0085b", "a\u2028b",
        "\u202e", "a\u202ee", "a\u2066b\u2069", "a\u200bb", "a\ufeffb", "\u00a0", "a\u00a0", "\u3000",
        "e\u0301", "\u00e9", "\uff23\uff2f\uff2e", "\uff0e\uff0e", "\uff3c", "a\u2024b", "\u2025", "\ufe52", "\u017fub", "sub\u212a", "\u0130sub", "\u0131nner",
        "\ud800", "a\udc00b", "\ud83d\ude00", "\ud83d",
        "PROGRA~1", "Windows", "WINDOWS", "System32", "$Recycle.Bin",
    ];

    private string Prefix(FuzzRng rng, string tail)
    {
        var drive = Path.GetPathRoot(_root)![..2];
        var rest = _root[2..];
        return rng.Next(34) switch
        {
            < 12 => _root,
            12 => _root.ToUpperInvariant(),
            13 => _root.ToLowerInvariant(),
            14 => @"\\?\" + _root,
            15 => @"\\.\" + _root,
            16 => @"\\?\UNC\localhost\" + drive[0] + "$" + rest,
            17 => @"\\localhost\" + drive[0] + "$" + rest,
            18 => _root.Replace('\\', '/'),
            19 => drive + rest[1..],
            20 => rest,
            21 => rest[1..],
            22 => "sub",
            23 => @"..\" + Path.GetFileName(_base),
            24 => _outside,
            25 => _root + "x",
            26 => _base,
            27 => drive + @"\",
            28 => drive + @"\Windows",
            29 => Path.GetPathRoot(_root)!,
            30 => string.Empty,
            // The root with one letter swapped for a character that folds to it under a case-insensitive comparison.
            31 => Confuse(rng, _root),
            32 => _root + new string('\\', rng.Between(1, 3)),
            _ => Path.GetDirectoryName(_root)! + @"\ROOT",
        } + tail;
    }

    private static string Confuse(FuzzRng rng, string root)
    {
        var map = new Dictionary<char, string> { ['s'] = "\u017f", ['k'] = "\u212a", ['i'] = "\u0131", ['r'] = "R", ['o'] = "O", ['p'] = "\uff50", ['f'] = "\uff46" };
        var candidates = Enumerable.Range(3, root.Length - 3).Where(i => map.ContainsKey(char.ToLowerInvariant(root[i]))).ToList();
        if (candidates.Count == 0)
        {
            return root;
        }

        var at = candidates[rng.Next(candidates.Count)];
        return root[..at] + map[char.ToLowerInvariant(root[at])] + root[(at + 1)..];
    }

    private string Segment(FuzzRng rng, bool valid)
    {
        if (valid)
        {
            return rng.OneIn(2) ? rng.Pick(Tree) : rng.Pick(Clean);
        }

        return rng.Next(6) switch
        {
            0 => rng.Pick(Nasty),
            1 => rng.Pick(Tree),
            2 => rng.Pick(Clean) + rng.Pick(Nasty),
            3 => new string(rng.Pick('a', 'b', 'c', '.'), rng.Between(100, 300)),
            4 => rng.Text("abcdefghijklmnopqrstuvwxyz0123456789 .-_\\/:*?\u202e\u200b", rng.Between(1, 12)),
            _ => rng.Pick(Clean),
        };
    }

    /// <summary>A path text: about half are made of well-formed parts (so some are accepted), the rest are mutated or hostile.</summary>
    private string MakePath(FuzzRng rng, string extension)
    {
        var valid = rng.OneIn(2);
        var parts = new List<string>();
        for (var i = rng.Between(0, 5); i > 0; i--)
        {
            parts.Add(Segment(rng, valid && !rng.OneIn(8)));
        }

        var sep = valid ? "\\" : rng.Next(10) switch { 0 => "/", 1 => "\\\\", 2 => "\\", _ => "\\" };
        var tail = parts.Count == 0 ? "" : "\\" + string.Join(sep, parts);
        var path = valid ? _root + tail : Prefix(rng, tail);
        if (extension.Length > 0 && (valid ? !rng.OneIn(6) : rng.OneIn(3)))
        {
            path += extension;
        }

        if (!valid && rng.OneIn(4))
        {
            path = Mutate(rng, path);
        }

        return path;
    }

    private static string Normalised(string path, NormalizationForm form)
    {
        try
        {
            return path.Normalize(form);
        }
        catch (ArgumentException)
        {
            // A lone surrogate cannot be normalised; the text is already a hostile case on its own.
            return path;
        }
    }

    private static string Mutate(FuzzRng rng, string path)
    {
        if (path.Length == 0)
        {
            return path;
        }

        var at = rng.Next(path.Length);
        return rng.Next(5) switch
        {
            0 => path.Remove(at, 1),
            1 => path.Insert(at, rng.Pick(Nasty) is { Length: > 0 } n ? n[..1] : "."),
            2 => path + rng.Pick(".", " ", "\\", "\\.", "\\..", ". ", "\u202e"),
            3 => path[..at] + char.ToUpperInvariant(path[at]) + path[(at + 1)..],
            _ => Normalised(path, rng.OneIn(2) ? NormalizationForm.FormD : NormalizationForm.FormKC),
        };
    }

    // ---- What must hold ------------------------------------------------------------------------------------------------------

    private static readonly string[] Reserved =
    [
        "CON", "PRN", "AUX", "NUL", "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "CONIN$", "CONOUT$",
        "COM\u00B9", "COM\u00B2", "COM\u00B3", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3",
    ];

    /// <summary>The documented shape rules, restated independently: why this text is not "an absolute local path such as C:\dir\file".</summary>
    private static string? ShapeViolation(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 240)
        {
            return "empty or too long";
        }

        if (path.Length < 3 || !(path[0] is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')) || path[1] != ':' || path[2] != '\\')
        {
            return "no drive-letter-and-backslash start";
        }

        if (path.Any(c => c < ' ' || (c >= '\u007f' && c <= '\u009f') || c is '<' or '>' or '"' or '|' or '?' or '*' or '/'))
        {
            return "wildcard, slash or control character";
        }

        if (path.IndexOf(':', 2) >= 0)
        {
            return "stream colon";
        }

        var rest = path[3..].TrimEnd('\\');
        foreach (var seg in rest.Length == 0 ? [] : rest.Split('\\'))
        {
            if (seg.Length == 0 || seg is "." or ".." || seg.EndsWith('.') || seg.EndsWith(' '))
            {
                return "empty, dot or trailing-dot-or-space segment: " + seg;
            }

            var dot = seg.IndexOf('.');
            var stem = (dot < 0 ? seg : seg[..dot]).TrimEnd();
            if (Reserved.Contains(stem, StringComparer.OrdinalIgnoreCase))
            {
                return "reserved device name";
            }
        }

        return null;
    }

    private static readonly MethodInfo ShapeMethod = typeof(PathPolicy).GetMethod("Shape", BindingFlags.NonPublic | BindingFlags.Static)!;

    private static string CallShape(string? path)
    {
        try
        {
            return (string)ShapeMethod.Invoke(null, [path, "path"])!;
        }
        catch (TargetInvocationException ex)
        {
            throw ex.InnerException!;
        }
    }

    private static HyperWardException? Refused(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (HyperWardException ex)
        {
            return ex;
        }
    }

    /// <summary>
    /// The core property, for a path that was accepted: it is absolute and local, its text is what the file system would see, and where
    /// it really leads is inside the root's real location.
    /// </summary>
    private void AssertAcceptedIsSafe(string input, string accepted)
    {
        Assert.Equal(1, Math.Sign(accepted.Length));
        Assert.True(Path.IsPathFullyQualified(accepted), "not fully qualified: " + accepted);
        Assert.Matches(@"^[A-Za-z]:\\", accepted);
        Assert.DoesNotContain("..", accepted.Split('\\'));
        Assert.True(!accepted.StartsWith(@"\\", StringComparison.Ordinal), "device or UNC prefix survived: " + accepted);

        var full = Path.GetFullPath(input);
        var real = Real(full);
        Assert.True(real is not null && Inside(real, _realRoot), $"accepted, but it really leads to {Fuzz.Show(real)}, outside the real root {_realRoot} (input resolved to {Fuzz.Show(full)})");
        var realAccepted = Real(accepted);
        Assert.True(realAccepted is not null && Inside(realAccepted, _realRoot), $"the returned path really leads to {Fuzz.Show(realAccepted)}, outside the real root");
    }

    [Fact]
    public void RequireDirectory_NeverThrowsAnythingButHyperWardException_AndAcceptedPathsReallyAreUnderTheRoot()
    {
        int accepted = 0, viaLink = 0;
        Fuzz.Run("pathpolicy.directory", (rng, _, describe) =>
        {
            var input = MakePath(rng, "");
            describe(input);
            string? result = null;
            var refused = Refused(() => result = _policy.RequireDirectory(input, "fuzz"));
            if (refused is not null)
            {
                Assert.True(refused.Code is ErrorCode.InvalidArgument or ErrorCode.PolicyDenied, "unexpected code " + refused.Code);
                return;
            }

            accepted++;
            AssertAcceptedIsSafe(input, result!);
            viaLink += result!.Contains("\\inner\\", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        });
        Assert.True(accepted >= Fuzz.Iterations / 40, $"only {accepted} of {Fuzz.Iterations} generated paths were accepted, so the property was barely exercised");
        _ = viaLink;
    }

    [Fact]
    public void RequireFile_AcceptsOnlyTheExtensionAndOnlyPathsReallyUnderTheRoot()
    {
        var accepted = 0;
        Fuzz.Run("pathpolicy.file", (rng, _, describe) =>
        {
            var input = MakePath(rng, ".vhdx");
            describe(input);
            string? result = null;
            var refused = Refused(() => result = _policy.RequireFile(input, ".vhdx", "fuzz"));
            if (refused is not null)
            {
                Assert.True(refused.Code is ErrorCode.InvalidArgument or ErrorCode.PolicyDenied, "unexpected code " + refused.Code);
                return;
            }

            accepted++;
            Assert.EndsWith(".vhdx", result!, StringComparison.OrdinalIgnoreCase);
            Assert.True(Path.GetFileName(result!).Length > ".vhdx".Length, "a file with no name");
            AssertAcceptedIsSafe(input, result!);
        });
        Assert.True(accepted >= Fuzz.Iterations / 40, $"only {accepted} of {Fuzz.Iterations} generated paths were accepted");
    }

    [Fact]
    public void NoRoots_RefuseEveryGeneratedPath()
    {
        Fuzz.Run("pathpolicy.noroots", (rng, _, describe) =>
        {
            var input = MakePath(rng, ".vhdx");
            describe(input);
            var ex = Refused(() => PathPolicy.None.RequireFile(input, ".vhdx", "fuzz")) ?? throw new Xunit.Sdk.XunitException("accepted with no roots");
            Assert.True(ex.Code is ErrorCode.InvalidArgument or ErrorCode.PolicyDenied);
            ex = Refused(() => PathPolicy.None.RequireDirectory(input, "fuzz")) ?? throw new Xunit.Sdk.XunitException("accepted with no roots");
            Assert.True(ex.Code is ErrorCode.InvalidArgument or ErrorCode.PolicyDenied);
        });
    }

    [Fact]
    public void Shape_AcceptsExactlyWhatTheDocumentedRulesAllow()
    {
        var accepted = 0;
        Fuzz.Run("pathpolicy.shape", (rng, _, describe) =>
        {
            var input = rng.Next(8) == 0 ? null : MakePath(rng, rng.OneIn(2) ? ".vhdx" : "");
            describe(input ?? "<null>");
            string? result = null;
            var refused = Refused(() => result = CallShape(input));
            var violation = input is null ? "null" : ShapeViolation(input);
            if (violation is not null)
            {
                Assert.True(refused is not null, $"accepted a path that breaks a documented rule ({violation})");
                Assert.Equal(ErrorCode.InvalidArgument, refused!.Code);
                return;
            }

            Assert.True(refused is null, "refused a well-formed path: " + refused?.Message);
            accepted++;
            // The accepted text is exactly what the file system will see: nothing was folded, collapsed or resolved by GetFullPath.
            // The one exception is a '~': GetFullPath expands 8.3 short names of files that exist, and then takes their on-disk case.
            Assert.Equal(input!.TrimEnd('\\'), result!.TrimEnd('\\'), ignoreCase: input.Contains('~'));
        });
        Assert.True(accepted >= Fuzz.Iterations / 40, $"only {accepted} of {Fuzz.Iterations} generated paths passed the shape rules");
    }

    [Fact]
    public void NormalizeRoot_NeverThrowsAnythingButHyperWardException_AndAcceptsOnlyRealDirectoryShapedRoots()
    {
        var accepted = 0;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Fuzz.Run("pathpolicy.root", (rng, _, describe) =>
        {
            var input = MakePath(rng, "");
            var drive = rng.Next(5) switch { 0 => DriveType.Network, 1 => DriveType.Removable, 2 => DriveType.CDRom, _ => DriveType.Fixed };
            describe($"{input} (drive type {drive})");
            string? result = null;
            var refused = Refused(() => result = PathPolicy.NormalizeRoot(input, _ => drive));
            if (refused is not null)
            {
                Assert.Equal(ErrorCode.InvalidArgument, refused.Code);
                return;
            }

            accepted++;
            Assert.True(drive == DriveType.Fixed, "accepted a root on a " + drive + " drive");
            Assert.Null(ShapeViolation(input));
            Assert.True(result!.Length > 3, "accepted a whole drive");
            Assert.False(result.EndsWith('\\'), "kept a trailing separator");
            Assert.Matches(@"^[A-Za-z]:\\", result);
            Assert.False(result.Equals(windows, StringComparison.OrdinalIgnoreCase) || result.StartsWith(windows.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase), "accepted the Windows directory or below it");
            Assert.Equal(PathPolicy.NormalizeRoot(result, _ => drive), result);
        });
        Assert.True(accepted >= Fuzz.Iterations / 100, $"only {accepted} roots were accepted");
    }

    [Fact]
    public void Parse_OfRandomRootLists_ThrowsOnlyHyperWardException_AndKeepsOnlyNormalisedRoots()
    {
        Fuzz.Run("pathpolicy.parse", (rng, _, describe) =>
        {
            var text = string.Join(rng.Pick(";", "; ", ";;", " ; "), Enumerable.Range(0, rng.Between(0, 4)).Select(_ => MakePath(rng, "")));
            describe(text);
            PathPolicy? parsed = null;
            var refused = Refused(() => parsed = PathPolicy.Parse(text));
            if (refused is not null)
            {
                Assert.Equal(ErrorCode.InvalidArgument, refused.Code);
                return;
            }

            foreach (var root in parsed!.Roots)
            {
                Assert.Null(ShapeViolation(root));
                Assert.True(root.Length > 3 && !root.EndsWith('\\'));
            }
        });
    }

    // ---- Fixed cases the generator can only hit by luck ----------------------------------------------------------------------

    [Fact]
    public void AJunctionOutOfTheRootIsRefusedWhateverFollowsIt()
    {
        foreach (var tail in new[] { @"junc\x.vhdx", @"junc\new.vhdx", @"junc\sub\deeper\f.vhdx" })
        {
            var ex = Assert.IsType<HyperWardException>(Record.Exception(() => _policy.RequireFile(Path.Combine(_root, tail), ".vhdx", "t")));
            Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        }
    }

    [Fact]
    public void ADanglingJunctionAndASiblingWithTheRootsNameAsAPrefixAreRefused()
    {
        Assert.Equal(ErrorCode.PolicyDenied, Assert.IsType<HyperWardException>(Record.Exception(() => _policy.RequireFile(Path.Combine(_root, "dangling", "f.vhdx"), ".vhdx", "t"))).Code);
        Assert.Equal(ErrorCode.PolicyDenied, Assert.IsType<HyperWardException>(Record.Exception(() => _policy.RequireFile(Path.Combine(_root + "x", "x.vhdx"), ".vhdx", "t"))).Code);
    }

    [Fact]
    public void AJunctionInsideTheRootIsAccepted_AndResolvedToWhereItLeads()
    {
        var through = _policy.RequireFile(Path.Combine(_root, "inner", "file.vhdx"), ".vhdx", "t");
        Assert.Equal(Path.Combine(_root, "sub", "file.vhdx"), through, ignoreCase: true);
    }
}

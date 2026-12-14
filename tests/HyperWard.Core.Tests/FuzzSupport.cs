using System.Diagnostics;
using System.Globalization;
using System.Text;
using Xunit.Sdk;

namespace HyperWard.Core.Tests;

/// <summary>
/// A deterministic generator for the seeded property tests. The algorithm is written out here (splitmix64) instead of using
/// <see cref="Random"/>, whose sequence the runtime does not promise to keep, so a seed printed in a failure reproduces on any build.
/// </summary>
public sealed class FuzzRng(ulong seed)
{
    private ulong _state = seed;

    /// <summary>The next 64 random bits.</summary>
    public ulong NextU64()
    {
        _state += 0x9E3779B97F4A7C15UL;
        var z = _state;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>A number in [0, max).</summary>
    public int Next(int max) => max <= 1 ? 0 : (int)(NextU64() % (ulong)max);

    /// <summary>A number in [min, max].</summary>
    public int Between(int min, int max) => min + Next(max - min + 1);

    /// <summary>True with probability one in <paramref name="n"/>.</summary>
    public bool OneIn(int n) => Next(n) == 0;

    /// <summary>One of the items.</summary>
    public T Pick<T>(IReadOnlyList<T> items) => items[Next(items.Count)];

    /// <summary>One of the items.</summary>
    public T Pick<T>(params T[] items) => items[Next(items.Length)];

    /// <summary>A GUID made from the generator, so it is reproducible.</summary>
    public Guid NextGuid()
    {
        var bytes = new byte[16];
        BitConverter.GetBytes(NextU64()).CopyTo(bytes, 0);
        BitConverter.GetBytes(NextU64()).CopyTo(bytes, 8);
        return new Guid(bytes);
    }

    /// <summary>A string of <paramref name="length"/> characters drawn from <paramref name="alphabet"/>.</summary>
    public string Text(string alphabet, int length)
    {
        var sb = new StringBuilder(length);
        for (var i = 0; i < length; i++)
        {
            sb.Append(alphabet[Next(alphabet.Length)]);
        }

        return sb.ToString();
    }
}

/// <summary>
/// Settings and helpers shared by the seeded property tests. The seed is fixed (override with HYPERWARD_FUZZ_SEED), every
/// iteration gets its own generator derived from the seed and the iteration number, and a failure names both, so
/// <c>HYPERWARD_FUZZ_SEED=… </c> with the printed iteration replays it. The iteration count is one constant,
/// <see cref="Iterations"/>, that HYPERWARD_FUZZ_ITERATIONS replaces.
/// </summary>
public static class Fuzz
{
    /// <summary>The iteration count when HYPERWARD_FUZZ_ITERATIONS is not set. Each test runs in a few seconds at this value.</summary>
    public const int DefaultIterations = 1500;

    /// <summary>The seed when HYPERWARD_FUZZ_SEED is not set.</summary>
    public const ulong DefaultSeed = 0x48595045_52574152UL;

    /// <summary>How many random cases each test makes.</summary>
    public static int Iterations { get; } = EnvInt("HYPERWARD_FUZZ_ITERATIONS", DefaultIterations);

    /// <summary>The seed every area derives its generators from.</summary>
    public static ulong Seed { get; } = (ulong)EnvLong("HYPERWARD_FUZZ_SEED", unchecked((long)DefaultSeed));

    private static int EnvInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : fallback;

    private static long EnvLong(string name, long fallback) =>
        long.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : fallback;

    /// <summary>The generator for one iteration of one area: stable across runs for a given seed.</summary>
    public static FuzzRng For(string area, int iteration)
    {
        // FNV-1a of the area name, so adding a test never moves another test's sequence.
        var h = 14695981039346656037UL;
        foreach (var c in area)
        {
            h = (h ^ c) * 1099511628211UL;
        }

        return new FuzzRng(Seed ^ h ^ ((ulong)iteration * 0x2545F4914F6CDD1DUL));
    }

    /// <summary>
    /// Runs <paramref name="body"/> <see cref="Iterations"/> times (or <paramref name="count"/>). A failure is rethrown with the area,
    /// the seed, the iteration and whatever <paramref name="describe"/> says the case was, because an assertion message alone
    /// cannot say which random case produced it.
    /// </summary>
    public static void Run(string area, Action<FuzzRng, int, Action<string>> body, int? count = null)
    {
        for (var i = 0; i < (count ?? Iterations); i++)
        {
            var rng = For(area, i);
            var what = "";
            try
            {
                body(rng, i, s => what = s);
            }
            catch (Exception ex) when (ex is not XunitException || !ex.Message.StartsWith("[fuzz ", StringComparison.Ordinal))
            {
                throw new XunitException($"[fuzz {area} seed={Seed} iteration={i}] case: {Show(what)}\n{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            }
        }
    }

    /// <summary>Text with every non-printable-ASCII character shown as a \u escape, shortened to a readable length.</summary>
    public static string Show(string? s, int max = 300)
    {
        if (s is null)
        {
            return "<null>";
        }

        var sb = new StringBuilder();
        foreach (var c in s)
        {
            if (sb.Length >= max)
            {
                sb.Append($"…(+{s.Length - max} more chars, {s.Length} total)");
                break;
            }

            if (c is >= ' ' and <= '~')
            {
                sb.Append(c);
            }
            else
            {
                sb.Append($"\\u{(int)c:x4}");
            }
        }

        return sb.ToString();
    }

    /// <summary>Runs a short cmd.exe command line (for mklink /J), which needs no privilege.</summary>
    public static void Cmd(string line)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c " + line) { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
    }
}

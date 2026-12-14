using System.Text;
using System.Text.RegularExpressions;

namespace HyperWard.Core;

/// <summary>Settings for <see cref="CliIsoInspector"/>.</summary>
public sealed class CliIsoInspectorOptions
{
    /// <summary>The environment variable that names the executable.</summary>
    public const string ExeVariable = "HYPERWARD_ISOKIT_CLI";

    /// <summary>The environment variable that sets <see cref="Timeout"/>, in milliseconds.</summary>
    public const string TimeoutVariable = "HYPERWARD_ISOKIT_CLI_TIMEOUT_MS";

    /// <summary>The longest wall-clock time one inspection may take before the process tree is killed.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>The most standard output read; one byte more kills the process.</summary>
    public int MaxOutputBytes { get; init; } = 64 * 1024;

    /// <summary>Per-process memory limit of the job the child runs in.</summary>
    public long MaxProcessMemoryBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>Refuse an executable somebody other than SYSTEM, Administrators, TrustedInstaller or the service account may replace (see <see cref="CliVhdInspectorOptions.RequireProtectedLocation"/>).</summary>
    public bool RequireProtectedLocation { get; init; } = true;
}

/// <summary>
/// Runs <c>isokit info &lt;image&gt;</c> as a confined child process (the same supervisor as <see cref="CliVhdInspector"/>) to
/// refuse a file that is not an ISO 9660 volume. The verdict is the exit status: 0 accepted, 1 refused. The output is untrusted
/// (it quotes volume identifiers from the file), is never shown to anybody, and is only checked to have the shape
/// <c>isokit info</c> prints, so a configured program that is not isokit and exits 0 for everything accepts nothing. isokit reads
/// ISO 9660 only: an image that carries UDF alone (some Windows installation media) is refused.
/// </summary>
public sealed partial class CliIsoInspector : IIsoInspector
{
    private const string Name = "ISO inspector";

    private readonly string _exe;
    private readonly CliIsoInspectorOptions _options;

    /// <summary>Creates an inspector for the executable at <paramref name="exePath"/>.</summary>
    /// <exception cref="HyperWardException">With <see cref="ErrorCode.InvalidArgument"/> if the path is not an absolute path to an existing file, or is writable by non-administrators.</exception>
    public CliIsoInspector(string exePath, CliIsoInspectorOptions? options = null)
    {
        _options = options ?? new CliIsoInspectorOptions();
        if (_options.Timeout < TimeSpan.FromMilliseconds(100) || _options.Timeout > TimeSpan.FromMinutes(5))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "The ISO inspector timeout must be between 100 ms and 5 minutes.");
        }

        _exe = CliVhdInspector.ValidateExecutable(exePath, _options.RequireProtectedLocation, Name);
    }

    /// <summary>
    /// <see cref="NoIsoInspector"/> when <paramref name="exePath"/> is null or blank, the CLI inspector when it is valid, and, when
    /// the setting is present but unusable, an inspector that refuses every image: the operator asked for a check.
    /// </summary>
    public static IIsoInspector FromSettings(string? exePath, string? timeoutMs = null)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return NoIsoInspector.Instance;
        }

        try
        {
            var options = new CliIsoInspectorOptions();
            if (!string.IsNullOrWhiteSpace(timeoutMs))
            {
                if (!int.TryParse(timeoutMs, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ms))
                {
                    throw new HyperWardException(ErrorCode.InvalidArgument, $"{CliIsoInspectorOptions.TimeoutVariable} must be a whole number of milliseconds.");
                }

                options = new CliIsoInspectorOptions { Timeout = TimeSpan.FromMilliseconds(ms) };
            }

            return new CliIsoInspector(exePath.Trim(), options);
        }
        catch (HyperWardException ex)
        {
            return new RefusingInspector(ex.Message);
        }
    }

    /// <summary>The same, read from HYPERWARD_ISOKIT_CLI and HYPERWARD_ISOKIT_CLI_TIMEOUT_MS.</summary>
    public static IIsoInspector FromEnvironment() =>
        FromSettings(
            Environment.GetEnvironmentVariable(CliIsoInspectorOptions.ExeVariable),
            Environment.GetEnvironmentVariable(CliIsoInspectorOptions.TimeoutVariable));

    /// <inheritdoc />
    public void Inspect(string canonicalPath)
    {
        if (string.IsNullOrEmpty(canonicalPath) || !Path.IsPathFullyQualified(canonicalPath) || canonicalPath.Any(c => c < ' ' || c == '\u007f'))
        {
            throw new IsoFormatException("The image path is not an absolute path.");
        }

        var run = ConfinedProcess.Run(
            _exe,
            ["info", canonicalPath],
            new ConfinedProcess.Limits(Name, "hw-isokit-", _options.Timeout, _options.MaxOutputBytes, _options.MaxProcessMemoryBytes, 1, TimeSpan.FromSeconds(1), null, null));
        switch (run.ExitCode)
        {
            case 0:
                // Latin-1 so that no byte of a hostile volume identifier can make the decode fail; nothing here is shown.
                if (!VolumeSpaceLine().IsMatch(Encoding.Latin1.GetString(run.Output)))
                {
                    throw new HyperWardException(ErrorCode.BackendFailure, "The ISO inspector exited 0 without describing a volume, so its answer is not trusted. Check that the configured program is isokit.");
                }

                return;
            case 1:
                throw new IsoFormatException(
                    "The ISO inspector (isokit) could not read it as an ISO 9660 volume. isokit reads ISO 9660 only, so an image that carries only UDF (some Windows installation media) is refused too. The operator can turn the inspector off.");
            default:
                throw new HyperWardException(ErrorCode.BackendFailure, $"The ISO inspector failed with exit code {run.ExitCode}.");
        }
    }

    // The line isokit's info command prints after the identifiers (isokit src/bin/isokit.rs).
    [GeneratedRegex(@"^volume space: +[0-9]+ blocks\r?$", RegexOptions.Multiline)]
    private static partial Regex VolumeSpaceLine();

    /// <summary>Stands in for a CLI that was configured badly: every image is refused, with the reason.</summary>
    private sealed class RefusingInspector(string reason) : IIsoInspector
    {
        public void Inspect(string canonicalPath) =>
            throw new HyperWardException(ErrorCode.BackendFailure, "The configured ISO inspector is unusable: " + reason);
    }
}

using System.Text;
using System.Text.Json;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// <c>Golden/capabilities.json</c> is the <c>capabilities</c> reply of <see cref="OpCatalog"/> as a file, so that front ends in
/// other repositories (which keep a copy) can check their operation lists against it. After changing the table, run this class
/// once with <c>HYPERWARD_WRITE_GOLDEN=1</c> (that run fails on purpose), review the diff, and run it again without the variable.
/// </summary>
public class CapabilitiesGoldenTests
{
    private const string WriteVariable = "HYPERWARD_WRITE_GOLDEN";

    [Fact]
    public void GoldenFileMatchesTheOperationTable()
    {
        var path = GoldenPath();
        var expected = Render();

        if (Environment.GetEnvironmentVariable(WriteVariable) == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, expected, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            Assert.Fail($"{path} was rewritten because {WriteVariable}=1. Nothing was verified: unset it and run again.");
        }

        Assert.True(File.Exists(path), $"{path} is missing. Run once with {WriteVariable}=1.");

        // A checkout with core.autocrlf=true has CRLF line endings; the content is what is compared.
        var actual = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.True(
            string.Equals(expected, actual, StringComparison.Ordinal),
            $"{path} differs from OpCatalog.ToReply(). Run once with {WriteVariable}=1 and review the diff.");
    }

    private static string Render()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, NewLine = "\n" }))
        {
            OpCatalog.ToReply().WriteTo(writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    private static string GoldenPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "hyperward.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return Path.Combine(dir.FullName, "tests", "HyperWard.Core.Tests", "Golden", "capabilities.json");
    }
}

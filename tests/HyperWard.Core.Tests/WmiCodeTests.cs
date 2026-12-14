using HyperWard.Core;
using HyperWard.Wmi;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>The return-code tables and WQL quoting of the WMI backend. Pure, so they run without Hyper-V.</summary>
public class WmiCodeTests
{
    [Theory]
    [InlineData(32769u, ErrorCode.AccessDenied, "access denied")]
    [InlineData(32770u, ErrorCode.BackendFailure, "not supported")]
    [InlineData(32772u, ErrorCode.Timeout, "timed out")]
    [InlineData(32773u, ErrorCode.InvalidArgument, "invalid parameter")]
    [InlineData(32774u, ErrorCode.InvalidState, "the VM is in use")]
    [InlineData(32775u, ErrorCode.InvalidState, "the VM's state does not allow this")]
    [InlineData(32779u, ErrorCode.InvalidState, "a file is in use")]
    [InlineData(32768u, ErrorCode.BackendFailure, "failed")]
    [InlineData(32771u, ErrorCode.BackendFailure, "failed")]
    [InlineData(32776u, ErrorCode.BackendFailure, "failed")]
    [InlineData(32778u, ErrorCode.BackendFailure, "failed")]
    [InlineData(32780u, ErrorCode.BackendFailure, "failed")]
    [InlineData(2u, ErrorCode.BackendFailure, "failed")]
    [InlineData(1u, ErrorCode.BackendFailure, "failed")]
    [InlineData(3u, ErrorCode.BackendFailure, "failed")]
    [InlineData(4u, ErrorCode.BackendFailure, "failed")]
    [InlineData(5u, ErrorCode.BackendFailure, "failed")]
    [InlineData(6u, ErrorCode.BackendFailure, "failed")]
    [InlineData(4096u, ErrorCode.BackendFailure, "failed")]
    [InlineData(uint.MaxValue, ErrorCode.BackendFailure, "failed")]
    public void MethodFailure_ImageFamily(uint code, ErrorCode expected, string text)
    {
        var ex = WmiBackend.MethodFailure("do it", code, null, WmiBackend.MethodFamily.Image);
        Assert.Equal(expected, ex.Code);
        Assert.Equal($"do it {text} (Hyper-V code {code}).", ex.Message);
    }

    [Theory]
    [InlineData(1u, ErrorCode.NotImplemented, "not supported")]
    [InlineData(2u, ErrorCode.BackendFailure, "failed")]
    [InlineData(3u, ErrorCode.Timeout, "timed out")]
    [InlineData(4u, ErrorCode.InvalidArgument, "invalid or incompatible parameter")]
    [InlineData(5u, ErrorCode.InvalidState, "the VM's state does not allow this")]
    [InlineData(6u, ErrorCode.InvalidArgument, "invalid or incompatible parameter")]
    [InlineData(7u, ErrorCode.BackendFailure, "failed")]
    // The 32768 codes are still understood by the management family, because job errors come back in them.
    [InlineData(32769u, ErrorCode.AccessDenied, "access denied")]
    [InlineData(32770u, ErrorCode.BackendFailure, "not supported")]
    [InlineData(32772u, ErrorCode.Timeout, "timed out")]
    [InlineData(32773u, ErrorCode.InvalidArgument, "invalid parameter")]
    [InlineData(32774u, ErrorCode.InvalidState, "the VM is in use")]
    [InlineData(32775u, ErrorCode.InvalidState, "the VM's state does not allow this")]
    [InlineData(32779u, ErrorCode.InvalidState, "a file is in use")]
    [InlineData(32768u, ErrorCode.BackendFailure, "failed")]
    public void MethodFailure_ManagementFamily(uint code, ErrorCode expected, string text)
    {
        var ex = WmiBackend.MethodFailure("do it", code, null, WmiBackend.MethodFamily.Management);
        Assert.Equal(expected, ex.Code);
        Assert.Equal($"do it {text} (Hyper-V code {code}).", ex.Message);
    }

    [Fact]
    public void MethodFailure_DefaultFamilyIsImage() =>
        Assert.Equal(ErrorCode.BackendFailure, WmiBackend.MethodFailure("x", 1, null).Code);

    [Fact]
    public void MethodFailure_AppendsTheJobsErrorDescription()
    {
        Assert.Equal(
            "attach disk the VM's state does not allow this (Hyper-V code 32775): The file is locked.",
            WmiBackend.MethodFailure("attach disk", 32775, "The file is locked").Message);
        Assert.Equal("x failed (Hyper-V code 9).", WmiBackend.MethodFailure("x", 9, "").Message);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("plain", "plain")]
    [InlineData("O'Brien", "O\\'Brien")]
    [InlineData("a\\b", "a\\\\b")]
    [InlineData("C:\\dir\\", "C:\\\\dir\\\\")]
    [InlineData("\\'", "\\\\\\'")]
    [InlineData("''", "\\'\\'")]
    [InlineData("x' OR Name LIKE '%", "x\\' OR Name LIKE \\'%")]
    [InlineData("say \"hi\"", "say \"hi\"")]
    [InlineData("100%_done", "100%_done")]
    [InlineData("line1\nline2", "line1\nline2")]
    [InlineData("ünï ' 名前", "ünï \\' 名前")]
    public void WqlString_EscapesBackslashFirst_ThenQuote(string value, string expected) =>
        Assert.Equal(expected, WmiBackend.WqlString(value));

    [Theory]
    [InlineData("O'Brien")]
    [InlineData("\\")]
    [InlineData("\\'")]
    [InlineData("a'b\\c'd\\")]
    [InlineData("'; DROP --")]
    public void WqlString_RoundTripsThroughAWqlUnescape_AndNeverLeavesABareQuote(string value)
    {
        var escaped = WmiBackend.WqlString(value);

        // Walk the literal the way a WQL lexer does: a backslash takes the next character, a bare quote ends the literal.
        var decoded = new System.Text.StringBuilder();
        for (var i = 0; i < escaped.Length; i++)
        {
            Assert.NotEqual('\'', escaped[i]);
            if (escaped[i] == '\\')
            {
                i++;
                Assert.True(i < escaped.Length, "a trailing backslash would swallow the closing quote");
            }

            decoded.Append(escaped[i]);
        }

        Assert.Equal(value, decoded.ToString());
    }
}

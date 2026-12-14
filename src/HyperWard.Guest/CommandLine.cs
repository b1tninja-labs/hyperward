using System.Text;

namespace HyperWard.Guest;

/// <summary>Builds a Windows command line that the MS C runtime parses back into the same argv.</summary>
public static class CommandLine
{
    /// <summary>
    /// Quotes and joins arguments. This mirrors Python's <c>subprocess.list2cmdline</c>, which the
    /// spike client used and the agent tests were written against.
    /// </summary>
    public static string Join(IEnumerable<string> args)
    {
        var result = new StringBuilder();
        foreach (var arg in args)
        {
            if (result.Length > 0)
            {
                result.Append(' ');
            }

            var needQuote = arg.Length == 0 || arg.Contains(' ') || arg.Contains('\t');
            if (needQuote)
            {
                result.Append('"');
            }

            var backslashes = 0;
            foreach (var c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    // Backslashes before a quote are escaped, then the quote itself.
                    result.Append('\\', backslashes * 2).Append("\\\"");
                    backslashes = 0;
                }
                else
                {
                    result.Append('\\', backslashes).Append(c);
                    backslashes = 0;
                }
            }

            // Backslashes before the closing quote are doubled so they stay literal.
            result.Append('\\', needQuote ? backslashes * 2 : backslashes);
            if (needQuote)
            {
                result.Append('"');
            }
        }

        return result.ToString();
    }
}

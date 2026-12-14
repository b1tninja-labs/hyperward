using System.Globalization;
using System.Text;

namespace HyperWard.Gui.ViewModels;

/// <summary>
/// Makes text that came from the host, a file or a guest safe to show: the rules of <c>_clean</c> in
/// <c>python/hyperward/mcp_server.py</c>. A character that is invisible, draws as a blank, reorders or breaks the line becomes a
/// visible escape such as <c>\u202e</c>, and a long string is cut and says so. Ordinary text in any script is unchanged.
/// Every VM name, path and broker message shown on screen goes through here; requests still carry the original.
/// </summary>
public static class DisplayText
{
    public const int MaxFieldChars = 300;

    public static string Clean(string? value, int limit = MaxFieldChars)
    {
        if (value is null)
        {
            return "";
        }

        var text = new StringBuilder(Math.Min(value.Length, limit));
        var taken = 0;
        var dropped = 0;
        for (var i = 0; i < value.Length; i++)
        {
            var pair = char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]);
            var code = pair ? char.ConvertToUtf32(value[i], value[i + 1]) : value[i];
            if (taken++ >= limit)
            {
                dropped++;
            }
            else if (MustEscape(code))
            {
                text.Append(code <= 0xFFFF ? $"\\u{code:x4}" : $"\\U{code:x8}");
            }
            else
            {
                text.Append(value, i, pair ? 2 : 1);
            }

            if (pair)
            {
                i++;
            }
        }

        if (dropped > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $"...[truncated, {dropped} more characters]");
        }

        return text.ToString();
    }

    private static bool MustEscape(int code)
    {
        if (code is 0x00A0 or 0x034F or 0x115F or 0x1160 or 0x202F or 0x205F or 0x2800 or 0x3000 or 0x3164 or 0xFFA0
            or (>= 0x2000 and <= 0x200A) or (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0100 and <= 0xE01EF))
        {
            return true;
        }

        return CharUnicodeInfo.GetUnicodeCategory(code) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
            or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
    }
}

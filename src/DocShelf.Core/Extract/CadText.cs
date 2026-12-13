using System.Text;
using System.Text.RegularExpressions;

namespace DocShelf.Extract;

/// <summary>Turns the text of a CAD drawing into what is written on the sheet: no formatting codes, symbols spelled out.</summary>
public static partial class CadText
{
    [GeneratedRegex(@"\\S([^;^/#]*)[/^#]([^;]*);")]
    private static partial Regex Stacked();

    [GeneratedRegex(@"\\[AaCcFfHhQqTtWwpP][^;\\]*;|\\[LlOoKk]")]
    private static partial Regex Codes();

    [GeneratedRegex(@"\\U\+([0-9A-Fa-f]{4})")]
    private static partial Regex Unicode();

    [GeneratedRegex(@"%%(\d{3})")]
    private static partial Regex Decimal();

    public static string Clean(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var s = raw;
        // escaped backslash / braces first, so that they are not taken for codes
        s = s.Replace("\\\\", "\u0001").Replace("\\{", "\u0002").Replace("\\}", "\u0003");
        s = Unicode().Replace(s, m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
        s = Stacked().Replace(s, m => m.Groups[1].Value + "/" + m.Groups[2].Value);
        // paragraph breaks (\P; \p...; is paragraph formatting and goes with the other codes) and non-breaking spaces
        s = s.Replace("\\P", "\n").Replace("\\~", " ");
        s = Codes().Replace(s, "");
        s = s.Replace("{", "").Replace("}", "");
        s = s.Replace("\u0001", "\\").Replace("\u0002", "{").Replace("\u0003", "}");
        // TEXT control codes: %%c diameter, %%d degree, %%p plus-minus, %%u / %%o underline and overline toggles
        s = s.Replace("%%c", "Ø", StringComparison.OrdinalIgnoreCase).Replace("%%d", "°", StringComparison.OrdinalIgnoreCase)
             .Replace("%%p", "±", StringComparison.OrdinalIgnoreCase);
        s = s.Replace("%%u", "", StringComparison.OrdinalIgnoreCase).Replace("%%o", "", StringComparison.OrdinalIgnoreCase)
             .Replace("%%k", "", StringComparison.OrdinalIgnoreCase);
        s = Decimal().Replace(s, m => ((char)int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ToString());
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s) if (ch >= ' ' || ch is '\n' or '\t') sb.Append(ch);
        return sb.ToString();
    }
}

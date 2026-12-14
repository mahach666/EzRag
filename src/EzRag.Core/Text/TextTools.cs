using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Lucene.Net.Tartarus.Snowball.Ext;

namespace EzRag.Text;

/// <summary>
/// Text normalisation for the keyword index: Russian/English stemming and code-like tokens.
/// Standards and clause numbers ("GOST R 21.101-2020", "clause 5.2.3") matter a lot in regulations, so a token such
/// as <c>21.101-2020</c> is indexed whole (as <c>21_101_2020</c>) and also as its parts.
/// A hyphenated word (<c>e-mail</c>) is also indexed written together (<c>email</c>), so either spelling finds either.
/// </summary>
public static partial class TextTools
{
    [GeneratedRegex(@"\w+(?:[.\-/,]\w+)*")]
    private static partial Regex TokenRx();

    [GeneratedRegex(@"[.\-/,]")]
    private static partial Regex SplitRx();

    [GeneratedRegex(@"[а-яА-ЯёЁ]")]
    private static partial Regex CyrRx();

    private static readonly ThreadLocal<RussianStemmer> Ru = new(() => new RussianStemmer());
    private static readonly ThreadLocal<EnglishStemmer> En = new(() => new EnglishStemmer());
    private static readonly ConcurrentDictionary<string, string> StemCache = new();

    private static string Norm(string s) => s.ToLowerInvariant().Replace('ё', 'е');

    private static string Stem(string word)
    {
        if (word.All(char.IsAsciiDigit)) return word;
        if (StemCache.TryGetValue(word, out var hit)) return hit;
        string result;
        if (CyrRx().IsMatch(word)) result = Run(Ru.Value!, word);
        else if (word.All(char.IsAsciiLetter)) result = Run(En.Value!, word);
        else result = word;
        if (StemCache.Count > 50_000) StemCache.Clear();
        StemCache[word] = result;
        return result;
    }

    private static string Run(Lucene.Net.Tartarus.Snowball.SnowballProgram stemmer, string word)
    {
        stemmer.SetCurrent(word);
        stemmer.Stem();
        return stemmer.Current;
    }

    /// <summary>Tokens for indexing and querying (the same function on both sides).</summary>
    public static List<string> Tokens(string text)
    {
        var output = new List<string>();
        foreach (Match m in TokenRx().Matches(Norm(text)))
        {
            var raw = m.Value;
            var parts = SplitRx().Split(raw).Where(p => p.Length > 0).ToArray();
            if (parts.Length > 1 && raw.Any(char.IsDigit)) output.Add(string.Join('_', parts)); // whole code: 21_101_2020
            foreach (var p in parts) output.Add(Stem(p));
            // "e-mail" must meet "email" (and "on-line" "online"): a hyphenated word of letters is also indexed written together
            if (parts.Length is >= 2 and <= 3 && raw.Contains('-') && !raw.Any(c => char.IsDigit(c) || c == '_' || c is '.' or '/' or ',') && parts.All(p => p.All(char.IsLetter)) && parts.Any(p => p.Length > 1))
                output.Add(Stem(string.Concat(parts)));
        }
        return output;
    }

    public static string FtsBody(string text) => string.Join(' ', Tokens(text));

    /// <summary>OR-query over distinct tokens; BM25 ranks documents that match more of them higher.</summary>
    public static string FtsQuery(string text, int limit = 24)
    {
        var seen = new List<string>();
        var set = new HashSet<string>();
        foreach (var t in Tokens(text))
        {
            if ((t.Length > 1 || t.All(char.IsAsciiDigit)) && set.Add(t)) seen.Add(t);
        }
        return string.Join(" OR ", seen.Take(limit).Select(t => '"' + t.Replace("\"", "") + '"'));
    }

    /// <summary>
    /// The part of a long fragment to show for a query: the run of whole lines (at most <paramref name="n"/> characters) that has the
    /// most of the query's words, with "…" where something was left out. A hit is a chunk of up to a few thousand characters, and the
    /// words that made it a hit are often not in its first lines (a method in the middle of a script, a row of a long table).
    /// A fragment that fits is returned as it is.
    /// </summary>
    public static string Snippet(string text, string query, int n)
    {
        text = text.Trim();
        if (text.Length <= n) return text;
        var wanted = Tokens(query).Where(t => t.Length > 1 || t.All(char.IsAsciiDigit)).ToHashSet();
        var lines = text.Split('\n');
        if (wanted.Count == 0 || lines.Length < 2) return Clip(text, n);

        var found = lines.Select(l => Tokens(l).Where(wanted.Contains).ToList()).ToArray();
        (int Start, int End, int Distinct, int Total) best = (0, 0, -1, -1);
        for (var start = 0; start < lines.Length; start++)
        {
            var size = 0;
            var end = start;
            while (end < lines.Length && (end == start || size + lines[end].Length + 1 <= n)) { size += lines[end].Length + 1; end++; }
            var window = found.Skip(start).Take(end - start).SelectMany(x => x).ToList();
            var distinct = window.Distinct().Count();
            if (distinct > best.Distinct || (distinct == best.Distinct && window.Count > best.Total)) best = (start, end, distinct, window.Count);
            if (end == lines.Length) break; // later starts only lose lines
        }
        if (best.Distinct <= 0) return Clip(text, n);
        var shown = string.Join('\n', lines.Skip(best.Start).Take(best.End - best.Start)).TrimEnd();
        if (shown.Length > n) shown = Clip(shown, n); // one line longer than the limit
        return (best.Start > 0 ? "…\n" : "") + shown + (best.End < lines.Length ? "\n…" : "");
    }

    public static string Clip(string text, int n)
    {
        text = text.Trim();
        if (text.Length <= n) return text;
        var cut = text[..n];
        var space = cut.LastIndexOf(' ');
        if (space > 0) cut = cut[..space];
        return cut + "…";
    }
}

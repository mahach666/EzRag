using System.Security.Cryptography;
using System.Text;
using EzRag.Storage;

namespace EzRag.Rules;

/// <summary>The rules a model receives: the text, how many files it holds and what did not fit.</summary>
/// <param name="Text">The text for the model (the same for the MCP tool, the resource and the REST call).</param>
/// <param name="Count">Rule files whose text is in <paramref name="Text"/>.</param>
/// <param name="TotalFiles">Rule files that are indexed (shown or not).</param>
/// <param name="Truncated">Some indexed rule files did not fit into the limit.</param>
/// <param name="Chars">Length of <paramref name="Text"/>.</param>
/// <param name="NotShown">Indexed rule files left out because they did not fit.</param>
/// <param name="NotIndexed">Rule files without indexed text yet: the models cannot see them.</param>
/// <param name="Version">The first 8 hex digits of the SHA-256 of the text; changes whenever the text changes.</param>
public sealed record RuleSet(
    string Text, int Count, int TotalFiles, bool Truncated, int Chars,
    IReadOnlyList<string> NotShown, IReadOnlyList<string> NotIndexed, string Version);

/// <summary>
/// Documents marked as rules are not searched for: their text goes to the model at the start of every session, like the
/// instructions of a project or an always-on rule of an editor.
/// </summary>
public static class RuleBook
{
    public const int DefaultMaxChars = 20_000;
    public const int MinMaxChars = 1_000;
    public const int MaxMaxChars = 200_000;

    /// <summary>The whole text when no file is a rule (clients compare with it).</summary>
    public const string None = "No rules are set.";

    public const string Preamble =
        "These are the standing rules of this library, set by its owner. They are binding: apply them to every action and every answer " +
        "(writing, editing, reviewing, calculating), not only to questions about the documents, and follow them before anything found by search. " +
        "Documents found by search are reference material.";

    public static int ClampMaxChars(int? requested) => Math.Clamp(requested ?? DefaultMaxChars, MinMaxChars, MaxMaxChars);

    /// <summary>The rule files, in name order, whole files only. A file that does not fit is left out and named at the end.</summary>
    public static RuleSet Build(Database db, int? maxChars = null)
    {
        var limit = ClampMaxChars(maxChars);
        var files = db.ListFiles().Where(f => f.Mode == FileModes.Rule)
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.Name, StringComparer.Ordinal).ToList();

        var sections = new List<(string Name, string Body)>();
        var notIndexed = new List<string>();
        foreach (var f in files)
        {
            var chunks = db.FileChunks(f.Id);
            var body = Render(chunks);
            if (body.Length == 0) notIndexed.Add(f.Name);
            else sections.Add((f.Name, $"## {f.Name}\n\n{body}"));
        }
        if (sections.Count == 0) return new RuleSet(None, 0, 0, false, None.Length, [], notIndexed, Hash(None));

        var text = new StringBuilder(Preamble);
        var shown = 0;
        var left = new List<string>();
        foreach (var (name, body) in sections)
        {
            // greedy on purpose: a huge file must not hide the small ones after it
            if (text.Length + 2 + body.Length <= limit) { text.Append("\n\n").Append(body); shown++; }
            else left.Add(name);
        }
        if (left.Count > 0)
            text.Append("\n\n").Append(left.Count).Append(left.Count == 1 ? " more rule file" : " more rule files")
                .Append(" not shown: ").Append(string.Join(", ", left)).Append("; use search/read_file");
        var result = text.ToString();
        return new RuleSet(result, shown, sections.Count, left.Count > 0, result.Length, left, notIndexed, Hash(result));
    }

    /// <summary>Names of the files that are rules, for a short notice in the server instructions.</summary>
    public static List<string> RuleFileNames(Database db) =>
        db.ListFiles().Where(f => f.Mode == FileModes.Rule && f.ChunkCount > 0)
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Select(f => f.Name).ToList();

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..8].ToLowerInvariant();

    /// <summary>
    /// The text of a file as its fragments hold it: the section titles come back as headings (one level below the file's own
    /// heading), then the paragraphs, tables and code. Pictures are left out unless the file has nothing else.
    /// </summary>
    private static string Render(List<ChunkRow> chunks)
    {
        var use = chunks.Where(c => c.Kind != "figure").ToList();
        if (use.Count == 0) use = chunks;
        var parts = new List<string>();
        var shownPath = Array.Empty<string>();
        foreach (var c in use)
        {
            var text = c.Text.Trim();
            if (text.Length == 0) continue;
            if (c.Heading.Length > 0)
            {
                // a title that only lives in the path of the fragments below it (nothing stands directly under it) is written out too
                var path = c.Heading.Split(" › ");
                var same = 0;
                while (same < path.Length && same < shownPath.Length && path[same] == shownPath[same]) same++;
                for (var i = same; i < path.Length; i++) parts.Add(new string('#', Math.Min(6, 3 + i)) + " " + path[i]);
                shownPath = path;
            }
            parts.Add(c.Kind == "code" ? $"```\n{text}\n```" : text);
        }
        return string.Join("\n\n", parts);
    }
}

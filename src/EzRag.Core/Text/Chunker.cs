using System.Text;
using System.Text.RegularExpressions;
using EzRag.Extract;
using EzRag.Storage;

namespace EzRag.Text;

/// <summary>Turns extracted blocks into searchable chunks that keep their page, heading and image.</summary>
public static partial class Chunker
{
    public const int MaxChars = 2200;
    public const int MinChars = 350;
    public const int TableMaxChars = 4500;
    public const int CodeMaxLines = 90;
    /// <summary>A window of code is also cut by size: 90 long lines are far more than one search hit can show.</summary>
    public const int CodeMaxChars = 2200;
    public const int CodeOverlap = 8;

    [GeneratedRegex(@"(?<=[.!?;:])\s+|\n+")]
    private static partial Regex SentenceRx();

    public static List<string> SplitLong(string text, int limit)
    {
        if (text.Length <= limit) return [text];
        var parts = new List<string>();
        var cur = "";
        foreach (var s in SentenceRx().Split(text))
        {
            if (s.Length > limit) // a monster sentence: hard wrap
            {
                if (cur.Length > 0) { parts.Add(cur); cur = ""; }
                for (var i = 0; i < s.Length; i += limit) parts.Add(s.Substring(i, Math.Min(limit, s.Length - i)));
                continue;
            }
            if (cur.Length > 0 && cur.Length + s.Length + 1 > limit)
            {
                parts.Add(cur);
                var tail = cur[Math.Max(0, cur.Length - 200)..];
                var sp = tail.IndexOf(' ');
                cur = (sp >= 0 ? tail[(sp + 1)..] : "") + " " + s;
            }
            else
            {
                cur = cur.Length > 0 ? (cur + " " + s).Trim() : s;
            }
        }
        if (cur.Length > 0) parts.Add(cur);
        return parts;
    }

    public static List<string> SplitTable(string md, int limit)
    {
        if (md.Length <= limit) return [md];
        var lines = md.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        List<string> head = [];
        var body = lines;
        if (lines.Count >= 2 && lines[1].Replace("|", "").Replace(":", "").Trim().All(c => c is '-' or ' '))
        {
            head = lines.Take(2).ToList();
            body = lines.Skip(2).ToList();
        }
        var headSize = head.Sum(x => x.Length + 1);
        var output = new List<string>();
        List<string> cur = [];
        var size = headSize;
        foreach (var line in body)
        {
            if (cur.Count > 0 && size + line.Length + 1 > limit)
            {
                output.Add(string.Join('\n', head.Concat(cur)));
                cur = [];
                size = headSize;
            }
            cur.Add(line);
            size += line.Length + 1;
        }
        if (cur.Count > 0) output.Add(string.Join('\n', head.Concat(cur)));
        return output;
    }

    /// <summary>Windows of lines; prefer to cut at blank lines. Returns (text, first line number).</summary>
    public static List<(string Text, int FirstLine)> SplitCode(string text)
    {
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (lines.Count <= CodeMaxLines && text.Length <= CodeMaxChars) return [(text, 1)];
        var output = new List<(string, int)>();
        var start = 0;
        while (start < lines.Count)
        {
            var end = Math.Min(start + CodeMaxLines, lines.Count);
            var chars = 0;
            for (var k = start; k < end; k++)
            {
                chars += lines[k].Length + 1;
                if (chars > CodeMaxChars && k > start) { end = k; break; } // one line is never cut
            }
            var size = end - start;
            if (end < lines.Count)
            {
                for (var k = end; k > start + size / 2; k--)
                {
                    if (string.IsNullOrWhiteSpace(lines[k - 1])) { end = k; break; }
                }
            }
            output.Add((string.Join('\n', lines.Skip(start).Take(end - start)), start + 1));
            if (end >= lines.Count) break;
            start = Math.Max(end - CodeOverlap, start + 1);
        }
        return output;
    }

    public static List<NewChunk> Build(IEnumerable<Block> blocks, string title = "")
    {
        var chunks = new List<NewChunk>();
        var stack = new List<(int Level, string Text)>();
        var buf = new List<string>();
        var bufPages = new List<int>();
        // a heading with nothing under it before the next heading of its own rank (or the end) would vanish:
        // it only lives in the breadcrumb of the chunks below it, so give it a chunk of its own
        (int Level, string Text, int Page)? bare = null;

        string HeadingPath() => string.Join(" › ", stack.Select(h => h.Text));

        void Flush()
        {
            if (buf.Count == 0) return;
            var text = string.Join("\n\n", buf).Trim();
            if (text.Length > 0)
            {
                bare = null;
                foreach (var piece in SplitLong(text, MaxChars))
                {
                    chunks.Add(new NewChunk
                    {
                        Kind = "text", Text = piece, Heading = HeadingPath(),
                        PageFrom = bufPages.Count > 0 ? bufPages.Min() : null,
                        PageTo = bufPages.Count > 0 ? bufPages.Max() : null,
                    });
                }
            }
            buf = [];
            bufPages = [];
        }

        void EmitBare((int Level, string Text, int Page) h)
        {
            // the breadcrumb of a bare heading is the path above it, the heading itself is the text
            var above = string.Join(" › ", stack.Where(x => x.Level < h.Level).Select(x => x.Text));
            chunks.Add(new NewChunk { Kind = "text", Text = h.Text, Heading = above, PageFrom = h.Page > 0 ? h.Page : null, PageTo = h.Page > 0 ? h.Page : null });
            bare = null;
        }

        foreach (var b in blocks)
        {
            switch (b.Type)
            {
                case BlockType.Heading:
                {
                    Flush();
                    var level = Math.Max(1, b.Level);
                    if (bare is { } lone && lone.Level >= level) EmitBare(lone);
                    while (stack.Count > 0 && stack[^1].Level >= level) stack.RemoveAt(stack.Count - 1);
                    if (b.Text.Trim().Length > 0)
                    {
                        stack.Add((level, b.Text.Trim()));
                        bare = (level, b.Text.Trim(), b.Page ?? 0);
                    }
                    break;
                }
                case BlockType.Text:
                {
                    if (b.Text.Trim().Length == 0) break;
                    var size = buf.Sum(x => x.Length);
                    if (size + b.Text.Length > MaxChars && size >= MinChars) Flush();
                    buf.Add(b.Text.Trim());
                    if (b.Page is { } p && p > 0) bufPages.Add(p);
                    break;
                }
                case BlockType.Table:
                {
                    Flush();
                    bare = null;
                    b.Meta.TryGetValue("caption", out var caption);
                    foreach (var part in SplitTable(b.Text, TableMaxChars))
                    {
                        var text = string.IsNullOrEmpty(caption) ? part : caption + "\n" + part;
                        chunks.Add(new NewChunk { Kind = "table", Text = text, Heading = HeadingPath(), PageFrom = b.Page, PageTo = b.Page, Meta = new(b.Meta) });
                    }
                    break;
                }
                case BlockType.Code:
                {
                    Flush();
                    bare = null;
                    var offset = b.Meta.TryGetValue("line_offset", out var lo) && int.TryParse(lo, out var n) ? n : 0;
                    foreach (var (part, line) in SplitCode(b.Text))
                    {
                        var meta = new Dictionary<string, string>(b.Meta) { ["line"] = (line + offset).ToString() };
                        chunks.Add(new NewChunk { Kind = "code", Text = part, Heading = HeadingPath(), PageFrom = b.Page, PageTo = b.Page, Meta = meta });
                    }
                    break;
                }
                case BlockType.Figure or BlockType.PageImage:
                {
                    Flush();
                    var text = b.Text.Trim();
                    if (text.Length == 0) break; // nothing to search by
                    bare = null;
                    chunks.Add(new NewChunk
                    {
                        Kind = b.Type == BlockType.Figure ? "figure" : "page", Text = text, Heading = HeadingPath(),
                        PageFrom = b.Page, PageTo = b.Page, Image = b.Image, Meta = new(b.Meta),
                    });
                    break;
                }
            }
        }
        Flush();
        if (bare is { } last) EmitBare(last);
        foreach (var c in chunks) c.Meta.TryAdd("title", title);
        return chunks;
    }

    /// <summary>What gets embedded: breadcrumb + chunk text (not what gets shown).</summary>
    public static string EmbeddingText(NewChunk chunk, string title)
    {
        var crumbs = string.Join(" › ", new[] { title, chunk.Heading }.Where(x => !string.IsNullOrEmpty(x)));
        var kind = chunk.Kind switch { "figure" => "[figure] ", "table" => "[table] ", "page" => "[page] ", _ => "" };
        return crumbs.Length > 0 ? $"{crumbs}\n{kind}{chunk.Text}" : $"{kind}{chunk.Text}";
    }
}

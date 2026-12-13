using System.Text;
using System.Text.RegularExpressions;

namespace DocShelf.Extract;

/// <summary>Text, Markdown, CSV/TSV and source code: read natively, no heavy dependencies.</summary>
public sealed partial class PlainExtractor : IExtractor
{
    private const long MaxTextBytes = 64L * 1024 * 1024;
    private const int MaxCsvRows = 200_000;

    static PlainExtractor() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public string Name => "text";

    private static readonly Dictionary<string, string> Languages = new()
    {
        [".py"] = "python", [".cs"] = "csharp", [".js"] = "javascript", [".ts"] = "typescript", [".java"] = "java", [".go"] = "go",
        [".rs"] = "rust", [".cpp"] = "cpp", [".c"] = "c", [".h"] = "c", [".sql"] = "sql", [".sh"] = "bash", [".ps1"] = "powershell",
        [".xml"] = "xml", [".xaml"] = "xaml", [".json"] = "json", [".yaml"] = "yaml", [".yml"] = "yaml", [".vb"] = "vb",
        [".pas"] = "pascal", [".php"] = "php", [".rb"] = "ruby", [".kt"] = "kotlin", [".swift"] = "swift",
    };

    /// <summary>UTF-8 (with or without BOM), UTF-16, then the Russian legacy code pages.</summary>
    public static string Decode(byte[] raw)
    {
        var utf16 = raw.Length >= 2 && ((raw[0] == 0xFF && raw[1] == 0xFE) || (raw[0] == 0xFE && raw[1] == 0xFF));
        if (!utf16 && Array.IndexOf(raw, (byte)0, 0, Math.Min(raw.Length, 8192)) >= 0)
            throw new UnsupportedException("Binary file: no text found.");
        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF) return Encoding.UTF8.GetString(raw, 3, raw.Length - 3);
        if (utf16)
        {
            var enc = raw[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode;
            return enc.GetString(raw, 2, raw.Length - 2);
        }
        try
        {
            return new UTF8Encoding(false, true).GetString(raw);
        }
        catch (DecoderFallbackException)
        {
        }
        // Not UTF-8: Windows-1251 and DOS (cp866) are the Russian legacy code pages. Take the one that reads like text.
        var best = "";
        var bestScore = -1.0;
        foreach (var name in new[] { "windows-1251", "cp866" })
        {
            var text = Encoding.GetEncoding(name).GetString(raw);
            var score = Plausibility(text);
            if (score > bestScore) { best = text; bestScore = score; }
        }
        return best;
    }

    /// <summary>Share of characters that normal Russian/English text uses (wrong code pages produce rare letters and box drawing).</summary>
    private static double Plausibility(string text)
    {
        var sample = text.Length > 4000 ? text[..4000] : text;
        if (sample.Length == 0) return 0;
        var good = sample.Count(c => c is (>= 'а' and <= 'я') or (>= 'А' and <= 'Я') or 'ё' or 'Ё' or ' ' or '\n' or '\r' or '\t'
            or (>= '!' and <= '~') or '№' or '«' or '»' or '—' or '–' or '°' or '…');
        return (double)good / sample.Length;
    }

    public Task<ParsedDocument> ExtractAsync(string path, string outDir, ExtractOptions opts, CancellationToken ct)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (new FileInfo(path).Length > MaxTextBytes) throw new ExtractorException("File is too large to read as text.");
        var text = Decode(File.ReadAllBytes(path));
        if (string.IsNullOrWhiteSpace(text)) throw new ExtractorException("The file is empty.");
        List<Block> blocks;
        if (ext is ".csv" or ".tsv") blocks = CsvBlock(text, ext);
        else if (ext is ".md" or ".markdown") blocks = MarkdownBlocks(text);
        else if (FileKinds.Code.Contains(ext) || ext.Length == 0)
            blocks = [new Block { Type = BlockType.Code, Text = text, Meta = { ["language"] = Languages.GetValueOrDefault(ext, ext.TrimStart('.')) } }];
        else blocks = PlainBlocks(text);
        return Task.FromResult(new ParsedDocument { Blocks = blocks, Parser = "text" });
    }

    [GeneratedRegex(@"^\s*(```|~~~)\s*([\w+-]*)")]
    private static partial Regex FenceRx();

    [GeneratedRegex(@"^(#{1,6})\s+(.*?)\s*#*\s*$")]
    private static partial Regex HeadingRx();

    [GeneratedRegex(@"^\s*\|?[\s:\-|]+\|?\s*$")]
    private static partial Regex TableSepRx();

    [GeneratedRegex(@"\n\s*\n")]
    private static partial Regex ParaRx();

    public static List<Block> MarkdownBlocks(string text)
    {
        var blocks = new List<Block>();
        var para = new List<string>();
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var i = 0;
        void Flush()
        {
            if (para.Count > 0)
            {
                var body = string.Join('\n', para).Trim();
                if (body.Length > 0) blocks.Add(Block.Of(BlockType.Text, body));
                para.Clear();
            }
        }
        while (i < lines.Length)
        {
            var line = lines[i];
            var fence = FenceRx().Match(line);
            if (fence.Success)
            {
                Flush();
                var marker = fence.Groups[1].Value;
                var lang = fence.Groups[2].Value;
                i++;
                var code = new List<string>();
                while (i < lines.Length && !lines[i].TrimStart().StartsWith(marker, StringComparison.Ordinal)) code.Add(lines[i++]);
                i++;
                if (code.Count > 0) blocks.Add(new Block { Type = BlockType.Code, Text = string.Join('\n', code), Meta = { ["language"] = lang } });
                continue;
            }
            var h = HeadingRx().Match(line);
            if (h.Success)
            {
                Flush();
                blocks.Add(Block.Of(BlockType.Heading, h.Groups[2].Value, level: h.Groups[1].Length));
                i++;
                continue;
            }
            if (line.TrimStart().StartsWith('|') && i + 1 < lines.Length && TableSepRx().IsMatch(lines[i + 1]))
            {
                Flush();
                var tbl = new List<string>();
                while (i < lines.Length && lines[i].TrimStart().StartsWith('|')) tbl.Add(lines[i++]);
                blocks.Add(Block.Of(BlockType.Table, string.Join('\n', tbl)));
                continue;
            }
            if (string.IsNullOrWhiteSpace(line)) Flush();
            else para.Add(line);
            i++;
        }
        Flush();
        return blocks;
    }

    public static List<Block> PlainBlocks(string text) =>
        [.. ParaRx().Split(text.Replace("\r\n", "\n")).Select(p => p.Trim()).Where(p => p.Length > 0).Select(p => Block.Of(BlockType.Text, p))];

    private static List<Block> CsvBlock(string text, string ext)
    {
        var delimiter = ext == ".tsv" ? '\t' : Sniff(text);
        var rows = ParseCsv(text, delimiter).Take(MaxCsvRows)
            .Select(r => r.Select(c => c.Replace("\n", " ").Replace("\r", "").Replace("|", "\\|").Trim()).ToList()).ToList();
        if (rows.Count == 0) return [];
        var width = rows.Max(r => r.Count);
        foreach (var r in rows) while (r.Count < width) r.Add("");
        var lines = new List<string> { "| " + string.Join(" | ", rows[0]) + " |", "|" + string.Concat(Enumerable.Repeat("---|", width)) };
        lines.AddRange(rows.Skip(1).Select(r => "| " + string.Join(" | ", r) + " |"));
        return [Block.Of(BlockType.Table, string.Join('\n', lines))];
    }

    private static char Sniff(string text)
    {
        var sample = text.Replace("\r\n", "\n").Split('\n').Take(20).Where(l => l.Length > 0).ToList();
        char best = ',';
        var bestScore = 0;
        foreach (var d in new[] { ',', ';', '\t', '|' })
        {
            var counts = sample.Select(l => l.Count(c => c == d)).ToList();
            if (counts.Count == 0 || counts[0] == 0) continue;
            var consistent = counts.Count(c => c == counts[0]);
            var score = consistent * 100 + counts[0];
            if (score > bestScore) { bestScore = score; best = d; }
        }
        return best;
    }

    private static IEnumerable<List<string>> ParseCsv(string text, char delimiter)
    {
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else field.Append(c);
            }
            else if (c == '"' && field.Length == 0) quoted = true;
            else if (c == delimiter) { row.Add(field.ToString()); field.Clear(); }
            else if (c is '\n' or '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString());
                field.Clear();
                if (row.Count > 1 || row[0].Length > 0) yield return row;
                row = [];
            }
            else field.Append(c);
        }
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            yield return row;
        }
    }
}

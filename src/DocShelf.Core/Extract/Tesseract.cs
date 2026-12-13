using System.Globalization;
using System.Text;
using DocShelf.Models;
using DocShelf.Util;

namespace DocShelf.Extract;

/// <summary>Plain Tesseract through its command line: the OCR used when Docling is absent or failed.</summary>
public static class Tesseract
{
    private const int ConfidentWord = 60;

    public static string? Path => Proc.Which("tesseract");
    public static bool Available => Path is not null;

    /// <summary>
    /// Recognises the text of a page. Table grids and frames confuse Tesseract on some scans and help on others
    /// (drawings), so when the picture has long lines it is recognised twice, as is and with the lines erased,
    /// and the answer with more confidently read characters wins.
    /// </summary>
    public static async Task<string> RecognizeAsync(byte[] image, string languages, CancellationToken ct = default)
    {
        var exe = Path ?? throw new UnsupportedException("Tesseract is not installed.");
        var langs = string.Join('+', languages.Replace(';', ',').Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (langs.Length == 0) langs = "rus+eng";

        var best = await RunAsync(exe, image, langs, ct);
        try
        {
            var (clean, changed) = OcrPrep.StripLines(image);
            if (changed)
            {
                var alt = await RunAsync(exe, clean, langs, ct);
                if (alt.Score > best.Score) best = alt;
            }
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException)
        {
            // keep the first answer
        }
        return best.Text;
    }

    public sealed record Reading(string Text, int Score);

    private static async Task<Reading> RunAsync(string exe, byte[] image, string langs, CancellationToken ct)
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "docshelf-ocr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = System.IO.Path.Combine(dir, "page.png");
            await File.WriteAllBytesAsync(file, image, ct);
            var result = await Proc.RunAsync(exe, [file, "stdout", "-l", langs, "--psm", "3", "tsv"], TimeSpan.FromMinutes(5), ct);
            if (result.TimedOut) throw new ExtractorException("Tesseract took too long.");
            if (result.ExitCode != 0) throw new ExtractorException("Tesseract failed: " + Truncate(result.Stderr));
            return ParseTsv(result.Stdout);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    /// <summary>Rebuilds lines and paragraphs from Tesseract's TSV and scores the reading by its confident characters.</summary>
    public static Reading ParseTsv(string tsv)
    {
        var sb = new StringBuilder();
        var score = 0;
        string? lastBlock = null, lastLine = null;
        foreach (var raw in tsv.Split('\n'))
        {
            var cols = raw.TrimEnd('\r').Split('\t');
            if (cols.Length < 12 || cols[0] != "5") continue; // level 5 = word
            var text = cols[11].Trim();
            if (text.Length == 0) continue;
            if (double.TryParse(cols[10], NumberStyles.Float, CultureInfo.InvariantCulture, out var conf) && conf >= ConfidentWord)
                score += text.Length;
            var block = cols[2] + "." + cols[3];
            var line = block + "." + cols[4];
            if (lastLine is not null)
            {
                if (block != lastBlock) sb.Append("\n\n");
                else if (line != lastLine) sb.Append('\n');
                else sb.Append(' ');
            }
            sb.Append(text);
            lastBlock = block;
            lastLine = line;
        }
        return new Reading(sb.ToString().Trim(), score);
    }

    private static string Truncate(string s) => s.Length > 300 ? s[..300] : s;
}

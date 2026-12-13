using DocShelf.Util;

namespace DocShelf.Extract;

/// <summary>Plain Tesseract through its command line: the OCR used when Docling is absent or failed.</summary>
public static class Tesseract
{
    public static string? Path => Proc.Which("tesseract");
    public static bool Available => Path is not null;

    public static async Task<string> RecognizeAsync(byte[] image, string languages, CancellationToken ct = default)
    {
        var exe = Path ?? throw new UnsupportedException("Tesseract is not installed.");
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "docshelf-ocr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = System.IO.Path.Combine(dir, "page.png");
            await File.WriteAllBytesAsync(file, image, ct);
            var langs = string.Join('+', languages.Replace(';', ',').Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            var result = await Proc.RunAsync(exe, [file, "stdout", "-l", langs.Length > 0 ? langs : "rus+eng", "--psm", "3"], TimeSpan.FromMinutes(5), ct);
            if (result.TimedOut) throw new ExtractorException("Tesseract took too long.");
            if (result.ExitCode != 0) throw new ExtractorException("Tesseract failed: " + Truncate(result.Stderr));
            return result.Stdout.Trim();
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    private static string Truncate(string s) => s.Length > 300 ? s[..300] : s;
}

using DocShelf.Models;
using SkiaSharp;

namespace DocShelf.Extract;

public sealed record Capabilities(bool Docling, bool Libreoffice, bool Tesseract, bool DwgConverter, bool Pdfium);

/// <summary>Picks the right reader for each file and normalises the result into blocks.</summary>
public sealed class ExtractorHub
{
    private readonly DoclingClient _docling;
    private readonly PlainExtractor _plain = new();
    private readonly DxfExtractor _dxf = new();
    private DateTime _healthAt = DateTime.MinValue;
    private bool _healthy;

    public ExtractorHub(DoclingClient docling) => _docling = docling;

    public bool DoclingConfigured => _docling.Configured;

    /// <summary>Docling is "available" when it is configured and answers its health check (cached for a few seconds).</summary>
    public async Task<bool> DoclingAvailableAsync(CancellationToken ct = default)
    {
        if (!_docling.Configured) return false;
        if (DateTime.UtcNow - _healthAt < TimeSpan.FromSeconds(10)) return _healthy;
        _healthy = await _docling.IsHealthyAsync(ct);
        _healthAt = DateTime.UtcNow;
        return _healthy;
    }

    public async Task<Capabilities> CapabilitiesAsync(CancellationToken ct = default) =>
        new(await DoclingAvailableAsync(ct), OfficeConverter.SofficePath is not null, Tesseract.Available, true, true);

    public async Task<ParsedDocument> ExtractAsync(string path, string outDir, ExtractOptions opts, string? name = null, CancellationToken ct = default)
    {
        var ext = Path.GetExtension(name ?? path).ToLowerInvariant();
        Directory.CreateDirectory(outDir);

        if (FileKinds.LegacyOffice.TryGetValue(ext, out var target))
        {
            var converted = await OfficeConverter.ConvertAsync(path, target, Path.Combine(outDir, "_converted"), ct);
            var parsed = await DoclingOrFailAsync(converted, outDir, opts, ct);
            parsed.Warnings.Add(Warning.Of("legacy_converted", $"Converted from {ext} with LibreOffice.", ("ext", ext)));
            return parsed;
        }
        if (FileKinds.Images.Contains(ext)) return await ImageAsync(path, outDir, opts, ct);
        if (ext == ".pdf") return await PdfAsync(path, outDir, opts, ct);
        if (FileKinds.Drawings.Contains(ext)) return await _dxf.ExtractAsync(path, outDir, opts, ct);
        if (FileKinds.Docling.Contains(ext)) return await DoclingOrFailAsync(path, outDir, opts, ct);
        if (FileKinds.Plain.Contains(ext) || FileKinds.Code.Contains(ext) || ext.Length == 0 || LooksLikeText(path))
            return await _plain.ExtractAsync(path, outDir, opts, ct);
        throw new UnsupportedException($"Unsupported file type {(ext.Length > 0 ? ext : "(no extension)")}.");
    }

    private static bool LooksLikeText(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var head = new byte[8192];
            var n = fs.Read(head, 0, head.Length);
            if (n == 0) return false;
            if (head.Take(n).Contains((byte)0)) return n >= 2 && ((head[0] == 0xFF && head[1] == 0xFE) || (head[0] == 0xFE && head[1] == 0xFF));
            var bad = head.Take(n).Count(b => b < 9 || (b > 13 && b < 32));
            return (double)bad / n < 0.02;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private async Task<ParsedDocument> DoclingOrFailAsync(string path, string outDir, ExtractOptions opts, CancellationToken ct)
    {
        if (!await DoclingAvailableAsync(ct))
            throw new UnsupportedException(_docling.Configured
                ? "The Docling service does not answer. Start it (docker compose up) and index again."
                : "This format is read by the Docling service, which is not configured (DOCSHELF_DOCLING_URL).");
        return await DoclingExtractAsync(path, outDir, opts, ct);
    }

    private async Task<ParsedDocument> DoclingExtractAsync(string path, string outDir, ExtractOptions opts, CancellationToken ct)
    {
        var json = await _docling.ConvertAsync(path, opts, ct);
        byte[]? Render(int page)
        {
            if (!path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) return null;
            try { return PdfTools.RenderPagePng(path, page, 150); }
            catch (ExtractorException) { return null; }
        }
        return DoclingMapper.ToBlocks(json, outDir, Render);
    }

    // -- PDFs ---------------------------------------------------------------------------------
    private async Task<ParsedDocument> PdfAsync(string path, string outDir, ExtractOptions opts, CancellationToken ct)
    {
        if (await DoclingAvailableAsync(ct))
        {
            try
            {
                return await DoclingExtractAsync(path, outDir, opts, ct);
            }
            catch (ExtractorException e)
            {
                var fallback = await PdfFallback.ExtractAsync(path, outDir, opts, ct);
                fallback.Warnings.Add(Warning.Of("docling_failed", $"Full document analysis failed ({e.Message}); fell back to the text layer.", ("e", Clip(e.Message))));
                return fallback;
            }
        }
        return await PdfFallback.ExtractAsync(path, outDir, opts, ct);
    }

    // -- images -------------------------------------------------------------------------------
    private async Task<ParsedDocument> ImageAsync(string path, string outDir, ExtractOptions opts, CancellationToken ct)
    {
        byte[] jpeg;
        try
        {
            using var opaque = ImageTools.DecodeOpaque(File.ReadAllBytes(path));
            using var scaled = ImageTools.Resize(opaque, 4000);
            jpeg = ImageTools.EncodeJpeg(scaled, 90);
            await File.WriteAllBytesAsync(Path.Combine(outDir, "original.jpg"), jpeg, ct);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or ArgumentException)
        {
            throw new ExtractorException($"The image cannot be opened: {e.Message}");
        }

        var blocks = new List<Block>();
        var warnings = new List<Warning>();
        var parser = "image";
        var ocrWanted = !string.Equals(opts.OcrEngine, "off", StringComparison.OrdinalIgnoreCase);
        var done = false;
        if (ocrWanted && await DoclingAvailableAsync(ct))
        {
            try
            {
                var parsed = await DoclingExtractAsync(path, outDir, opts, ct);
                blocks.AddRange(parsed.Blocks.Where(b => b.Type != BlockType.Figure));
                warnings.AddRange(parsed.Warnings);
                parser = "docling";
                done = true;
            }
            catch (ExtractorException e)
            {
                warnings.Add(Warning.Of("ocr_failed", $"Text recognition failed: {e.Message}", ("e", Clip(e.Message))));
            }
        }
        if (!done && ocrWanted && Tesseract.Available)
        {
            try
            {
                var text = await Tesseract.RecognizeAsync(jpeg, opts.OcrLanguages, ct);
                if (text.Length > 0) blocks.AddRange(Text.Chunker_Blocks(text));
                parser = "tesseract";
                done = true;
                warnings.Add(Warning.Of("tesseract_fallback", "Text was read with plain Tesseract (no layout analysis)."));
            }
            catch (ExtractorException e)
            {
                warnings.Add(Warning.Of("ocr_failed", $"Text recognition failed: {e.Message}", ("e", Clip(e.Message))));
            }
        }
        if (!done && ocrWanted && warnings.Count == 0) warnings.Add(Warning.Of("ocr_missing", "Text recognition (OCR) is not available."));
        blocks.Add(new Block { Type = BlockType.Figure, Page = 1, Image = "original.jpg", Meta = { ["whole_image"] = "true" } });
        return new ParsedDocument { Blocks = blocks, Parser = parser, Pages = 1, Warnings = warnings };
    }

    private static string Clip(string s) => s.Length > 200 ? s[..200] : s;
}

internal static class Text
{
    /// <summary>OCR output as paragraph blocks.</summary>
    public static IEnumerable<Block> Chunker_Blocks(string text) => PlainExtractor.PlainBlocks(text);
}

/// <summary>PDF without Docling: the text layer; pages without text are OCR'd with Tesseract when it is installed.</summary>
public static class PdfFallback
{
    public static async Task<ParsedDocument> ExtractAsync(string path, string outDir, ExtractOptions opts, CancellationToken ct)
    {
        var texts = PdfTools.PageTexts(path);
        var blocks = new List<Block>();
        var warnings = new List<Warning>();
        var ocr = !string.Equals(opts.OcrEngine, "off", StringComparison.OrdinalIgnoreCase) && Tesseract.Available;
        var ocrPages = 0;
        for (var i = 0; i < texts.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var page = i + 1;
            var text = texts[i];
            if (text.Length >= PdfTools.PoorPageChars)
            {
                foreach (var para in text.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    blocks.Add(Block.Of(BlockType.Text, para, page));
                continue;
            }
            var rel = $"pages/p{page}.jpg";
            var target = Path.Combine(outDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllBytesAsync(target, PdfTools.RenderPage(path, page), ct);
            if (ocr)
            {
                var recognised = await Tesseract.RecognizeAsync(PdfTools.RenderPagePng(path, page, 200), opts.OcrLanguages, ct);
                if (recognised.Length > 0)
                {
                    foreach (var p in PlainExtractor.PlainBlocks(recognised)) { p.Page = page; blocks.Add(p); }
                    ocrPages++;
                }
            }
            blocks.Add(new Block { Type = BlockType.PageImage, Text = ocr ? "" : text, Page = page, Image = rel });
        }
        if (blocks.Count == 0) throw new ExtractorException("The PDF has no pages.");
        warnings.Add(Warning.Of("simple_pdf", "Read with the simple text layer reader (no layout analysis or tables)."));
        if (ocrPages > 0)
            warnings.Add(Warning.Of("tesseract_fallback", $"{ocrPages} page(s) without a text layer were read with plain Tesseract.", ("n", ocrPages.ToString())));
        return new ParsedDocument { Blocks = blocks, Parser = "pdf-text-layer", Pages = texts.Count, Warnings = warnings };
    }
}

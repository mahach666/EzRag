using EzRag.Models;
using SkiaSharp;

namespace EzRag.Extract;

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
        if (FileKinds.ReportTemplates.Contains(ext)) return await ReportTemplateAsync(path, outDir, opts, name, ct);
        if (FileKinds.Docling.Contains(ext)) return await DoclingOrFailAsync(path, outDir, opts, ct);
        if (FileKinds.Plain.Contains(ext) || FileKinds.Code.Contains(ext) || ext.Length == 0 || LooksLikeText(path))
            return await _plain.ExtractAsync(path, outDir, opts, ct);
        throw new UnsupportedException($"Unsupported file type {(ext.Length > 0 ? ext : "(no extension)")}.");
    }

    /// <summary>A report template is read by its own reader; one that is not valid XML (cut off, edited by hand) is still text.</summary>
    private async Task<ParsedDocument> ReportTemplateAsync(string path, string outDir, ExtractOptions opts, string? name, CancellationToken ct)
    {
        try
        {
            return ReportTemplateExtractor.Read(path, Path.GetFileNameWithoutExtension(name ?? path));
        }
        catch (ExtractorException e) when (e is not UnsupportedException)
        {
            var parsed = await _plain.ExtractAsync(path, outDir, opts, ct);
            var why = e.Message.Length > 200 ? e.Message[..200] : e.Message;
            parsed.Warnings.Add(Warning.Of("report_read_as_text", $"Not a valid report template ({why}); it was read as plain text.", ("e", why)));
            return parsed;
        }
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
                : "This format is read by the Docling service, which is not configured (EZRAG_DOCLING_URL).");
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
        bool normalised;
        try
        {
            var data = await File.ReadAllBytesAsync(path, ct);
            if (ImageTools.IsTiff(data) && ImageTools.TiffPageCount(data) > 1) return await ScannedTiffAsync(data, outDir, opts, ct);
            normalised = ImageTools.NeedsNormalising(data);
            using var opaque = ImageTools.DecodeOpaque(data);
            using var scaled = ImageTools.Resize(opaque, 4000);
            jpeg = ImageTools.EncodeJpeg(scaled, 90);
            await File.WriteAllBytesAsync(Path.Combine(outDir, "original.jpg"), jpeg, ct);
        }
        catch (Exception e) when (e is not (ExtractorException or UnsupportedException or OperationCanceledException or OutOfMemoryException))
        {
            throw new ExtractorException($"The image cannot be opened: {e.Message}");
        }

        var blocks = new List<Block>();
        var warnings = new List<Warning>();
        var parser = "image";
        var ocrWanted = !string.Equals(opts.OcrEngine, "off", StringComparison.OrdinalIgnoreCase);
        var done = false;
        string? tesseractText = null;
        if (ocrWanted && await DoclingAvailableAsync(ct))
        {
            try
            {
                // a rotated phone photo or a TIFF goes to Docling as the upright JPEG we made, not as the file as stored
                var source = normalised ? Path.Combine(outDir, "original.jpg") : path;
                var parsed = await DoclingExtractAsync(source, outDir, opts, ct);
                blocks.AddRange(parsed.Blocks.Where(b => b.Type != BlockType.Figure));
                warnings.AddRange(parsed.Warnings);
                parser = "docling";
                done = true;
                // Docling's layout models sometimes drop a whole table of a scan; plain Tesseract reads it row by row
                if (Tesseract.Available)
                {
                    try
                    {
                        tesseractText = await Tesseract.RecognizeAsync(jpeg, opts.OcrLanguages, ct);
                        var doclingChars = blocks.Sum(b => b.Text.Count(char.IsLetterOrDigit));
                        var tesseractChars = tesseractText.Count(char.IsLetterOrDigit);
                        if (tesseractChars >= 40 && doclingChars * 1.5 < tesseractChars)
                        {
                            blocks.AddRange(PlainExtractor.PlainBlocks(tesseractText));
                            warnings.Add(Warning.Of("ocr_supplemented", "The layout analysis found little text on this picture; the text read by plain Tesseract was added."));
                        }
                    }
                    catch (ExtractorException)
                    {
                        // the supplement is optional
                    }
                }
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
                if (text.Length > 0) blocks.AddRange(PlainExtractor.PlainBlocks(text));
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

    /// <summary>A multi-page TIFF (fax, archive scans) is turned into a PDF of page pictures and read like a scanned PDF.</summary>
    private async Task<ParsedDocument> ScannedTiffAsync(byte[] data, string outDir, ExtractOptions opts, CancellationToken ct)
    {
        var work = Path.Combine(Path.GetTempPath(), "ezrag-tiff-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var pdf = Path.Combine(work, "pages.pdf");
            var total = ImageTools.TiffPageCount(data);
            var pages = await Task.Run(() => ImageTools.TiffToPdf(data, pdf), ct);
            var parsed = await PdfAsync(pdf, outDir, opts, ct);
            parsed.Warnings.Add(Warning.Of("tiff_pages", $"Multi-page TIFF: {pages} pages read as a scanned document.", ("n", pages.ToString())));
            if (pages < total) parsed.Warnings.Add(Warning.Of("tiff_truncated", $"Only the first {pages} of {total} pages were read.", ("n", pages.ToString()), ("total", total.ToString())));
            return parsed;
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
    }

    private static string Clip(string s) => s.Length > 200 ? s[..200] : s;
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
            warnings.Add(Warning.Of("tesseract_pages", $"{ocrPages} page(s) without a text layer were read with plain Tesseract.", ("n", ocrPages.ToString())));
        return new ParsedDocument { Blocks = blocks, Parser = "pdf-text-layer", Pages = texts.Count, Warnings = warnings };
    }
}

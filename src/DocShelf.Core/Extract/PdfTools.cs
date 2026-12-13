using DocShelf.Models;
using PDFtoImage;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace DocShelf.Extract;

/// <summary>PDF text layer (PdfPig) and page rendering (PDFium through PDFtoImage).</summary>
public static class PdfTools
{
    public const int PoorPageChars = 30;

    public static int PageCount(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            return Conversion.GetPageCount(fs);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            throw new ExtractorException($"PDF cannot be opened: {e.Message}");
        }
    }

    /// <summary>Renders a 1-based page to JPEG bytes.</summary>
    public static byte[] RenderPage(string path, int page, int dpi = 150, int maxSide = 2200)
    {
        var count = PageCount(path);
        if (page < 1 || page > count) throw new ExtractorException($"The document has {count} pages.");
        using var fs = File.OpenRead(path);
        using var bmp = Conversion.ToImage(fs, page - 1, options: new RenderOptions(Dpi: dpi, BackgroundColor: SKColors.White));
        using var small = ImageTools.Resize(bmp, maxSide);
        return ImageTools.EncodeJpeg(small, 85);
    }

    public static byte[] RenderPagePng(string path, int page, int dpi = 200)
    {
        using var fs = File.OpenRead(path);
        using var bmp = Conversion.ToImage(fs, page - 1, options: new RenderOptions(Dpi: dpi, BackgroundColor: SKColors.White));
        return ImageTools.EncodePng(bmp);
    }

    /// <summary>Renders a 1-based page to PNG with the longest side near <paramref name="maxSide"/> pixels (drawings).</summary>
    public static byte[] RenderPagePngWide(string path, int page, int maxSide = 2400)
    {
        var (w, h) = PageSize(path, page);
        var dpi = (int)Math.Clamp(maxSide / Math.Max(w, h) * 72, 60, 400);
        return RenderPagePng(path, page, dpi);
    }

    /// <summary>Page size in PDF points.</summary>
    public static (double Width, double Height) PageSize(string path, int page)
    {
        using var fs = File.OpenRead(path);
        var size = Conversion.GetPageSize(fs, page - 1);
        return (size.Width, size.Height);
    }

    /// <summary>The text layer of every page, in reading order.</summary>
    public static List<string> PageTexts(string path)
    {
        try
        {
            using var doc = PdfDocument.Open(path);
            return [.. doc.GetPages().Select(p => ContentOrderTextExtractor.GetText(p).Trim())];
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            throw new ExtractorException($"PDF cannot be opened: {e.Message}");
        }
    }
}

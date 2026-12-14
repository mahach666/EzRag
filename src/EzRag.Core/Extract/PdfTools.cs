using EzRag.Models;
using PDFtoImage;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace EzRag.Extract;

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

    /// <summary>
    /// A page that is mostly lines: at least <see cref="DrawingMinPaths"/> vector paths and twice as many paths as words
    /// (CAD sheets saved as PDF; a text page with a table or a few rules does not qualify).
    /// </summary>
    public static bool LooksLikeDrawing(int paths, int words) => paths >= DrawingMinPaths && paths * 2 >= words;

    public const int DrawingMinPaths = 20;

    /// <summary>The first <paramref name="max"/> pages (1-based) of the first 60 that <see cref="LooksLikeDrawing"/>, leaving out <paramref name="skip"/>.</summary>
    public static List<int> DrawingPages(string path, int max, ISet<int>? skip = null)
    {
        var found = new List<int>();
        using var doc = PdfDocument.Open(path);
        for (var n = 1; n <= Math.Min(doc.NumberOfPages, 60) && found.Count < max; n++)
        {
            if (skip?.Contains(n) == true) continue;
            try
            {
                var page = doc.GetPage(n);
                var paths = page.Paths.Count;
                if (paths < DrawingMinPaths) continue;
                if (LooksLikeDrawing(paths, page.GetWords().Count())) found.Add(n);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // a page PdfPig cannot parse is simply not a drawing for us
            }
        }
        return found;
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

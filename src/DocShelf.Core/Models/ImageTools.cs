using BitMiracle.LibTiff.Classic;
using SkiaSharp;

namespace DocShelf.Models;

/// <summary>Small image helpers on SkiaSharp (decode, resize, crop, encode).</summary>
public static class ImageTools
{
    private const long MaxPixels = 150_000_000;

    public static (int Width, int Height)? Size(byte[] data)
    {
        if (IsTiff(data))
        {
            using var tiff = OpenTiff(data);
            return (tiff.GetField(TiffTag.IMAGEWIDTH)[0].ToInt(), tiff.GetField(TiffTag.IMAGELENGTH)[0].ToInt());
        }
        using var codec = SKCodec.Create(new MemoryStream(data));
        if (codec is null) return null;
        var (w, h) = (codec.Info.Width, codec.Info.Height);
        return SwapsAxes(codec.EncodedOrigin) ? (h, w) : (w, h);
    }

    /// <summary>Decodes to an opaque RGB bitmap: transparency is flattened onto white, the camera rotation (EXIF) is applied.</summary>
    public static SKBitmap DecodeOpaque(byte[] data)
    {
        if (IsTiff(data)) return DecodeTiffPage(data, 0);
        using var codec = SKCodec.Create(new MemoryStream(data)) ?? throw new InvalidDataException("Not a readable image");
        var origin = codec.EncodedOrigin;
        using var src = SKBitmap.Decode(codec) ?? throw new InvalidDataException("Not a readable image");
        var swap = SwapsAxes(origin);
        var flat = new SKBitmap(swap ? src.Height : src.Width, swap ? src.Width : src.Height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(flat);
        canvas.Clear(SKColors.White);
        canvas.SetMatrix(OriginMatrix(origin, src.Width, src.Height));
        using var srcImage = SKImage.FromBitmap(src);
        canvas.DrawImage(srcImage, 0, 0, new SKSamplingOptions(SKFilterMode.Linear), null);
        return flat;
    }

    /// <summary>True when the file is not shown upright as stored (EXIF rotation) or is a format Skia cannot read (TIFF).</summary>
    public static bool NeedsNormalising(byte[] data)
    {
        if (IsTiff(data)) return true;
        using var codec = SKCodec.Create(new MemoryStream(data));
        return codec is not null && codec.EncodedOrigin is not (SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default);
    }

    private static bool SwapsAxes(SKEncodedOrigin o) =>
        o is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

    /// <summary>Maps stored pixels (w x h) to the upright picture.</summary>
    private static SKMatrix OriginMatrix(SKEncodedOrigin o, int w, int h) => o switch
    {
        SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
        SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
        SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
        SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
        SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
        _ => SKMatrix.Identity,
    };

    // -- TIFF (Skia has no TIFF codec) ---------------------------------------------------------------
    public static bool IsTiff(byte[] d) =>
        d.Length > 8 && ((d[0] == 'I' && d[1] == 'I' && d[2] == 42 && d[3] == 0) || (d[0] == 'M' && d[1] == 'M' && d[2] == 0 && d[3] == 42));

    private static Tiff OpenTiff(byte[] data) =>
        Tiff.ClientOpen("image", "r", new MemoryStream(data), new TiffStream()) ?? throw new InvalidDataException("Not a readable TIFF");

    public static int TiffPageCount(byte[] data)
    {
        using var tiff = OpenTiff(data);
        return tiff.NumberOfDirectories();
    }

    /// <summary>Resolution of a TIFF page in dots per inch (200 when the file does not say).</summary>
    public static double TiffDpi(byte[] data, int page)
    {
        using var tiff = OpenTiff(data);
        if (!tiff.SetDirectory((short)page)) return 200;
        var res = tiff.GetField(TiffTag.XRESOLUTION);
        if (res is null || res.Length == 0) return 200;
        var dpi = res[0].ToDouble();
        var unit = tiff.GetField(TiffTag.RESOLUTIONUNIT);
        if (unit is { Length: > 0 } && unit[0].ToInt() == (int)ResUnit.CENTIMETER) dpi *= 2.54;
        return dpi is >= 50 and <= 1200 ? dpi : 200;
    }

    /// <summary>Decodes one page (0-based) of a TIFF to an opaque bitmap, upright.</summary>
    public static SKBitmap DecodeTiffPage(byte[] data, int page)
    {
        using var tiff = OpenTiff(data);
        if (!tiff.SetDirectory((short)page)) throw new InvalidDataException($"The TIFF has no page {page + 1}.");
        var w = tiff.GetField(TiffTag.IMAGEWIDTH)[0].ToInt();
        var h = tiff.GetField(TiffTag.IMAGELENGTH)[0].ToInt();
        if (w <= 0 || h <= 0 || (long)w * h > MaxPixels) throw new InvalidDataException($"The TIFF page is too large ({w} x {h}).");
        var raster = new int[w * h];
        if (!tiff.ReadRGBAImageOriented(w, h, raster, Orientation.TOPLEFT)) throw new InvalidDataException("The TIFF page cannot be decoded.");
        var bytes = new byte[raster.Length * 4];
        for (var i = 0; i < raster.Length; i++)
        {
            var px = raster[i];
            int a = Tiff.GetA(px);
            // alpha onto white
            bytes[i * 4] = (byte)((Tiff.GetR(px) * a + 255 * (255 - a)) / 255);
            bytes[i * 4 + 1] = (byte)((Tiff.GetG(px) * a + 255 * (255 - a)) / 255);
            bytes[i * 4 + 2] = (byte)((Tiff.GetB(px) * a + 255 * (255 - a)) / 255);
            bytes[i * 4 + 3] = 255;
        }
        var bmp = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque);
        System.Runtime.InteropServices.Marshal.Copy(bytes, 0, bmp.GetPixels(), bytes.Length);
        return bmp;
    }

    /// <summary>
    /// Writes the pages of a multi-page TIFF as one PDF (page size from the scan resolution), so that scans go the same
    /// way as scanned PDFs: page pictures, OCR page by page.
    /// </summary>
    public static int TiffToPdf(byte[] data, string pdfPath, int maxPages = 300)
    {
        var pages = Math.Min(TiffPageCount(data), maxPages);
        using var stream = File.Create(pdfPath);
        using var pdf = SKDocument.CreatePdf(stream, new SKDocumentPdfMetadata { EncodingQuality = 85 }) ?? throw new IOException("PDF writer is not available");
        for (var i = 0; i < pages; i++)
        {
            var dpi = TiffDpi(data, i);
            using var bmp = DecodeTiffPage(data, i);
            using var small = Resize(bmp, 3600);
            var (wpt, hpt) = ((float)(bmp.Width * 72 / dpi), (float)(bmp.Height * 72 / dpi));
            using var canvas = pdf.BeginPage(wpt, hpt);
            using var image = SKImage.FromBitmap(small);
            canvas.DrawImage(image, SKRect.Create(0, 0, wpt, hpt), new SKSamplingOptions(SKFilterMode.Linear), null);
            pdf.EndPage();
        }
        pdf.Close();
        return pages;
    }

    public static byte[] EncodeJpeg(SKBitmap bmp, int quality = 88)
    {
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, quality);
        return data.ToArray();
    }

    public static byte[] EncodePng(SKBitmap bmp)
    {
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public static SKBitmap Resize(SKBitmap bmp, int maxSide)
    {
        if (Math.Max(bmp.Width, bmp.Height) <= maxSide) return bmp.Copy();
        var scale = (double)maxSide / Math.Max(bmp.Width, bmp.Height);
        var info = new SKImageInfo(Math.Max(1, (int)(bmp.Width * scale)), Math.Max(1, (int)(bmp.Height * scale)), SKColorType.Rgba8888, SKAlphaType.Opaque);
        return bmp.Resize(info, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)) ?? bmp.Copy();
    }

    /// <summary>Normalises to a reasonably sized JPEG for a vision model.</summary>
    public static (byte[] Data, string Mime) PrepareForModel(byte[] data, int maxSide = 1800)
    {
        using var opaque = DecodeOpaque(data);
        using var small = Resize(opaque, maxSide);
        return (EncodeJpeg(small), "image/jpeg");
    }

    public static byte[] Crop(byte[] data, SKRectI rect, int quality = 88)
    {
        using var opaque = DecodeOpaque(data);
        rect.Intersect(new SKRectI(0, 0, opaque.Width, opaque.Height));
        if (rect.Width <= 0 || rect.Height <= 0) throw new ArgumentException("Empty crop rectangle");
        using var part = new SKBitmap(rect.Width, rect.Height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(part);
        using var whole = SKImage.FromBitmap(opaque);
        canvas.DrawImage(whole, SKRect.Create(rect.Left, rect.Top, rect.Width, rect.Height), new SKRect(0, 0, rect.Width, rect.Height), new SKSamplingOptions(SKFilterMode.Nearest), null);
        return EncodePng(part);
    }
}

using SkiaSharp;

namespace DocShelf.Models;

/// <summary>Cleans a scan before text recognition: table grid lines and frames confuse Tesseract's layout analysis.</summary>
public static class OcrPrep
{
    /// <summary>
    /// Erases long straight horizontal and vertical lines (table grids, frames, underlines) and returns a grey PNG.
    /// Returns the picture unchanged (as PNG) when no lines are found.
    /// </summary>
    public static (byte[] Png, bool Changed) StripLines(byte[] image)
    {
        using var opaque = ImageTools.DecodeOpaque(image);
        var w = opaque.Width;
        var h = opaque.Height;
        var gray = new byte[w * h];
        var span = opaque.GetPixelSpan();
        var stride = opaque.RowBytes;
        var hist = new int[256];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var o = y * stride + x * 4;
                var g = (byte)((span[o] * 299 + span[o + 1] * 587 + span[o + 2] * 114) / 1000);
                gray[y * w + x] = g;
                hist[g]++;
            }
        }
        var threshold = Otsu(hist, w * h);
        var minH = Math.Max(40, w / 25);
        var minV = Math.Max(40, h / 25);
        var erase = new bool[w * h];
        var any = false;

        for (var y = 0; y < h; y++)
        {
            var run = 0;
            for (var x = 0; x <= w; x++)
            {
                if (x < w && gray[y * w + x] < threshold) { run++; continue; }
                if (run >= minH)
                {
                    any = true;
                    for (var k = x - run; k < x; k++)
                        for (var d = -1; d <= 1; d++)
                            if (y + d >= 0 && y + d < h) erase[(y + d) * w + k] = true;
                }
                run = 0;
            }
        }
        for (var x = 0; x < w; x++)
        {
            var run = 0;
            for (var y = 0; y <= h; y++)
            {
                if (y < h && gray[y * w + x] < threshold) { run++; continue; }
                if (run >= minV)
                {
                    any = true;
                    for (var k = y - run; k < y; k++)
                        for (var d = -1; d <= 1; d++)
                            if (x + d >= 0 && x + d < w) erase[k * w + x + d] = true;
                }
                run = 0;
            }
        }
        if (!any) return (ImageTools.EncodePng(opaque), false);

        using var result = new SKBitmap(new SKImageInfo(w, h, SKColorType.Gray8, SKAlphaType.Opaque));
        var dst = result.GetPixelSpan();
        var dstStride = result.RowBytes;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                dst[y * dstStride + x] = erase[y * w + x] ? (byte)255 : gray[y * w + x];
        return (ImageTools.EncodePng(result), true);
    }

    /// <summary>Otsu's method: the grey level that best separates ink from paper.</summary>
    private static int Otsu(int[] hist, int total)
    {
        double sum = 0;
        for (var i = 0; i < 256; i++) sum += i * (double)hist[i];
        double sumB = 0, best = -1;
        var wB = 0;
        var threshold = 128;
        for (var t = 0; t < 256; t++)
        {
            wB += hist[t];
            if (wB == 0) continue;
            var wF = total - wB;
            if (wF == 0) break;
            sumB += t * (double)hist[t];
            var mB = sumB / wB;
            var mF = (sum - sumB) / wF;
            var between = (double)wB * wF * (mB - mF) * (mB - mF);
            if (between > best) { best = between; threshold = t; }
        }
        return Math.Clamp(threshold, 60, 200);
    }
}

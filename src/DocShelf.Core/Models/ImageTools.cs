using SkiaSharp;

namespace DocShelf.Models;

/// <summary>Small image helpers on SkiaSharp (decode, resize, crop, encode).</summary>
public static class ImageTools
{
    public static (int Width, int Height)? Size(byte[] data)
    {
        using var codec = SKCodec.Create(new MemoryStream(data));
        return codec is null ? null : (codec.Info.Width, codec.Info.Height);
    }

    /// <summary>Decodes to an opaque RGB bitmap (transparency is flattened onto white).</summary>
    public static SKBitmap DecodeOpaque(byte[] data)
    {
        using var src = SKBitmap.Decode(data) ?? throw new InvalidDataException("Not a readable image");
        var flat = new SKBitmap(src.Width, src.Height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(flat);
        canvas.Clear(SKColors.White);
        using var srcImage = SKImage.FromBitmap(src);
        canvas.DrawImage(srcImage, 0, 0, new SKSamplingOptions(SKFilterMode.Linear), null);
        return flat;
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

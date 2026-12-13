using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using DocShelf.Models;

namespace DocShelf.Extract;

/// <summary>
/// DXF and DWG drawings: every text, title-block attribute and dimension label, plus a rendered picture
/// (LibreOffice draws the DXF into a PDF page, which is rasterised).
/// </summary>
public sealed class DxfExtractor : IExtractor
{
    private const int MaxEntitiesForRender = 150_000;

    public string Name => "dxf";

    public async Task<ParsedDocument> ExtractAsync(string path, string outDir, ExtractOptions opts, CancellationToken ct)
    {
        Directory.CreateDirectory(outDir);
        var ext = Path.GetExtension(path).ToLowerInvariant();
        CadDocument doc;
        try
        {
            doc = ext == ".dwg" ? DwgReader.Read(path) : DxfReader.Read(path);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            throw new ExtractorException($"{ext.TrimStart('.').ToUpperInvariant()} cannot be read: {e.Message}");
        }

        var warnings = new List<Warning>();
        var blocks = new List<Block>();
        var lines = ReadTexts(doc);
        if (lines.Count > 0) blocks.Add(Block.Of(BlockType.Text, string.Join('\n', lines)));
        else warnings.Add(Warning.Of("dxf_no_text", "No text found in the drawing."));
        var layers = doc.Layers.Select(l => l.Name).Where(n => !string.IsNullOrEmpty(n) && !n.StartsWith('*')).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();
        if (layers.Count > 0) blocks.Add(Block.Of(BlockType.Text, "Слои чертежа / drawing layers: " + string.Join(", ", layers.Take(80))));

        var count = doc.Entities.Count();
        if (count > MaxEntitiesForRender)
        {
            warnings.Add(Warning.Of("dxf_big", $"The drawing has {count} objects: the picture was not rendered.", ("n", count.ToString())));
        }
        else
        {
            try
            {
                var png = await RenderAsync(doc, path, ext, outDir, ct);
                await File.WriteAllBytesAsync(Path.Combine(outDir, "drawing.png"), png, ct);
                blocks.Add(new Block { Type = BlockType.Figure, Image = "drawing.png", Meta = { ["drawing"] = "true" } });
            }
            // The picture is optional: whatever breaks while drawing it (ACadSharp can throw NullReferenceException
            // when writing some DWG files back as DXF), the texts already read must be kept.
            catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException))
            {
                warnings.Add(Warning.Of("dxf_render_failed", $"The drawing could not be rendered as a picture: {e.Message}", ("e", e.Message.Length > 200 ? e.Message[..200] : e.Message)));
            }
        }
        if (blocks.Count == 0) throw new ExtractorException("Nothing could be read from the drawing.");
        return new ParsedDocument { Blocks = blocks, Parser = "dxf", Pages = 1, Warnings = warnings };
    }

    private static async Task<byte[]> RenderAsync(CadDocument doc, string path, string ext, string outDir, CancellationToken ct)
    {
        var work = Path.Combine(Path.GetTempPath(), "docshelf-dxf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var dxf = path;
            if (ext == ".dwg")
            {
                dxf = Path.Combine(work, Path.GetFileNameWithoutExtension(path) + ".dxf");
                using var writer = new DxfWriter(dxf, doc, false);
                writer.Write();
            }
            else if (!string.Equals(Path.GetExtension(dxf), ".dxf", StringComparison.OrdinalIgnoreCase))
            {
                dxf = Path.Combine(work, "drawing.dxf");
                File.Copy(path, dxf);
            }
            var pdf = await OfficeConverter.ConvertAsync(dxf, "pdf", Path.Combine(work, "pdf"), ct, timeoutSeconds: 120);
            return PdfTools.RenderPagePngWide(pdf, 1, maxSide: 2400);
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
    }

    public static List<string> ReadTexts(CadDocument doc)
    {
        var seen = new HashSet<string>();
        var lines = new List<string>();
        // Model space, then the paper layouts: title blocks and sheet notes usually live there. Each space has
        // its own coordinates, so each is ordered on its own.
        var layouts = doc.BlockRecords.Where(b => b.Name.StartsWith("*Paper_Space", StringComparison.OrdinalIgnoreCase));
        foreach (var space in layouts.Select(b => b.Entities.AsEnumerable()).Prepend(doc.Entities))
        {
            var items = new List<(double X, double Y, string Text)>();
            foreach (var e in space) Collect(e, items, 0);
            // reading order: top to bottom, then left to right
            foreach (var (_, _, text) in items.OrderBy(t => -Math.Round(t.Y)).ThenBy(t => t.X))
            {
                var clean = string.Join(' ', text.Replace("\\P", "\n").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                if (clean.Length > 0 && seen.Add(clean)) lines.Add(clean);
            }
        }
        return lines;
    }

    private static void Collect(Entity entity, List<(double, double, string)> items, int depth)
    {
        switch (entity)
        {
            case TextEntity t when !string.IsNullOrWhiteSpace(t.Value):
                items.Add((t.InsertPoint.X, t.InsertPoint.Y, t.Value));
                break;
            case MText m:
                var plain = string.Join('\n', m.GetPlainTextLines());
                if (!string.IsNullOrWhiteSpace(plain)) items.Add((m.InsertPoint.X, m.InsertPoint.Y, plain));
                break;
            case AttributeBase a when !string.IsNullOrWhiteSpace(a.Value):
                items.Add((a.InsertPoint.X, a.InsertPoint.Y, string.IsNullOrEmpty(a.Tag) ? a.Value : $"{a.Tag}: {a.Value}"));
                break;
            case Dimension d when !string.IsNullOrEmpty(d.Text) && d.Text != "<>":
                items.Add((d.TextMiddlePoint.X, d.TextMiddlePoint.Y, d.Text));
                break;
            case Insert ins:
                foreach (var attr in ins.Attributes)
                {
                    if (!string.IsNullOrWhiteSpace(attr.Value))
                        items.Add((ins.InsertPoint.X, ins.InsertPoint.Y, $"{attr.Tag}: {attr.Value}"));
                }
                if (depth < 3 && ins.Block is { } block && !block.Name.StartsWith('*'))
                {
                    foreach (var sub in block.Entities) Collect(sub, items, depth + 1);
                }
                break;
        }
    }
}

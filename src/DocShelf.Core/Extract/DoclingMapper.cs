using System.Text;
using System.Text.Json.Nodes;
using DocShelf.Models;
using SkiaSharp;

namespace DocShelf.Extract;

/// <summary>Turns a DoclingDocument (the JSON docling-serve returns) into blocks, in reading order.</summary>
public static class DoclingMapper
{
    public static ParsedDocument ToBlocks(JsonNode doc, string outDir, Func<int, byte[]?>? pageImage = null)
    {
        var blocks = new List<Block>();
        var pendingList = new List<string>();
        int? listPage = null;
        var picN = 0;
        var texts = doc["texts"]?.AsArray() ?? [];
        var tables = doc["tables"]?.AsArray() ?? [];
        var pictures = doc["pictures"]?.AsArray() ?? [];
        var groups = doc["groups"]?.AsArray() ?? [];
        var pages = doc["pages"]?.AsObject();

        JsonNode? Resolve(string? reference)
        {
            if (reference is null || !reference.StartsWith("#/", StringComparison.Ordinal)) return null;
            var parts = reference[2..].Split('/');
            if (parts.Length != 2 || !int.TryParse(parts[1], out var index)) return null;
            var array = parts[0] switch { "texts" => texts, "tables" => tables, "pictures" => pictures, "groups" => groups, _ => null };
            return array is not null && index >= 0 && index < array.Count ? array[index] : null;
        }

        void FlushList()
        {
            if (pendingList.Count > 0) blocks.Add(Block.Of(BlockType.Text, string.Join('\n', pendingList), listPage));
            pendingList = [];
            listPage = null;
        }

        string Caption(JsonNode item) =>
            string.Join(' ', (item["captions"]?.AsArray() ?? []).Select(c => Resolve(c?["$ref"]?.GetValue<string>())?["text"]?.GetValue<string>() ?? "").Where(t => t.Length > 0)).Trim();

        void Visit(JsonNode? node, string? reference)
        {
            if (node is null) return;
            var page = node["prov"]?.AsArray().FirstOrDefault()?["page_no"]?.GetValue<int>();
            var label = node["label"]?.GetValue<string>() ?? "";
            var kind = reference?.Split('/')[1] ?? "";
            if (kind == "groups")
            {
                if (label == "sheet" && node["name"]?.GetValue<string>() is { Length: > 0 } sheet)
                {
                    FlushList();
                    blocks.Add(Block.Of(BlockType.Heading, sheet, page: null, level: 2));
                }
            }
            else if (kind == "texts")
            {
                var text = node["text"]?.GetValue<string>() ?? "";
                if (label == "list_item")
                {
                    if (pendingList.Count == 0) listPage = page;
                    var marker = (node["marker"]?.GetValue<string>() ?? "-").Trim();
                    pendingList.Add($"{(marker.Length > 0 ? marker : "-")} {text}".Trim());
                }
                else
                {
                    FlushList();
                    switch (label)
                    {
                        case "title":
                            blocks.Add(Block.Of(BlockType.Heading, text, page, 1));
                            break;
                        case "section_header":
                            blocks.Add(Block.Of(BlockType.Heading, text, page, Math.Min(6, (node["level"]?.GetValue<int>() ?? 1) + 1)));
                            break;
                        case "code":
                            blocks.Add(Block.Of(BlockType.Code, text, page));
                            break;
                        case "formula":
                            if (text.Trim().Length > 0) blocks.Add(Block.Of(BlockType.Text, $"$${text}$$", page));
                            break;
                        case "page_header" or "page_footer" or "caption":
                            break;
                        default:
                            if (text.Trim().Length > 0) blocks.Add(Block.Of(BlockType.Text, text, page));
                            break;
                    }
                }
            }
            else if (kind == "tables")
            {
                FlushList();
                var md = TableToMarkdown(node["data"]);
                if (md.Trim().Length > 0)
                {
                    var caption = Caption(node);
                    var block = Block.Of(BlockType.Table, md, page);
                    if (caption.Length > 0) block.Meta["caption"] = caption;
                    blocks.Add(block);
                }
            }
            else if (kind == "pictures")
            {
                FlushList();
                picN++;
                var caption = Caption(node);
                var rel = SavePicture(node, outDir, picN, page, pages, pageImage);
                var block = Block.Of(BlockType.Figure, caption, page);
                block.Image = rel;
                if (caption.Length > 0) block.Meta["caption"] = caption;
                blocks.Add(block);
            }

            foreach (var child in node["children"]?.AsArray() ?? [])
            {
                var childRef = child?["$ref"]?.GetValue<string>();
                Visit(Resolve(childRef), childRef);
            }
        }

        foreach (var child in doc["body"]?["children"]?.AsArray() ?? [])
        {
            var reference = child?["$ref"]?.GetValue<string>();
            Visit(Resolve(reference), reference);
        }
        FlushList();
        var pageCount = pages?.Count ?? 0;
        if (pageCount == 0) pageCount = blocks.Max(b => b.Page ?? 0) is var m && blocks.Count > 0 ? m : 0;
        return new ParsedDocument { Blocks = blocks, Parser = "docling", Pages = pageCount };
    }

    /// <summary>Markdown table from Docling's cell list (row/column spans are repeated in the cells they cover).</summary>
    public static string TableToMarkdown(JsonNode? data)
    {
        var cells = data?["table_cells"]?.AsArray();
        if (cells is null || cells.Count == 0) return "";
        var rows = data!["num_rows"]?.GetValue<int>() ?? 0;
        var cols = data["num_cols"]?.GetValue<int>() ?? 0;
        if (rows == 0 || cols == 0) return "";
        var grid = new string[rows, cols];
        foreach (var cell in cells)
        {
            var text = (cell?["text"]?.GetValue<string>() ?? "").Replace("\n", " ").Replace("|", "\\|").Trim();
            int r0 = cell?["start_row_offset_idx"]?.GetValue<int>() ?? 0, r1 = cell?["end_row_offset_idx"]?.GetValue<int>() ?? r0 + 1;
            int c0 = cell?["start_col_offset_idx"]?.GetValue<int>() ?? 0, c1 = cell?["end_col_offset_idx"]?.GetValue<int>() ?? c0 + 1;
            for (var r = r0; r < Math.Min(r1, rows); r++)
                for (var c = c0; c < Math.Min(c1, cols); c++)
                    grid[r, c] ??= text;
        }
        var sb = new StringBuilder();
        for (var r = 0; r < rows; r++)
        {
            sb.Append("| ");
            sb.Append(string.Join(" | ", Enumerable.Range(0, cols).Select(c => grid[r, c] ?? "")));
            sb.Append(" |\n");
            if (r == 0) sb.Append('|').Append(string.Concat(Enumerable.Repeat("---|", cols))).Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    private static string SavePicture(JsonNode item, string outDir, int n, int? page, JsonObject? pages, Func<int, byte[]?>? pageImage)
    {
        byte[]? bytes = null;
        var uri = item["image"]?["uri"]?.GetValue<string>();
        if (uri is not null && uri.StartsWith("data:", StringComparison.Ordinal))
        {
            var comma = uri.IndexOf(',');
            if (comma > 0)
            {
                try { bytes = Convert.FromBase64String(uri[(comma + 1)..]); }
                catch (FormatException) { bytes = null; }
            }
        }
        bytes ??= CropFromPage(item, page, pages, pageImage);
        if (bytes is null) return "";
        var rel = $"figures/p{page ?? 0}_{n}.png";
        var target = Path.Combine(outDir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllBytes(target, bytes);
        return rel;
    }

    /// <summary>Cuts the picture out of a rendered page using Docling's bounding box.</summary>
    private static byte[]? CropFromPage(JsonNode item, int? page, JsonObject? pages, Func<int, byte[]?>? pageImage)
    {
        if (page is null || pageImage is null) return null;
        var prov = item["prov"]?.AsArray().FirstOrDefault();
        var bbox = prov?["bbox"];
        var size = pages?[page.Value.ToString()]?["size"];
        if (bbox is null || size is null) return null;
        var render = pageImage(page.Value);
        if (render is null || ImageTools.Size(render) is not var (iw, ih)) return null;
        double pw = size["width"]?.GetValue<double>() ?? 0, ph = size["height"]?.GetValue<double>() ?? 0;
        if (pw <= 0 || ph <= 0) return null;
        double l = bbox["l"]!.GetValue<double>(), r = bbox["r"]!.GetValue<double>(), t = bbox["t"]!.GetValue<double>(), b = bbox["b"]!.GetValue<double>();
        var bottomLeft = (bbox["coord_origin"]?.GetValue<string>() ?? "").Contains("BOTTOM", StringComparison.OrdinalIgnoreCase);
        var top = bottomLeft ? ph - Math.Max(t, b) : Math.Min(t, b);
        var bottom = bottomLeft ? ph - Math.Min(t, b) : Math.Max(t, b);
        var sx = iw / pw;
        var sy = ih / ph;
        var padX = (r - l) * 0.02;
        var padY = (bottom - top) * 0.02;
        var rect = new SKRectI((int)((l - padX) * sx), (int)((top - padY) * sy), (int)Math.Ceiling((r + padX) * sx), (int)Math.Ceiling((bottom + padY) * sy));
        rect = new SKRectI(Math.Max(0, rect.Left), Math.Max(0, rect.Top), Math.Min(iw, rect.Right), Math.Min(ih, rect.Bottom));
        if (rect.Width < 8 || rect.Height < 8) return null;
        try { return ImageTools.Crop(render, rect); }
        catch (ArgumentException) { return null; }
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EzRag.Config;
using EzRag.Extract;
using EzRag.Models;
using EzRag.Storage;
using EzRag.Text;

namespace EzRag.Indexing;

/// <summary>Index one file: read, look at pictures and poor pages, chunk, embed, store.</summary>
public sealed class Indexer(EzRagCore core)
{
    /// <summary>Bump when readers change in a way that makes cached results wrong.</summary>
    public const int ParseVersion = 4;

    /// <summary>
    /// Bump when what is made of a reading changes (the search words, the chunks of pictures): files indexed before are indexed
    /// again from their cached reading when the server starts, which does not read them from scratch or call Docling.
    /// </summary>
    public const int Revision = 2;
    private const int MaxPoorPages = 200;
    private const int MaxDrawingPages = 20;
    private const int EmbedBatch = 48;
    private const int VisionWorkers = 3;

    private Database Db => core.Db;

    public async Task RunAsync(long fileId, bool forceReread, CancellationToken ct)
    {
        var row = Db.GetFile(fileId);
        if (row is null) return;
        try
        {
            await IndexAsync(row, forceReread, ct);
        }
        catch (OperationCanceledException)
        {
            Db.SetStatus(fileId, "uploaded");
        }
        catch (UnsupportedException e)
        {
            Db.SetStatus(fileId, "unsupported", "", e.Message);
        }
        catch (Exception e) when (e is ExtractorException or ModelException)
        {
            Db.SetStatus(fileId, "error", "", e.Message);
        }
        catch (Exception e)
        {
            // never kill the worker
            Db.SetStatus(fileId, "error", "", $"{e.GetType().Name}: {e.Message}");
        }
    }

    private async Task IndexAsync(FileRow row, bool forceReread, CancellationToken ct)
    {
        var settings = core.Settings.Current;
        Db.SetStatus(row.Id, "working", Stages.Reading);
        var path = core.FilePath(row);
        var outDir = core.DerivedPath(row.Id);
        var cache = Path.Combine(outDir, "parsed.json");
        var signature = $"{ParseVersion}:{row.Sha256}:{settings.Ocr.Engine}:{settings.Ocr.Languages}";
        // Page pictures of a PDF exist only while a vision model is connected, so turning that on (or off) must read the file again.
        if (row.Ext == ".pdf") signature += $":{(settings.Vision.Ready && settings.Vision.ReadPoorPages ? "p" : "-")}{(settings.Vision.Ready && settings.Vision.DescribeFigures ? "d" : "-")}";

        // Report templates used to be read as plain text; the reader for them marks its own cache entries, so only they are read again.
        if (FileKinds.ReportTemplates.Contains(row.Ext)) signature += ":report1";

        ParsedDocument? parsed = null;
        if (forceReread)
        {
            DeleteDir(outDir);
        }
        else if (File.Exists(cache))
        {
            try
            {
                var node = JsonNode.Parse(await File.ReadAllTextAsync(cache, ct))!;
                if ((string?)node["signature"] == signature) parsed = ParsedDocument.FromJson(node["doc"]!.ToJsonString());
            }
            catch (Exception e) when (e is IOException or JsonException or InvalidDataException or NullReferenceException)
            {
                parsed = null;
            }
        }
        if (parsed is null)
        {
            DeleteDir(outDir);
            Directory.CreateDirectory(outDir);
            var opts = new ExtractOptions { OcrEngine = settings.Ocr.Engine, OcrLanguages = settings.Ocr.Languages };
            parsed = await core.Hub.ExtractAsync(path, outDir, opts, row.Name, ct);
            ct.ThrowIfCancellationRequested();
            PdfPagePictures(row, path, outDir, parsed);
            var doc = JsonNode.Parse(parsed.ToJson())!;
            var wrapper = new JsonObject { ["signature"] = signature, ["doc"] = doc };
            await File.WriteAllTextAsync(cache, wrapper.ToJsonString(), ct);
        }
        ct.ThrowIfCancellationRequested();

        var warnings = new List<Warning>(parsed.Warnings);
        await LookAtImagesAsync(row.Id, outDir, parsed, warnings, ct);
        ct.ThrowIfCancellationRequested();

        var title = Path.GetFileName(row.Name);
        NameUndescribedPictures(parsed.Blocks, title, rel =>
        {
            try { return ImageTools.Size(File.ReadAllBytes(Path.Combine(outDir, rel))); }
            catch (IOException) { return null; }
        });
        var chunks = Chunker.Build(parsed.Blocks, title);
        if (chunks.Count == 0)
        {
            if (parsed.Blocks.Any(b => b.Type is BlockType.Figure or BlockType.PageImage) || warnings.Any(w => w.Code == "poor_pages_no_vision"))
                throw new ExtractorException(
                    "No readable text. This looks like a scan or a picture: connect a vision model in Settings or install text recognition (Tesseract).");
            throw new ExtractorException("No text, tables or pictures were found in this file.");
        }

        float[][]? vectors = null;
        var model = "";
        var embedder = core.Embedder();
        if (embedder is not null)
        {
            var texts = chunks.Select(c => Chunker.EmbeddingText(c, title)).ToList();
            var parts = new List<float[]>();
            for (var i = 0; i < texts.Count; i += EmbedBatch)
            {
                ct.ThrowIfCancellationRequested();
                Db.SetStage(row.Id, Stages.Embedding(Math.Min(i + EmbedBatch, texts.Count), texts.Count));
                parts.AddRange(await embedder.EmbedDocumentsAsync(texts.Skip(i).Take(EmbedBatch).ToList(), ct));
            }
            vectors = [.. parts];
            model = embedder.ModelId;
        }
        else
        {
            warnings.Add(Warning.Of("no_embeddings", "Semantic search is off: no embeddings model is set (keyword search works)."));
        }

        var bodies = chunks.Select(c => TextTools.FtsBody($"{title} {c.Heading} {c.Text}")).ToList();
        Db.ReplaceChunks(row.Id, chunks, bodies, vectors, model);
        var figures = chunks.Count(c => c.Kind is "figure" or "page");
        Db.FinishFile(row.Id, parsed.Parser, parsed.Pages, chunks.Count, figures,
            JsonSerializer.Serialize(warnings.Take(12), Json.Options));
    }

    /// <summary>Pictures smaller than this (either side, in pixels) are logos and bullets, not content.</summary>
    private const int MinPictureSide = 64;
    private const int MaxNamedPictures = 40;

    /// <summary>
    /// A picture nobody described (no vision model, or it failed) would have no text and so no chunk: the model could never learn
    /// that it exists, let alone look at it. Such a picture gets a short text of its own: the file, the section and what the
    /// document says just before it ("the code is in the screenshot below"), so a search finds it and <c>get_image</c> can show it.
    /// </summary>
    public static void NameUndescribedPictures(IReadOnlyList<Block> blocks, string title, Func<string, (int, int)?>? size = null)
    {
        var named = 0;
        string before = "";
        for (var i = 0; i < blocks.Count; i++)
        {
            var b = blocks[i];
            if ((b.Type is BlockType.Text or BlockType.Heading) && b.Text.Trim().Length > 0) before = b.Text.Trim();
            if (b.Type != BlockType.Figure || b.Text.Trim().Length > 0) continue;
            // A picture that is the whole point of the file stays findable by its name even if nobody described it.
            if (b.Meta.ContainsKey("whole_image")) { b.Text = $"Image: {title}"; continue; }
            if (b.Meta.ContainsKey("drawing")) { b.Text = $"Drawing: {title}"; continue; }
            if (b.Image.Length == 0 || named >= MaxNamedPictures) continue;
            if (size?.Invoke(b.Image) is var (w, h) && Math.Min(w, h) < MinPictureSide) continue;
            named++;
            var near = before.Length > 0 ? $" It comes after: \"{TextTools.Clip(before, 240)}\"" : "";
            b.Text = $"Picture in {title}, not described (nobody has read it: open it with get_image).{near}";
            b.Meta["undescribed"] = "true";
        }
    }

    private static void DeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch (IOException) { /* best effort */ }
    }

    // -------------------------------------------------------------------------------------------
    /// <summary>Pictures of PDF pages for the vision model: pages with no readable text, and vector drawings.</summary>
    private void PdfPagePictures(FileRow row, string path, string outDir, ParsedDocument parsed)
    {
        if (row.Ext != ".pdf") return;
        // the simple reader already made page images of the pages without text
        if (parsed.Parser != "pdf-text-layer") PoorPages(path, outDir, parsed);
        DrawingPages(path, outDir, parsed);
    }

    /// <summary>
    /// A CAD sheet saved as PDF has a text layer (title block, labels), so it never counts as an unreadable page, yet most of its
    /// meaning is lines. Such pages (many vector paths, few words) are drawn and described like the pictures of DXF files.
    /// </summary>
    private void DrawingPages(string path, string outDir, ParsedDocument parsed)
    {
        var vcfg = core.Settings.Current.Vision;
        if (!(vcfg.Ready && vcfg.DescribeFigures)) return;
        var withPicture = parsed.Blocks.Where(b => b.Page is not null && b.Type is BlockType.Figure or BlockType.PageImage)
            .Select(b => b.Page!.Value).ToHashSet();
        List<int> pages;
        try { pages = PdfTools.DrawingPages(path, MaxDrawingPages, withPicture); }
        catch (Exception) { return; }
        if (pages.Count == 0) return;
        foreach (var p in pages)
        {
            var rel = $"pages/p{p}.jpg";
            var target = Path.Combine(outDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            try
            {
                File.WriteAllBytes(target, PdfTools.RenderPage(path, p, dpi: 200, maxSide: 2600));
            }
            catch (Exception e)
            {
                parsed.Warnings.Add(Warning.Of("page_render_failed", $"Page {p} could not be rendered: {e.Message}",
                    ("p", p.ToString()), ("e", TextTools.Clip(e.Message, 200))));
                continue;
            }
            parsed.Blocks.Add(new Block { Type = BlockType.Figure, Page = p, Image = rel, Meta = { ["drawing"] = "true" } });
        }
        parsed.Blocks = [.. parsed.Blocks.OrderBy(b => b.Page is null).ThenBy(b => b.Page ?? 0)];
    }

    /// <summary>PDF pages the reader found nothing on (scans, drawings) become page images for the vision model.</summary>
    private void PoorPages(string path, string outDir, ParsedDocument parsed)
    {
        int total;
        try { total = PdfTools.PageCount(path); }
        catch (Exception) { return; }

        var chars = new Dictionary<int, int>();
        var hasFigure = new HashSet<int>();
        foreach (var b in parsed.Blocks)
        {
            if (b.Page is not { } page) continue;
            if (b.Type is BlockType.Text or BlockType.Table or BlockType.Heading) chars[page] = chars.GetValueOrDefault(page) + b.Text.Length;
            else if (b.Type == BlockType.Figure) hasFigure.Add(page);
        }
        var poor = Enumerable.Range(1, total).Where(p => chars.GetValueOrDefault(p) < PdfTools.PoorPageChars && !hasFigure.Contains(p)).ToList();
        if (poor.Count == 0) return;

        var vcfg = core.Settings.Current.Vision;
        if (!(vcfg.Ready && vcfg.ReadPoorPages))
        {
            parsed.Warnings.Add(Warning.Of("poor_pages_no_vision",
                $"{poor.Count} page(s) have no readable text (scan or drawing); connect a vision model in Settings to read them.",
                ("n", poor.Count.ToString())));
            return;
        }
        foreach (var p in poor.Take(MaxPoorPages))
        {
            var rel = $"pages/p{p}.jpg";
            var target = Path.Combine(outDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            try
            {
                File.WriteAllBytes(target, PdfTools.RenderPage(path, p));
            }
            catch (Exception e)
            {
                parsed.Warnings.Add(Warning.Of("page_render_failed", $"Page {p} could not be rendered: {e.Message}",
                    ("p", p.ToString()), ("e", TextTools.Clip(e.Message, 200))));
                continue;
            }
            parsed.Blocks.Add(new Block { Type = BlockType.PageImage, Page = p, Image = rel });
        }
        if (poor.Count > MaxPoorPages)
            parsed.Warnings.Add(Warning.Of("poor_pages_capped", $"Only the first {MaxPoorPages} of {poor.Count} unreadable pages were read.", ("n", poor.Count.ToString())));
        // stable sort keeps the order inside a page; blocks without a page go last
        parsed.Blocks = [.. parsed.Blocks.OrderBy(b => b.Page is null).ThenBy(b => b.Page ?? 0)];
    }

    // -------------------------------------------------------------------------------------------
    private async Task LookAtImagesAsync(long fileId, string outDir, ParsedDocument parsed, List<Warning> warnings, CancellationToken ct)
    {
        var vision = core.Vision();
        var vcfg = core.Settings.Current.Vision;
        var targets = parsed.Blocks.Where(b => b.Type is BlockType.Figure or BlockType.PageImage && b.Image.Length > 0 && !b.Meta.ContainsKey("described")).ToList();
        if (targets.Count == 0) return;
        if (vision is null)
        {
            var n = targets.Count(b => b.Type == BlockType.Figure);
            if (n > 0)
                warnings.Add(Warning.Of("figures_not_described", $"{n} picture(s) were not described: no vision model is set in Settings.", ("n", n.ToString())));
            return;
        }

        var jobs = new List<Block>();
        foreach (var b in targets)
        {
            if (b.Type == BlockType.Figure && !vcfg.DescribeFigures && !b.Meta.ContainsKey("whole_image")) continue;
            if (b.Type == BlockType.PageImage && !vcfg.ReadPoorPages) continue;
            if (!File.Exists(Path.Combine(outDir, b.Image))) continue;
            jobs.Add(b);
        }
        if (jobs.Count == 0) return;

        // "auto" means the language of the text in the picture, but small models ignore that rule: work the language out from
        // the document's own text (a Russian drawing has Russian labels in its text layer or in what OCR read).
        var language = VisionPrompts.IsAuto(vcfg.Language) ? VisionPrompts.LanguageFromText(DocumentText(parsed)) : null;

        var failures = 0;
        var lastFailure = "";
        var results = new string?[jobs.Count];
        var done = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, jobs.Count), new ParallelOptions { MaxDegreeOfParallelism = VisionWorkers, CancellationToken = ct }, async (i, token) =>
        {
            results[i] = await DescribeOneAsync(jobs[i], outDir, vision, vcfg, language, () => Volatile.Read(ref failures), msg =>
            {
                Interlocked.Increment(ref failures);
                lastFailure = msg;
            }, token);
            Db.SetStage(fileId, Stages.Describing(Interlocked.Increment(ref done), jobs.Count));
        });

        for (var i = 0; i < jobs.Count; i++)
        {
            var b = jobs[i];
            var text = results[i];
            if (text is null) continue;
            b.Meta["described"] = "true";
            if (VisionPrompts.IsEmptyAnswer(text))
            {
                b.Meta.TryGetValue("caption", out var caption);
                b.Text = caption ?? "";
                b.Meta["empty"] = "true";
                continue;
            }
            var prefix = b.Meta.TryGetValue("caption", out var cap) && cap.Length > 0 ? cap + "\n" : "";
            b.Text = prefix + text.Trim();
        }
        if (failures > 0)
            warnings.Add(Warning.Of("vision_problem", $"Vision model problem: {lastFailure}", ("msg", TextTools.Clip(lastFailure, 200))));
        // whole pages that stayed empty are dropped; so are figures judged empty that carry no text of their own
        parsed.Blocks = [.. parsed.Blocks.Where(b =>
            !(b.Type == BlockType.PageImage && b.Text.Trim().Length == 0)
            && !(b.Type == BlockType.Figure && b.Meta.ContainsKey("empty") && b.Text.Trim().Length == 0 && !b.Meta.ContainsKey("whole_image")))];
    }

    /// <summary>Up to a few thousand characters of the text of the document itself (not the picture descriptions), to tell its language.</summary>
    private static string DocumentText(ParsedDocument parsed)
    {
        var sb = new StringBuilder();
        foreach (var b in parsed.Blocks)
        {
            if (b.Type is not (BlockType.Text or BlockType.Heading or BlockType.Table)) continue;
            sb.Append(b.Text).Append('\n');
            if (sb.Length >= 6000) break;
        }
        return sb.ToString();
    }

    private async Task<string?> DescribeOneAsync(Block b, string outDir, IVision vision, VisionCfg vcfg, string? language, Func<int> failures, Action<string> fail, CancellationToken ct)
    {
        if (failures() >= 3) return null;
        var data = await File.ReadAllBytesAsync(Path.Combine(outDir, b.Image), ct);
        try
        {
            var size = ImageTools.Size(data);
            if (size is null) return "";
            if (Math.Min(size.Value.Width, size.Value.Height) < vcfg.MinSide && !b.Meta.ContainsKey("whole_image")) return "";
        }
        catch (Exception)
        {
            return "";
        }
        var purpose = b.Type == BlockType.PageImage ? "page" : "figure";
        var key = "v:" + Convert.ToHexString(SHA256.HashData([.. data, .. Encoding.UTF8.GetBytes($"|{purpose}|{vision.ModelId}|{language ?? vcfg.Language}|{VisionPrompts.Version}")])).ToLowerInvariant();
        var cached = Db.CacheGet(key);
        if (cached is not null) return cached;
        try
        {
            var text = await vision.DescribeAsync(data, purpose, ct, language);
            Db.CachePut(key, text);
            return text;
        }
        catch (ModelException e)
        {
            fail(e.Message);
            return null;
        }
    }
}

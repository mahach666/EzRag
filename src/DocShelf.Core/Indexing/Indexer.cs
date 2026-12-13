using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DocShelf.Config;
using DocShelf.Extract;
using DocShelf.Models;
using DocShelf.Storage;
using DocShelf.Text;

namespace DocShelf.Indexing;

/// <summary>Index one file: read, look at pictures and poor pages, chunk, embed, store.</summary>
public sealed class Indexer(DocShelfCore core)
{
    /// <summary>Bump when readers change in a way that makes cached results wrong.</summary>
    public const int ParseVersion = 2;
    private const int MaxPoorPages = 200;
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
        Db.SetStatus(row.Id, "working", "Чтение файла");
        var path = core.FilePath(row);
        var outDir = core.DerivedPath(row.Id);
        var cache = Path.Combine(outDir, "parsed.json");
        var signature = $"{ParseVersion}:{row.Sha256}:{settings.Ocr.Engine}:{settings.Ocr.Languages}";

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
            PoorPages(row, path, outDir, parsed);
            var doc = JsonNode.Parse(parsed.ToJson())!;
            var wrapper = new JsonObject { ["signature"] = signature, ["doc"] = doc };
            await File.WriteAllTextAsync(cache, wrapper.ToJsonString(), ct);
        }
        ct.ThrowIfCancellationRequested();

        var warnings = new List<Warning>(parsed.Warnings);
        await LookAtImagesAsync(row.Id, outDir, parsed, warnings, ct);
        ct.ThrowIfCancellationRequested();

        var title = Path.GetFileName(row.Name);
        foreach (var b in parsed.Blocks)
        {
            // A picture that is the whole point of the file stays findable by its name even if nobody described it.
            if (b.Type != BlockType.Figure || b.Text.Trim().Length > 0) continue;
            if (b.Meta.ContainsKey("whole_image")) b.Text = $"Изображение / image: {title}";
            else if (b.Meta.ContainsKey("drawing")) b.Text = $"Чертёж / drawing: {title}";
        }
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
                Db.SetStage(row.Id, $"Эмбеддинги {Math.Min(i + EmbedBatch, texts.Count)}/{texts.Count}");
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

    private static void DeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch (IOException) { /* best effort */ }
    }

    // -------------------------------------------------------------------------------------------
    /// <summary>PDF pages the reader found nothing on (scans, drawings) become page images for the vision model.</summary>
    private void PoorPages(FileRow row, string path, string outDir, ParsedDocument parsed)
    {
        if (row.Ext != ".pdf" || parsed.Parser == "pdf-text-layer") return;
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

        var failures = 0;
        var lastFailure = "";
        var results = new string?[jobs.Count];
        var done = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, jobs.Count), new ParallelOptions { MaxDegreeOfParallelism = VisionWorkers, CancellationToken = ct }, async (i, token) =>
        {
            results[i] = await DescribeOneAsync(jobs[i], outDir, vision, vcfg, () => Volatile.Read(ref failures), msg =>
            {
                Interlocked.Increment(ref failures);
                lastFailure = msg;
            }, token);
            Db.SetStage(fileId, $"Описание картинок {Interlocked.Increment(ref done)}/{jobs.Count}");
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

    private async Task<string?> DescribeOneAsync(Block b, string outDir, IVision vision, VisionCfg vcfg, Func<int> failures, Action<string> fail, CancellationToken ct)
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
        var key = "v:" + Convert.ToHexString(SHA256.HashData([.. data, .. Encoding.UTF8.GetBytes($"|{purpose}|{vision.ModelId}|{vcfg.Language}")])).ToLowerInvariant();
        var cached = Db.CacheGet(key);
        if (cached is not null) return cached;
        try
        {
            var text = await vision.DescribeAsync(data, purpose, ct);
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

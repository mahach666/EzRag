using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using SkiaSharp;
using DocShelf.Extract;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DocShelf.Tests.Support;

public static class Paths
{
    public static readonly string Root = FindRoot();
    public static string Corpus => Path.Combine(Root, "tests", "corpus");
    public static string Fixtures => Path.Combine(Root, "tests", "fixtures", "docling");

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DocShelf.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found");
    }

    public static string CorpusFile(string relative) => Path.Combine(Corpus, relative.Replace('/', Path.DirectorySeparatorChar));
}

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "docshelf-test-" + Guid.NewGuid().ToString("N"));

    public TempDir() => Directory.CreateDirectory(Path);

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch (IOException) { }
    }
}

/// <summary>Skipped when an external program is missing on this machine.</summary>
public sealed class NeedsTesseractFact : FactAttribute
{
    public NeedsTesseractFact()
    {
        if (!Tesseract.Available) Skip = "Tesseract is not installed";
    }
}

public sealed class NeedsLibreOfficeFact : FactAttribute
{
    public NeedsLibreOfficeFact()
    {
        if (OfficeConverter.SofficePath is null) Skip = "LibreOffice is not installed";
    }
}

public static class TestCore
{
    /// <summary>A core with fake embeddings and vision and an isolated environment (no process-wide variables).</summary>
    public static DocShelfCore Create(string dataDir, string? doclingUrl = null, bool fakeModels = true, Dictionary<string, string>? env = null)
    {
        var vars = new Dictionary<string, string> { ["DOCSHELF_TOKEN"] = "testkey" };
        if (fakeModels)
        {
            vars["DOCSHELF_EMBED_URL"] = "fake:";
            vars["DOCSHELF_EMBED_MODEL"] = "fake";
            vars["DOCSHELF_VISION_URL"] = "fake:";
            vars["DOCSHELF_VISION_MODEL"] = "fake";
        }
        foreach (var (k, v) in env ?? []) vars[k] = v;
        return new DocShelfCore(dataDir, doclingUrl ?? "", env: k => vars.GetValueOrDefault(k));
    }

    public static async Task<long> UploadAsync(DocShelfCore core, string corpusRelative, string? name = null)
    {
        await using var fs = File.OpenRead(Paths.CorpusFile(corpusRelative));
        return (await core.SaveUploadAsync(name ?? corpusRelative, fs)).Id;
    }

    public static async Task WaitIdleAsync(DocShelfCore core, int seconds = 180)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        await Task.Delay(100);
        while (core.Worker.Busy)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Indexing did not finish");
            await Task.Delay(100);
        }
    }

    public static async Task IndexAllAsync(DocShelfCore core)
    {
        core.Worker.Enqueue(core.PendingIds());
        await WaitIdleAsync(core);
    }
}

/// <summary>
/// A tiny stand-in for docling-serve (the real API: async convert, poll, result). It answers with captured
/// DoclingDocument JSON per uploaded file name; other files fail the way the real service reports a failure.
/// </summary>
public sealed class FakeDoclingServe : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, (string File, int Polls)> _tasks = new();
    private readonly Dictionary<string, JsonNode> _documents;

    public string Url { get; private set; } = "";
    public ConcurrentBag<string> Received { get; } = [];
    public ConcurrentBag<Dictionary<string, string>> LastForm { get; } = [];
    public bool Healthy { get; set; } = true;

    public FakeDoclingServe(Dictionary<string, JsonNode> documentsByFileName)
    {
        _documents = documentsByFileName;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.MapGet("/health", () => Healthy ? Results.Ok(new { status = "ok" }) : Results.StatusCode(503));
        _app.MapPost("/v1/convert/file/async", async (HttpRequest req) =>
        {
            var form = await req.ReadFormAsync();
            var file = form.Files["files"]!;
            Received.Add(file.FileName);
            LastForm.Add(form.ToDictionary(kv => kv.Key, kv => string.Join(",", kv.Value.ToArray())!));
            var id = Guid.NewGuid().ToString("N");
            _tasks[id] = (file.FileName, 0);
            return Results.Ok(new { task_id = id, task_type = "convert", task_status = "pending" });
        });
        _app.MapGet("/v1/status/poll/{id}", (string id) =>
        {
            if (!_tasks.TryGetValue(id, out var t)) return Results.NotFound(new { detail = "Task not found." });
            _tasks[id] = (t.File, t.Polls + 1);
            if (!_documents.ContainsKey(t.File))
                return Results.Ok(new { task_id = id, task_status = "failure", error_message = "no models available in the stand-in" });
            return Results.Ok(new { task_id = id, task_status = t.Polls >= 1 ? "success" : "started" });
        });
        _app.MapGet("/v1/result/{id}", (string id) =>
            _tasks.TryGetValue(id, out var t) && _documents.TryGetValue(t.File, out var doc)
                ? Results.Json(new { document = new { filename = t.File, json_content = doc.DeepClone() }, status = "success", errors = Array.Empty<string>() })
                : Results.NotFound());
    }

    public async Task StartAsync()
    {
        await _app.StartAsync();
        Url = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/');
    }

    /// <summary>The core stores uploads as "original.ext", so tests answer for that name with a captured document.</summary>
    public FakeDoclingServe Answer(string uploadedName, string fixtureName)
    {
        _documents[uploadedName] = JsonNode.Parse(File.ReadAllText(Path.Combine(Paths.Fixtures, fixtureName + ".json")))!;
        return this;
    }

    public static async Task<FakeDoclingServe> StartWithFixturesAsync()
    {
        var docs = new Dictionary<string, JsonNode>();
        foreach (var file in Directory.GetFiles(Paths.Fixtures, "*.json"))
        {
            var name = Path.GetFileNameWithoutExtension(file); // technical_spec.docx.json -> technical_spec.docx
            docs[name] = JsonNode.Parse(File.ReadAllText(file))!;
        }
        var server = new FakeDoclingServe(docs);
        await server.StartAsync();
        return server;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>An OpenAI-style endpoint that always answers 500: for testing model failures.</summary>
public sealed class BrokenModelServer : IDisposable
{
    private readonly WebApplication _app;
    public string Url { get; private set; } = "";

    public BrokenModelServer()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.MapFallback(() => Results.Json(new { error = new { message = "model is on fire" } }, statusCode: 500));
    }

    public async Task StartAsync()
    {
        await _app.StartAsync();
        Url = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/');
    }

    public void Dispose() => _app.DisposeAsync().AsTask().GetAwaiter().GetResult();
}


/// <summary>Synthetic pictures for orientation tests.</summary>
public static class TestImages
{
    /// <summary>
    /// A JPEG with the given EXIF orientation. Its pixels are stored so that, once the orientation is applied, the red
    /// marker sits at the top-left of the upright picture (the way a camera stores a rotated shot).
    /// </summary>
    public static byte[] ExifTagged(int exifOrientation, out SKSizeI storedSize)
    {
        const int w = 160, h = 96;             // upright size
        // upright picture: white, red 24x24 marker at top-left, blue bar at the bottom-right to tell mirrors apart
        using var upright = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using (var c = new SKCanvas(upright))
        {
            c.Clear(SKColors.White);
            using var red = new SKPaint { Color = new SKColor(230, 20, 20) };
            using var blue = new SKPaint { Color = new SKColor(20, 20, 230) };
            c.DrawRect(0, 0, 24, 24, red);
            c.DrawRect(w - 60, h - 10, 60, 10, blue);
        }
        // stored = inverse of the orientation transform applied to the upright picture
        var swap = exifOrientation >= 5;
        var sw = swap ? h : w; var sh = swap ? w : h;
        using var stored = new SKBitmap(sw, sh, SKColorType.Rgba8888, SKAlphaType.Opaque);
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                // where does upright pixel (x, y) live in the stored picture?
                (int X, int Y) p = exifOrientation switch
                {
                    2 => (w - 1 - x, y),
                    3 => (w - 1 - x, h - 1 - y),
                    4 => (x, h - 1 - y),
                    5 => (y, x),
                    6 => (y, w - 1 - x),      // rotate 90 CW to display: stored(sx, sy) shows at (h-1-sy, sx)
                    7 => (h - 1 - y, w - 1 - x),
                    8 => (h - 1 - y, x),
                    _ => (x, y),
                };
                stored.SetPixel(p.X, p.Y, upright.GetPixel(x, y));
            }
        using var image = SKImage.FromBitmap(stored);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 95);
        storedSize = new SKSizeI(sw, sh);
        return JpegWithExifOrientation(data.ToArray(), exifOrientation);
    }

    /// <summary>Inserts an APP1/Exif segment with only the orientation tag right after the JPEG start marker.</summary>
    private static byte[] JpegWithExifOrientation(byte[] jpeg, int orientation)
    {
        byte[] exif =
        [
            0xFF, 0xE1, 0x00, 0x1E,                      // APP1, length 30
            (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0,
            (byte)'M', (byte)'M', 0x00, 0x2A, 0, 0, 0, 8, // TIFF header, big endian, IFD at 8
            0x00, 0x01,                                  // one entry
            0x01, 0x12, 0x00, 0x03, 0, 0, 0, 1, 0x00, (byte)orientation, 0, 0, // Orientation, SHORT, 1
            0, 0, 0, 0,                                  // no next IFD
        ];
        var result = new byte[jpeg.Length + exif.Length];
        Buffer.BlockCopy(jpeg, 0, result, 0, 2);
        Buffer.BlockCopy(exif, 0, result, 2, exif.Length);
        Buffer.BlockCopy(jpeg, 2, result, 2 + exif.Length, jpeg.Length - 2);
        return result;
    }
}

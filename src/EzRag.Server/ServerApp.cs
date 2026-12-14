using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EzRag.Config;
using EzRag.Extract;
using EzRag.Models;
using EzRag.Rules;
using EzRag.Storage;
using EzRag.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.FileProviders;
using ModelContextProtocol.AspNetCore;
using SkiaSharp;

namespace EzRag.Server;

public static class ServerApp
{
    public static readonly string Version = typeof(ServerApp).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0.0.0";

    /// <summary>
    /// EZRAG_DATA, otherwise a folder of the current user: a tool installed with "dotnet tool install" must not write
    /// its library into whatever folder it was started from.
    /// </summary>
    public static string DataFolder()
    {
        var set = Environment.GetEnvironmentVariable("EZRAG_DATA");
        if (!string.IsNullOrWhiteSpace(set)) return set;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrEmpty(home) ? "data" : Path.Combine(home, "EzRag");
    }

    /// <summary>Builds the web application. Tests pass their own core and URLs.</summary>
    public static WebApplication Build(string[] args, EzRagCore? core = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
        core ??= new EzRagCore(DataFolder());

        if (string.IsNullOrEmpty(builder.Configuration["urls"]) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
        {
            // Local by default; the Docker image sets EZRAG_HOST=0.0.0.0 and publishes the port to this computer only.
            var host = Environment.GetEnvironmentVariable("EZRAG_HOST") ?? "127.0.0.1";
            var port = Environment.GetEnvironmentVariable("EZRAG_PORT") ?? "8765";
            builder.WebHost.UseUrls($"http://{host}:{port}");
        }
        builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = null);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        builder.Services.AddSingleton(core);
        builder.Services.Configure<JsonOptions>(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = Json.Options.PropertyNamingPolicy;
            o.SerializerOptions.DictionaryKeyPolicy = null;
            o.SerializerOptions.PropertyNameCaseInsensitive = true;
        });
        builder.Services.Configure<FormOptions>(o =>
        {
            o.MultipartBodyLengthLimit = long.MaxValue;
            o.ValueCountLimit = 100_000;
            o.MultipartHeadersLengthLimit = 64 * 1024;
        });
        builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader().WithExposedHeaders("Mcp-Session-Id")));
        builder.Services.AddMcpServer(o => o.ServerInstructions = EzRagTools.Instructions)
            .WithHttpTransport(o =>
            {
                o.Stateless = true;
                // stateless: this runs on every request, so it must stay cheap (only the names of the rule files are read)
                o.ConfigureSessionOptions = (_, options, _) =>
                {
                    options.ServerInstructions = EzRagTools.BuildInstructions(RuleBook.RuleFileNames(core.Db));
                    return Task.CompletedTask;
                };
            })
            .WithTools<EzRagTools>()
            .WithResources<EzRagResources>();

        var app = builder.Build();
        app.Lifetime.ApplicationStopping.Register(core.Dispose);
        app.UseCors();
        app.Use(KeyGate(core));

        var web = new PhysicalFileProvider(Path.Combine(AppContext.BaseDirectory, "wwwroot"));
        app.MapGet("/", () => Results.File(Path.Combine(AppContext.BaseDirectory, "wwwroot", "index.html"), "text/html; charset=utf-8"))
            .AddEndpointFilter(async (ctx, next) =>
            {
                ctx.HttpContext.Response.Headers.CacheControl = "no-cache";
                return await next(ctx);
            });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = web,
            RequestPath = "/static",
            OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache",
        });

        MapApi(app, core);
        app.MapMcp("/mcp");
        app.Logger.LogInformation("Data folder: {Path} (set EZRAG_DATA to change it)", core.DataDir);
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("EZRAG_TOKEN")))
            app.Logger.LogInformation("Access key: {Key} (set EZRAG_TOKEN to choose your own; Connect tab > Issue a new key replaces it)", core.Settings.Current.AccessKey);
        if (core.Settings.Current.AutoIndex) core.Worker.Enqueue([.. core.FilesNeedingNewRevision(), .. core.PendingIds()]);
        return app;
    }

    // -- access key -----------------------------------------------------------------------------------
    private static Func<HttpContext, Func<Task>, Task> KeyGate(EzRagCore core) => async (ctx, next) =>
    {
        var path = ctx.Request.Path.Value ?? "";
        var guarded = (path.StartsWith("/api/", StringComparison.Ordinal) && path != "/api/bootstrap" && path != "/api/kinds")
                      || path == "/mcp" || path.StartsWith("/mcp/", StringComparison.Ordinal);
        if (!guarded || HttpMethods.IsOptions(ctx.Request.Method))
        {
            await next();
            return;
        }
        var provided = ctx.Request.Headers["X-Access-Key"].ToString();
        var auth = ctx.Request.Headers.Authorization.ToString();
        if (provided.Length == 0 && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) provided = auth[7..].Trim();
        if (provided.Length == 0) provided = ctx.Request.Query["key"].ToString();
        var expected = core.Settings.Current.AccessKey;
        if (provided.Length == 0 || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(provided)), SHA256.HashData(Encoding.UTF8.GetBytes(expected))))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            ctx.Response.Headers.WWWAuthenticate = "Bearer realm=\"ezrag\"";
            await ctx.Response.WriteAsJsonAsync(new { error = "unauthorized", detail = "Access key required", hint = "send the access key as Authorization: Bearer <key>" });
            return;
        }
        await next();
    };

    /// <summary>
    /// Whether the first-run key may be shown to this request: a same-origin browser (or a plain client) that reaches the
    /// server by a local name or address, not by an arbitrary domain (DNS rebinding) and not from another site's page.
    /// </summary>
    public static bool BootstrapAllowed(string host, string authority, string origin, string fetchSite, string? publicUrl)
    {
        if (fetchSite.Length > 0 && fetchSite is not ("same-origin" or "none")) return false;
        if (origin.Length > 0 && (!Uri.TryCreate(origin, UriKind.Absolute, out var o) || !string.Equals(o.Authority, authority, StringComparison.OrdinalIgnoreCase)))
            return false;
        if (publicUrl is { Length: > 0 } && Uri.TryCreate(publicUrl, UriKind.Absolute, out var pub) && string.Equals(pub.Host, host, StringComparison.OrdinalIgnoreCase))
            return true;
        if (host.Length == 0) return false;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || !host.Contains('.') && !host.Contains(':')) return true; // localhost, docker service or machine name
        if (host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var ip)) return false;
        if (System.Net.IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127);
    }

    private static IResult Fail(int status, string detail) => Results.Json(new { detail }, statusCode: status);

    // -- REST -----------------------------------------------------------------------------------------
    private static void MapApi(WebApplication app, EzRagCore core)
    {
        app.MapGet("/healthz", () => new { ok = true, version = Version });
        app.MapGet("/api/bootstrap", (HttpContext ctx) =>
        {
            // The key is handed to the first browser that asks. A web page of another site that the user happens to
            // have open must not be that browser (it can reach localhost too), so such requests do not get it.
            if (!BootstrapAllowed(ctx.Request.Host.Host, ctx.Request.Host.Value ?? "", ctx.Request.Headers.Origin.ToString(),
                    ctx.Request.Headers["Sec-Fetch-Site"].ToString(), Environment.GetEnvironmentVariable("EZRAG_PUBLIC_URL")))
                return Fail(StatusCodes.Status403Forbidden,
                    "The access key is only shown to a browser that opens this server directly (localhost or a local network address). " +
                    "Find the key in the server log (docker compose logs ezrag) or set EZRAG_TOKEN.");
            return Results.Json(new { key = core.Settings.RevealKeyOnce(), version = Version });
        });
        app.MapGet("/api/kinds", () => new { example = FileKinds.Guess(".pdf") });

        app.MapGet("/api/status", async (CancellationToken ct) =>
        {
            var emb = core.Embedder();
            var working = core.Db.Query("SELECT id, name, stage FROM files WHERE status='working'",
                r => new { id = r.GetInt64(0), name = r.GetString(1), stage = r.GetString(2) });
            var caps = await core.Hub.CapabilitiesAsync(ct);
            return new
            {
                version = Version,
                counts = core.Db.Counts(),
                pending = core.PendingIds().Count,
                busy = core.Worker.Busy,
                working,
                semantic = emb is not null,
                embedding_model = emb?.ModelId ?? "",
                vision = core.Vision() is not null,
                capabilities = new { docling = caps.Docling, libreoffice = caps.Libreoffice, tesseract = caps.Tesseract, dwg_converter = caps.DwgConverter },
                rules = RulesDto(core.Rules() with { Text = "" }),
                auto_index = core.Settings.Current.AutoIndex,
                max_upload_mb = core.MaxUploadBytes / (1024 * 1024),
            };
        });

        // -- files
        app.MapGet("/api/files", () => core.Db.ListFiles().Select(core.FileDto));

        app.MapPost("/api/files", async (HttpRequest req, CancellationToken ct) =>
        {
            if (!req.HasFormContentType) return Fail(400, "Send the files as multipart/form-data (field \"files\").");
            var form = await req.ReadFormAsync(ct);
            var files = form.Files.GetFiles("files");
            var paths = form["paths"];
            var mode = form["mode"].ToString();
            if (mode.Length > 0 && !FileModes.IsValid(mode)) return Fail(400, "mode must be \"rule\" or \"reference\".");
            var results = new List<object>();
            for (var i = 0; i < files.Count; i++)
            {
                var f = files[i];
                var name = i < paths.Count && !string.IsNullOrEmpty(paths[i]) ? paths[i]! : f.FileName;
                try
                {
                    await using var stream = f.OpenReadStream();
                    var (id, replaced) = await core.SaveUploadAsync(name, stream, ct, mode.Length > 0 ? mode : null);
                    results.Add(new { ok = true, id, name = core.Db.GetFile(id)!.Name, replaced });
                }
                catch (UploadException e)
                {
                    results.Add(new { ok = false, name, error = e.Message });
                }
            }
            return Results.Ok(new { results, pending = core.PendingIds().Count });
        }).DisableAntiforgery();

        app.MapGet("/api/files/{id:long}", (long id) =>
            core.Db.GetFile(id) is { } row ? Results.Ok(core.FileDto(row)) : Fail(404, "No such file"));

        app.MapDelete("/api/files/{id:long}", (long id) =>
        {
            if (core.Db.GetFile(id) is null) return Fail(404, "No such file");
            core.DeleteFile(id);
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/files/mode", (JsonObject body) =>
        {
            var mode = body["mode"]?.ToString();
            if (!FileModes.IsValid(mode)) return Fail(400, "mode must be \"rule\" or \"reference\".");
            var ids = body["ids"]?.AsArray().Select(x => x!.GetValue<long>()).ToList() ?? [];
            return Results.Ok(new { ok = true, changed = core.Db.SetMode(ids, mode!) });
        });

        app.MapPost("/api/files/delete", (JsonObject body) =>
        {
            var ids = body["ids"]?.AsArray().Select(x => x!.GetValue<long>()).ToList() ?? [];
            foreach (var id in ids)
                if (core.Db.GetFile(id) is not null) core.DeleteFile(id);
            return new { ok = true, deleted = ids.Count };
        });

        app.MapGet("/api/files/{id:long}/chunks", (long id, int? offset, int? limit, bool? full) =>
        {
            var row = core.Db.GetFile(id);
            if (row is null) return Fail(404, "No such file");
            var all = core.Db.FileChunks(id);
            var start = Math.Max(0, offset ?? 0);
            var take = Math.Clamp(limit ?? 60, 1, 200);
            var whole = full == true;
            var items = all.Skip(start).Take(take).Select(c => new
            {
                id = c.Id,
                kind = c.Kind,
                page_from = c.PageFrom,
                page_to = c.PageTo,
                heading = c.Heading,
                has_image = c.Image.Length > 0,
                text = whole ? c.Text : TextTools.Clip(c.Text, 900),
                truncated = !whole && c.Text.Length > 900,
            });
            return Results.Ok(new { total = all.Count, items, file = core.FileDto(row) });
        });

        app.MapGet("/api/files/{id:long}/download", (long id) =>
        {
            var row = core.Db.GetFile(id);
            if (row is null) return Fail(404, "No such file");
            var path = core.FilePath(row);
            return File.Exists(path) ? Results.File(path, "application/octet-stream", Path.GetFileName(row.Name)) : Fail(404, "The original file is gone");
        });

        app.MapGet("/api/files/{id:long}/page/{page:int}", (long id, int page) =>
        {
            var row = core.Db.GetFile(id);
            if (row is null) return Fail(404, "No such file");
            try
            {
                var (data, mime) = core.PageImage(row, page);
                return Results.File(data, mime);
            }
            catch (KeyNotFoundException e) { return Fail(404, e.Message); }
            catch (Exception e) { return Fail(400, e.Message); }
        });

        app.MapGet("/api/chunks/{id:long}/image", (long id, HttpContext ctx) =>
        {
            var got = core.ChunkImage(id);
            if (got is null) return Fail(404, "No picture");
            ctx.Response.Headers.CacheControl = "private, max-age=3600";
            return Results.File(got.Value.Data, got.Value.Mime);
        });

        // -- rules: what the models receive without searching
        app.MapGet("/api/rules", (int? max_chars) =>
        {
            var rules = core.Rules(max_chars);
            return Results.Ok(RulesDto(rules));
        });

        // -- indexing
        app.MapPost("/api/index", (JsonObject? body) =>
        {
            var reread = body?["reread"]?.GetValue<bool>() ?? false;
            var ids = body?["ids"]?.AsArray().Select(x => x!.GetValue<long>()).ToList();
            var n = core.Worker.Enqueue(ids is { Count: > 0 } ? ids : core.PendingIds(), reread);
            return new { queued = n };
        });
        app.MapPost("/api/index/cancel", () =>
        {
            core.Worker.Cancel();
            return new { ok = true };
        });

        // -- search
        app.MapPost("/api/search", async (JsonObject body, CancellationToken ct) =>
        {
            var query = (body["query"]?.ToString() ?? "").Trim();
            if (query.Length == 0) return Fail(400, "Empty query");
            var limit = body["limit"] is { } l && int.TryParse(l.ToString(), out var n) ? n : 8;
            var file = body["file"]?.ToString();
            var kind = body["kind"]?.ToString();
            try
            {
                var hits = await core.Search.SearchAsync(query, Math.Clamp(limit, 1, 50), string.IsNullOrEmpty(file) ? null : file, string.IsNullOrEmpty(kind) ? null : kind, ct);
                return Results.Ok(new
                {
                    hits = hits.Select(h => new
                    {
                        chunk_id = h.ChunkId,
                        file_id = h.FileId,
                        file = h.File,
                        kind = h.Kind,
                        heading = h.Heading,
                        page_from = h.PageFrom,
                        page_to = h.PageTo,
                        has_image = h.Image.Length > 0,
                        score = Math.Round(h.Score, 4),
                        matched_by = h.Sources,
                        text = TextTools.Clip(h.Text, 1200),
                    }),
                });
            }
            catch (ModelException e)
            {
                return Fail(502, e.Message);
            }
        });

        // -- settings
        app.MapGet("/api/settings", () => core.Settings.PublicView());
        app.MapPut("/api/settings", (JsonObject patch) =>
        {
            try
            {
                core.Settings.Update(patch);
                return Results.Ok(core.Settings.PublicView());
            }
            catch (Exception e) when (e is ArgumentException or JsonException or InvalidOperationException)
            {
                return Fail(400, e.Message);
            }
        });
        app.MapPost("/api/settings/test", async (JsonObject body, CancellationToken ct) =>
        {
            const string NotReady = "Fill in the address and the model, and switch it on.";
            try
            {
                switch (body["target"]?.ToString())
                {
                    case "embeddings":
                    {
                        var emb = core.Embedder();
                        if (emb is null) return Results.Ok(new { ok = false, error = NotReady });
                        var v = await emb.EmbedDocumentsAsync(["connection test"], ct);
                        return Results.Ok(new { ok = true, detail = $"{v[0].Length} dimensions", dimensions = v[0].Length });
                    }
                    case "vision":
                    {
                        var vis = core.Vision();
                        if (vis is null) return Results.Ok(new { ok = false, error = NotReady });
                        var text = await vis.DescribeAsync(TestPicture(), "figure", ct);
                        return Results.Ok(new { ok = true, detail = TextTools.Clip(text, 200) });
                    }
                }
            }
            catch (ModelException e)
            {
                return Results.Ok(new { ok = false, error = e.Message });
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                return Results.Ok(new { ok = false, error = $"{e.GetType().Name}: {e.Message}" });
            }
            return Fail(400, "Unknown target");
        });

        app.MapPost("/api/key/rotate", () => new { key = core.Settings.RotateKey() });

        app.MapGet("/api/connect", (HttpContext ctx) =>
        {
            var baseUrl = Environment.GetEnvironmentVariable("EZRAG_PUBLIC_URL")?.TrimEnd('/')
                          ?? $"{ctx.Request.Scheme}://{ctx.Request.Host}";
            return new { mcp_url = baseUrl + "/mcp", base_url = baseUrl, key = core.Settings.Current.AccessKey };
        });
    }

    private static object RulesDto(RuleSet r) => new
    {
        version = r.Version,
        count = r.Count,
        truncated = r.Truncated,
        text = r.Text,
        chars = r.Chars,
        total_files = r.TotalFiles,
        not_shown = r.NotShown,
        not_indexed = r.NotIndexed,
        max_chars = RuleBook.DefaultMaxChars,
    };

    /// <summary>A small picture with text, used by the "test the vision model" button.</summary>
    private static byte[] TestPicture()
    {
        using var surface = SKSurface.Create(new SKImageInfo(320, 120));
        surface.Canvas.Clear(SKColors.White);
        using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
        using var font = new SKFont { Size = 24 };
        surface.Canvas.DrawText("EzRag TEST 42", 20, 65, SKTextAlign.Left, font, paint);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}

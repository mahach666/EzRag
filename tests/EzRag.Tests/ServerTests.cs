using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using EzRag.Server;
using EzRag.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace EzRag.Tests;

/// <summary>The real application on a real port, with fake model providers and a stand-in for docling-serve.</summary>
public sealed class ServerFixture : IAsyncLifetime
{
    private TempDir _dir = null!;
    private FakeDoclingServe _docling = null!;
    private WebApplication _app = null!;

    public EzRagCore Core { get; private set; } = null!;
    public string Url { get; private set; } = "";
    public const string Key = "testkey";

    public async Task InitializeAsync()
    {
        _dir = new TempDir();
        _docling = (await FakeDoclingServe.StartWithFixturesAsync())
            .Answer("original.docx", "technical_spec.docx").Answer("original.xlsx", "materials.xlsx");
        Core = TestCore.Create(_dir.Path, _docling.Url);
        _app = ServerApp.Build(["--urls", "http://127.0.0.1:0"], Core);
        await _app.StartAsync();
        Url = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/');
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        await _docling.DisposeAsync();
        _dir.Dispose();
    }

    public HttpClient Client(string? key = Key)
    {
        var http = new HttpClient { BaseAddress = new Uri(Url) };
        if (key is not null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return http;
    }

    public async Task UploadAsync(HttpClient http, params string[] corpusFiles)
    {
        using var form = new MultipartFormDataContent();
        foreach (var f in corpusFiles)
        {
            form.Add(new ByteArrayContent(await File.ReadAllBytesAsync(Paths.CorpusFile(f))), "files", Path.GetFileName(f));
            form.Add(new StringContent(f), "paths");
        }
        using var resp = await http.PostAsync("/api/files", form);
        resp.EnsureSuccessStatusCode();
    }

    public async Task IndexAndWaitAsync(HttpClient http)
    {
        (await http.PostAsync("/api/index", JsonContent.Create(new { }))).EnsureSuccessStatusCode();
        await TestCore.WaitIdleAsync(Core);
    }
}

public class ServerTests(ServerFixture fx) : IClassFixture<ServerFixture>
{
    [Fact]
    public async Task Another_websites_page_cannot_fetch_the_first_run_key()
    {
        using var anon = fx.Client(null);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/bootstrap");
        request.Headers.Add("Origin", "https://evil.example");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        var resp = await anon.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(ServerFixture.Key, body);
        Assert.Contains("EZRAG_TOKEN", body);
        // a plain client on the local address still gets the normal answer
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/api/bootstrap")).StatusCode);
    }

    [Fact]
    public async Task Health_page_and_static_files_are_open_everything_else_needs_the_key()
    {
        using var anon = fx.Client(null);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/healthz")).StatusCode);
        var page = await anon.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("text/html", page.Content.Headers.ContentType!.ToString());
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/static/app.js")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync("/static/nothing.js")).StatusCode);
        Assert.Contains("简体中文", await anon.GetStringAsync("/static/lang/languages.json"));
        Assert.Contains("Einstellungen", await anon.GetStringAsync("/static/lang/de.json"));
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync("/static/lang/xx.json")).StatusCode);

        foreach (var path in new[] { "/api/status", "/api/files", "/api/settings", "/api/connect" })
        {
            var resp = await anon.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            Assert.Contains("Bearer", resp.Headers.WwwAuthenticate.ToString());
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync("/mcp", JsonContent.Create(new { }))).StatusCode);
    }

    [Fact]
    public async Task The_key_is_accepted_as_bearer_header_x_access_key_or_query_and_a_wrong_key_is_not()
    {
        using var http = fx.Client(null);
        using var bearer = new HttpRequestMessage(HttpMethod.Get, "/api/status");
        bearer.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerFixture.Key);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(bearer)).StatusCode);
        using var header = new HttpRequestMessage(HttpMethod.Get, "/api/status");
        header.Headers.Add("X-Access-Key", ServerFixture.Key);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(header)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/status?key=" + ServerFixture.Key)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/status?key=wrong")).StatusCode);
        using var wrong = fx.Client("testke");
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrong.GetAsync("/api/status")).StatusCode);
    }

    [Fact]
    public async Task Status_describes_the_server_and_what_it_can_read()
    {
        using var http = fx.Client();
        var status = await http.GetFromJsonAsync<JsonObject>("/api/status");
        Assert.True(status!["semantic"]!.GetValue<bool>());
        Assert.True(status["vision"]!.GetValue<bool>());
        Assert.True(status["capabilities"]!["docling"]!.GetValue<bool>());
        Assert.Equal("fake-256", status["embedding_model"]!.GetValue<string>());
        Assert.NotNull(status["counts"]!["files"]);
    }

    [Fact]
    public async Task Upload_index_search_read_and_delete_over_rest()
    {
        using var http = fx.Client();
        await fx.UploadAsync(http, "text/notes.md", "office/technical_spec.docx", "text/prices_cp1251.csv");

        var files = await http.GetFromJsonAsync<JsonArray>("/api/files");
        Assert.Equal(3, files!.Count);
        Assert.Contains(files, f => f!["name"]!.GetValue<string>() == "office/technical_spec.docx" && f["kind"]!.GetValue<string>() == "document");
        var before = await http.GetFromJsonAsync<JsonObject>("/api/status");
        Assert.Equal(3, before!["pending"]!.GetValue<int>());

        await fx.IndexAndWaitAsync(http);
        files = await http.GetFromJsonAsync<JsonArray>("/api/files");
        Assert.All(files!, f => Assert.Equal("indexed", f!["status"]!.GetValue<string>()));

        // search
        var search = await (await http.PostAsJsonAsync("/api/search", new { query = "огнестойкость ГОСТ 30247.0-94", limit = 3 })).Content.ReadFromJsonAsync<JsonObject>();
        var top = search!["hits"]!.AsArray()[0]!;
        Assert.Equal("office/technical_spec.docx", top["file"]!.GetValue<string>());
        Assert.Contains("matched_by", top.AsObject().Select(kv => kv.Key));
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/api/search", new { query = "  " })).StatusCode);

        // chunks of one file, short and full
        var id = files!.First(f => f!["name"]!.GetValue<string>() == "office/technical_spec.docx")!["id"]!.GetValue<long>();
        var chunks = await http.GetFromJsonAsync<JsonObject>($"/api/files/{id}/chunks?limit=2");
        Assert.True(chunks!["total"]!.GetValue<int>() > 2);
        Assert.Equal(2, chunks["items"]!.AsArray().Count);
        var full = await http.GetFromJsonAsync<JsonObject>($"/api/files/{id}/chunks?full=true");
        Assert.All(full!["items"]!.AsArray(), c => Assert.False(c!["truncated"]!.GetValue<bool>()));

        // the picture behind a figure chunk, and the original file
        var figure = full["items"]!.AsArray().First(c => c!["kind"]!.GetValue<string>() == "figure")!;
        Assert.True(figure["has_image"]!.GetValue<bool>());
        var image = await http.GetAsync($"/api/chunks/{figure["id"]!.GetValue<long>()}/image");
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.StartsWith("image/", image.Content.Headers.ContentType!.MediaType);
        var download = await http.GetAsync($"/api/files/{id}/download");
        Assert.Equal((await File.ReadAllBytesAsync(Paths.CorpusFile("office/technical_spec.docx"))).Length, (await download.Content.ReadAsByteArrayAsync()).Length);
        Assert.Contains("technical_spec.docx", download.Content.Headers.ContentDisposition!.ToString());

        // delete one, then the rest
        Assert.Equal(HttpStatusCode.OK, (await http.DeleteAsync($"/api/files/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/files/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.DeleteAsync($"/api/files/{id}")).StatusCode);
        var rest = (await http.GetFromJsonAsync<JsonArray>("/api/files"))!.Select(f => f!["id"]!.GetValue<long>()).ToList();
        var deleted = await (await http.PostAsJsonAsync("/api/files/delete", new { ids = rest })).Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(2, deleted!["deleted"]!.GetValue<int>());
        Assert.Empty((await http.GetFromJsonAsync<JsonArray>("/api/files"))!);
    }

    [Fact]
    public async Task Upload_reports_each_file_and_survives_bad_names()
    {
        using var http = fx.Client();
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent("hello"u8.ToArray()), "files", "a.txt" },
            { new StringContent("Папка/привет.txt"), "paths" },
            { new ByteArrayContent([]), "files", "empty.txt" },
            { new StringContent("empty.txt"), "paths" },
            { new ByteArrayContent("x"u8.ToArray()), "files", "x.txt" },
            { new StringContent("../.."), "paths" },
        };
        var result = await (await http.PostAsync("/api/files", form)).Content.ReadFromJsonAsync<JsonObject>();
        var items = result!["results"]!.AsArray();
        Assert.True(items[0]!["ok"]!.GetValue<bool>());
        Assert.Equal("Папка/привет.txt", items[0]!["name"]!.GetValue<string>());
        Assert.False(items[1]!["ok"]!.GetValue<bool>());
        Assert.False(items[2]!["ok"]!.GetValue<bool>());
        await http.DeleteAsync($"/api/files/{items[0]!["id"]!.GetValue<long>()}");
    }

    [Fact]
    public async Task Settings_never_show_keys_and_locked_fields_stay_locked()
    {
        using var http = fx.Client();
        var view = await http.GetFromJsonAsync<JsonObject>("/api/settings");
        var text = view!.ToJsonString();
        Assert.DoesNotContain(ServerFixture.Key, text);
        Assert.Contains("embeddings.base_url", view["locked"]!.AsArray().Select(x => x!.GetValue<string>()));

        var put = await http.PutAsJsonAsync("/api/settings", new { auto_index = true, embeddings = new { base_url = "http://evil/v1", document_prefix = "d: " } });
        var after = await put.Content.ReadFromJsonAsync<JsonObject>();
        Assert.True(after!["auto_index"]!.GetValue<bool>());
        Assert.Equal("fake:", fx.Core.Settings.Current.Embeddings.BaseUrl);
        Assert.Equal("d: ", fx.Core.Settings.Current.Embeddings.DocumentPrefix);
        await http.PutAsJsonAsync("/api/settings", new { auto_index = false, embeddings = new { document_prefix = "" } });
    }

    [Fact]
    public async Task The_test_buttons_work_for_models_that_are_set_up()
    {
        using var http = fx.Client();
        var emb = await (await http.PostAsJsonAsync("/api/settings/test", new { target = "embeddings" })).Content.ReadFromJsonAsync<JsonObject>();
        Assert.True(emb!["ok"]!.GetValue<bool>());
        Assert.Contains("256", emb["detail"]!.GetValue<string>());
        var vis = await (await http.PostAsJsonAsync("/api/settings/test", new { target = "vision" })).Content.ReadFromJsonAsync<JsonObject>();
        Assert.True(vis!["ok"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/api/settings/test", new { target = "nonsense" })).StatusCode);
    }

    [Fact]
    public async Task Connect_gives_the_address_and_the_key_for_agents()
    {
        using var http = fx.Client();
        var connect = await http.GetFromJsonAsync<JsonObject>("/api/connect");
        Assert.Equal(fx.Url + "/mcp", connect!["mcp_url"]!.GetValue<string>());
        Assert.Equal(ServerFixture.Key, connect["key"]!.GetValue<string>());
    }

    [Fact]
    public async Task Pages_and_pictures_of_a_pdf_can_be_fetched_as_images()
    {
        using var http = fx.Client();
        await fx.UploadAsync(http, "pdf/standard_text.pdf");
        var id = (await http.GetFromJsonAsync<JsonArray>("/api/files"))!.First(f => f!["name"]!.GetValue<string>() == "pdf/standard_text.pdf")!["id"]!.GetValue<long>();
        var page = await http.GetAsync($"/api/files/{id}/page/1");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("image/jpeg", page.Content.Headers.ContentType!.MediaType);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync($"/api/files/{id}/page/99")).StatusCode);
        await http.DeleteAsync($"/api/files/{id}");
        await TestCore.WaitIdleAsync(fx.Core);
    }
}

public class McpTests(ServerFixture fx) : IClassFixture<ServerFixture>
{
    private async Task<McpClient> ConnectAsync(string? key = ServerFixture.Key)
    {
        var options = new HttpClientTransportOptions { Endpoint = new Uri(fx.Url + "/mcp"), TransportMode = HttpTransportMode.StreamableHttp };
        if (key is not null) options.AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + key };
        return await McpClient.CreateAsync(new HttpClientTransport(options));
    }

    private static string Text(CallToolResult r) => string.Join("\n", r.Content.OfType<TextContentBlock>().Select(t => t.Text));

    private async Task PrepareAsync()
    {
        using var http = fx.Client();
        var have = (await http.GetFromJsonAsync<JsonArray>("/api/files"))!.Select(f => f!["name"]!.GetValue<string>()).ToHashSet();
        var need = new[] { "office/technical_spec.docx", "text/notes.md", "pdf/standard_text.pdf" }.Where(n => !have.Contains(n)).ToArray();
        if (need.Length > 0) await fx.UploadAsync(http, need);
        await fx.IndexAndWaitAsync(http);
    }

    [Fact]
    public async Task An_agent_without_the_key_is_turned_away()
    {
        await Assert.ThrowsAnyAsync<Exception>(async () => await ConnectAsync(null));
        await Assert.ThrowsAnyAsync<Exception>(async () => await ConnectAsync("wrong"));
    }

    [Fact]
    public async Task The_read_only_tools_are_listed_with_descriptions()
    {
        await using var client = await ConnectAsync();
        var tools = await client.ListToolsAsync();
        var parameters = tools.ToDictionary(t => t.Name, t => t.JsonSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(["file", "page", "offset", "max_chars"], parameters["read_file"]);
        Assert.Equal(["chunk_id", "file", "page"], parameters["get_image"]);
        Assert.Equal(["query", "limit", "file", "kind"], parameters["search"]);
        Assert.Equal(["max_chars"], parameters["get_rules"]);
        Assert.Equal(["get_image", "get_rules", "list_files", "read_file", "search"], tools.Select(t => t.Name).Order().ToArray());
        Assert.All(tools, t => Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint));
        Assert.All(tools, t => Assert.False(string.IsNullOrWhiteSpace(t.Description)));
        Assert.Contains("Private document library", client.ServerInstructions);
        var search = tools.Single(t => t.Name == "search");
        Assert.Contains("query", search.JsonSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.True(search.ProtocolTool.Annotations?.ReadOnlyHint);
    }

    [Fact]
    public async Task Search_returns_file_page_and_text_for_the_agent_to_cite()
    {
        await PrepareAsync();
        await using var client = await ConnectAsync();
        var result = await client.CallToolAsync("search", new Dictionary<string, object?> { ["query"] = "ГОСТ Р 21.101-2020 основная надпись", ["limit"] = 3 });
        var text = Text(result);
        Assert.True(result.IsError != true, text);
        Assert.Contains("pdf/standard_text.pdf", text);
        Assert.Contains("p. 1", text);
        Assert.Contains("fragment(s)", text);

        var none = Text(await client.CallToolAsync("search", new Dictionary<string, object?> { ["query"] = "zzzzqqqq", ["file"] = "no-such-file" }));
        Assert.StartsWith("Nothing found", none);
    }

    [Fact]
    public async Task Read_file_pages_through_a_long_file_and_resolves_partial_names()
    {
        await PrepareAsync();
        if (fx.Core.Db.GetFileByName("long/story.txt") is null)
        {
            var story = string.Join("\n\n", Enumerable.Range(1, 40).Select(i => $"Абзац {i}. " + string.Concat(Enumerable.Repeat("Длинный текст для проверки чтения по частям. ", 8))));
            await fx.Core.SaveUploadAsync("long/story.txt", new MemoryStream(System.Text.Encoding.UTF8.GetBytes(story)));
            await TestCore.IndexAllAsync(fx.Core);
        }
        await using var client = await ConnectAsync();
        var first = Text(await client.CallToolAsync("read_file", new Dictionary<string, object?> { ["file"] = "story", ["max_chars"] = 600 }));
        Assert.InRange(first.Length, 500, 800); // max_chars is honoured (clamped to at least 500)
        Assert.Contains("more characters; continue with offset=", first);
        var offset = int.Parse(System.Text.RegularExpressions.Regex.Match(first, @"offset=(\d+)").Groups[1].Value);
        var next = Text(await client.CallToolAsync("read_file", new Dictionary<string, object?> { ["file"] = "long/story.txt", ["offset"] = offset, ["max_chars"] = 600 }));
        Assert.NotEqual(first, next);

        var page = Text(await client.CallToolAsync("read_file", new Dictionary<string, object?> { ["file"] = "standard_text.pdf", ["page"] = 1 }));
        Assert.Contains("[text, p. 1]", page);
        Assert.Contains("No text on that page.", Text(await client.CallToolAsync("read_file", new Dictionary<string, object?> { ["file"] = "standard_text.pdf", ["page"] = 77 })));
    }

    [Fact]
    public async Task Tool_errors_are_returned_as_errors_with_a_helpful_message()
    {
        await PrepareAsync();
        await using var client = await ConnectAsync();
        var missing = await client.CallToolAsync("read_file", new Dictionary<string, object?> { ["file"] = "nope.pdf" });
        Assert.True(missing.IsError);
        Assert.Contains("No such file", Text(missing));
        var many = await client.CallToolAsync("read_file", new Dictionary<string, object?> { ["file"] = "." });
        Assert.True(many.IsError);
        Assert.Contains("Several files match", Text(many));
        var noArgs = await client.CallToolAsync("get_image", new Dictionary<string, object?>());
        Assert.True(noArgs.IsError);
        Assert.Contains("chunk_id", Text(noArgs));
    }

    [Fact]
    public async Task List_files_shows_status_and_fragment_counts()
    {
        await PrepareAsync();
        await using var client = await ConnectAsync();
        var text = Text(await client.CallToolAsync("list_files", new Dictionary<string, object?> { ["contains"] = "NOTES" }));
        Assert.Contains("text/notes.md (indexed", text);
        Assert.DoesNotContain("technical_spec", text);
        Assert.Equal("No files match.", Text(await client.CallToolAsync("list_files", new Dictionary<string, object?> { ["contains"] = "zzzz" })));
    }

    [Fact]
    public async Task Get_image_returns_a_real_picture_for_a_figure_hit_and_for_a_pdf_page()
    {
        await PrepareAsync();
        await using var client = await ConnectAsync();
        var figure = fx.Core.Db.ListFiles().SelectMany(f => fx.Core.Db.FileChunks(f.Id)).First(c => c.Kind == "figure" && c.Image.Length > 0);
        var byChunk = await client.CallToolAsync("get_image", new Dictionary<string, object?> { ["chunk_id"] = figure.Id });
        Assert.True(byChunk.IsError != true, Text(byChunk));
        var image = Assert.Single(byChunk.Content.OfType<ImageContentBlock>());
        Assert.Equal("image/jpeg", image.MimeType);
        Assert.True(image.DecodedData.Length > 500);
        Assert.True(image.DecodedData.Span[..2].SequenceEqual(new byte[] { 0xFF, 0xD8 }));

        var byPage = await client.CallToolAsync("get_image", new Dictionary<string, object?> { ["file"] = "standard_text", ["page"] = 1 });
        Assert.True(byPage.IsError != true, Text(byPage));
        Assert.Single(byPage.Content.OfType<ImageContentBlock>());
    }
}

public class BootstrapGuardTests
{
    [Theory]
    [InlineData("localhost", "localhost:8765", "", "", true)]
    [InlineData("127.0.0.1", "127.0.0.1:8765", "", "same-origin", true)]
    [InlineData("127.0.0.1", "127.0.0.1:8765", "http://127.0.0.1:8765", "same-origin", true)]
    [InlineData("::1", "[::1]:8765", "", "none", true)]
    [InlineData("192.168.1.20", "192.168.1.20:8765", "", "", true)]
    [InlineData("10.0.0.5", "10.0.0.5:8765", "", "", true)]
    [InlineData("ezrag", "ezrag:8765", "", "", true)]
    [InlineData("nas.local", "nas.local:8765", "", "", true)]
    // another site's page asks the local server for the key
    [InlineData("127.0.0.1", "127.0.0.1:8765", "https://evil.example", "cross-site", false)]
    [InlineData("127.0.0.1", "127.0.0.1:8765", "", "cross-site", false)]
    [InlineData("127.0.0.1", "127.0.0.1:8765", "https://evil.example", "", false)]
    [InlineData("127.0.0.1", "127.0.0.1:8765", "", "same-site", false)]
    // DNS rebinding: the name belongs to the attacker, the address behind it is local
    [InlineData("attacker.example.com", "attacker.example.com:8765", "http://attacker.example.com:8765", "same-origin", false)]
    // a public address or domain: use EZRAG_TOKEN instead
    [InlineData("203.0.113.9", "203.0.113.9:8765", "", "", false)]
    public void The_first_run_key_is_only_shown_to_a_browser_on_a_local_address(string host, string authority, string origin, string fetchSite, bool allowed) =>
        Assert.Equal(allowed, ServerApp.BootstrapAllowed(host, authority, origin, fetchSite, null));

    [Fact]
    public void A_configured_public_address_is_trusted()
    {
        Assert.True(ServerApp.BootstrapAllowed("docs.example.com", "docs.example.com", "", "same-origin", "https://docs.example.com"));
        Assert.False(ServerApp.BootstrapAllowed("other.example.com", "other.example.com", "", "same-origin", "https://docs.example.com"));
    }
}

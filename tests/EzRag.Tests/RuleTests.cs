using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using EzRag.Rules;
using EzRag.Storage;
using EzRag.Tests.Support;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace EzRag.Tests;

/// <summary>Documents marked as rules: stored mode, the text the models get, its limit, and how it reaches MCP and REST clients.</summary>
public sealed class RuleBookTests
{
    private static async Task<long> AddAsync(EzRagCore core, string name, string text, string? mode = null)
    {
        var (id, _) = await core.SaveUploadAsync(name, new MemoryStream(Encoding.UTF8.GetBytes(text)), mode: mode);
        return id;
    }

    [Fact]
    public async Task Files_are_reference_documents_until_marked_and_nothing_is_a_rule_by_default()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path);
        var id = await TestCore.UploadAsync(core, "text/notes.md");
        Assert.Equal("reference", core.Db.GetFile(id)!.Mode);
        await TestCore.IndexAllAsync(core);

        var none = core.Rules();
        Assert.Equal("No rules are set.", none.Text);
        Assert.Equal(0, none.Count);
        Assert.False(none.Truncated);
        Assert.Matches("^[0-9a-f]{8}$", none.Version);
    }

    [Fact]
    public async Task A_rule_file_is_delivered_whole_with_its_headings_and_stays_searchable()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path);
        var notes = await TestCore.UploadAsync(core, "text/notes.md");
        await TestCore.UploadAsync(core, "text/instruction.txt");
        await TestCore.IndexAllAsync(core);
        core.Db.SetMode([notes], "rule");

        var rules = core.Rules();
        Assert.Equal(1, rules.Count);
        Assert.Equal(1, rules.TotalFiles);
        Assert.False(rules.Truncated);
        Assert.StartsWith(RuleBook.Preamble, rules.Text);
        Assert.Contains("## text/notes.md", rules.Text);
        Assert.Contains("### Заметки по объекту", rules.Text);
        Assert.Contains("#### Лифты", rules.Text);
        Assert.Contains("Лифты проверяются раз в год.", rules.Text);
        Assert.Contains("заказать бетон класса B30", rules.Text);
        // only the rule file, not the reference one
        Assert.DoesNotContain("text/instruction.txt", rules.Text);
        Assert.Equal(rules.Text.Length, rules.Chars);

        // still found by search
        Assert.Contains(core.Db.FileChunks(notes), c => c.Text.Contains("Лифты"));
        var hits = await core.Search.SearchAsync("Лифты проверяются", 5, null, null, CancellationToken.None);
        Assert.Contains(hits, h => h.File == "text/notes.md");

        // the version follows the text
        var before = rules.Version;
        Assert.Equal(before, core.Rules().Version);
        core.Db.SetMode([notes], "reference");
        Assert.NotEqual(before, core.Rules().Version);
    }

    [Fact]
    public async Task Rule_files_come_in_name_order_and_a_file_that_does_not_fit_is_named_at_the_end()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path);
        await AddAsync(core, "rules/02-small.txt", "Do not use yellow remarks.", "rule");
        await AddAsync(core, "rules/01-big.txt", string.Join("\n\n", Enumerable.Range(1, 60).Select(i => $"Rule paragraph {i}: " + new string('x', 80))), "rule");
        await AddAsync(core, "rules/03-small.txt", "Answer in Russian.", "rule");
        await TestCore.IndexAllAsync(core);

        var all = core.Rules();
        Assert.Equal(3, all.Count);
        Assert.True(all.Text.IndexOf("## rules/01-big.txt", StringComparison.Ordinal) < all.Text.IndexOf("## rules/02-small.txt", StringComparison.Ordinal));
        Assert.True(all.Text.IndexOf("## rules/02-small.txt", StringComparison.Ordinal) < all.Text.IndexOf("## rules/03-small.txt", StringComparison.Ordinal));

        // the big file (about 5.4 KB) does not fit in 1000 characters; the small ones after it still do
        var cut = core.Rules(1000);
        Assert.True(cut.Truncated);
        Assert.Equal(2, cut.Count);
        Assert.Equal(3, cut.TotalFiles);
        Assert.Equal(["rules/01-big.txt"], cut.NotShown);
        Assert.Contains("Do not use yellow remarks.", cut.Text);
        Assert.Contains("Answer in Russian.", cut.Text);
        Assert.DoesNotContain("Rule paragraph 1:", cut.Text);
        Assert.EndsWith("1 more rule file not shown: rules/01-big.txt; use search/read_file", cut.Text);
        Assert.InRange(cut.Chars, 1, 1000);
    }

    [Fact]
    public async Task A_rule_file_that_is_not_indexed_yet_is_reported_and_not_delivered()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path);
        await AddAsync(core, "rules/new.txt", "Never delete files.", "rule");

        var rules = core.Rules();
        Assert.Equal("No rules are set.", rules.Text);
        Assert.Equal(["rules/new.txt"], rules.NotIndexed);
        Assert.Empty(RuleBook.RuleFileNames(core.Db));

        await TestCore.IndexAllAsync(core);
        Assert.Contains("Never delete files.", core.Rules().Text);
        Assert.Empty(core.Rules().NotIndexed);
        Assert.Equal(["rules/new.txt"], RuleBook.RuleFileNames(core.Db));
    }

    [Fact]
    public async Task A_new_version_of_a_file_keeps_its_mode_unless_the_upload_says_otherwise()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path);
        var id = await AddAsync(core, "rules/style.txt", "Version one.", "rule");
        Assert.Equal("rule", core.Db.GetFile(id)!.Mode);

        var (id2, replaced) = await core.SaveUploadAsync("rules/style.txt", new MemoryStream(Encoding.UTF8.GetBytes("Version two.")));
        Assert.True(replaced);
        Assert.Equal("rule", core.Db.GetFile(id2)!.Mode);

        var (id3, _) = await core.SaveUploadAsync("rules/style.txt", new MemoryStream(Encoding.UTF8.GetBytes("Version three.")), mode: "reference");
        Assert.Equal("reference", core.Db.GetFile(id3)!.Mode);

        // the same content again, only the mode changes
        var (id4, again) = await core.SaveUploadAsync("rules/style.txt", new MemoryStream(Encoding.UTF8.GetBytes("Version three.")), mode: "rule");
        Assert.False(again);
        Assert.Equal(id3, id4);
        Assert.Equal("rule", core.Db.GetFile(id4)!.Mode);

        var bad = await Assert.ThrowsAsync<UploadException>(() => core.SaveUploadAsync("x.txt", new MemoryStream([1, 2, 3]), mode: "always"));
        Assert.Contains("mode", bad.Message);
    }

    [Fact]
    public async Task A_library_made_before_modes_existed_opens_with_every_file_as_reference()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "old.db");
        using (var old = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            old.Open();
            using var cmd = old.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE files(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL UNIQUE, ext TEXT NOT NULL DEFAULT '',
                  size INTEGER NOT NULL DEFAULT 0, sha256 TEXT NOT NULL DEFAULT '', status TEXT NOT NULL DEFAULT 'uploaded',
                  stage TEXT NOT NULL DEFAULT '', error TEXT NOT NULL DEFAULT '', warnings TEXT NOT NULL DEFAULT '[]',
                  parser TEXT NOT NULL DEFAULT '', pages INTEGER NOT NULL DEFAULT 0, chunk_count INTEGER NOT NULL DEFAULT 0,
                  figure_count INTEGER NOT NULL DEFAULT 0, added_at REAL NOT NULL, indexed_at REAL);
                INSERT INTO files(name, added_at) VALUES('old.txt', 1.0);
                """;
            cmd.ExecuteNonQuery();
        }
        using var db = new Database(path);
        Assert.Equal("reference", db.GetFileByName("old.txt")!.Mode);
        Assert.Equal(1, db.SetMode([db.GetFileByName("old.txt")!.Id], "rule"));
        Assert.Equal("rule", db.GetFileByName("old.txt")!.Mode);
        using var again = new Database(path); // opening twice must not fail on the existing column
        Assert.Equal("rule", again.GetFileByName("old.txt")!.Mode);
    }
}

/// <summary>The rules over the real server: REST, the MCP tool, the resource, and the notice in the MCP instructions.</summary>
public sealed class RuleServerTests(ServerFixture fx) : IClassFixture<ServerFixture>
{
    private async Task<McpClient> ConnectAsync()
    {
        var options = new HttpClientTransportOptions
        {
            Endpoint = new Uri(fx.Url + "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + ServerFixture.Key },
        };
        return await McpClient.CreateAsync(new HttpClientTransport(options));
    }

    private static string Text(CallToolResult r) => string.Join("\n", r.Content.OfType<TextContentBlock>().Select(t => t.Text));

    private async Task<long> PrepareAsync(HttpClient http)
    {
        // every test starts with no rules
        fx.Core.Db.SetMode(fx.Core.Db.ListFiles().Select(f => f.Id), "reference");
        if (fx.Core.Db.GetFileByName("text/notes.md") is null) await fx.UploadAsync(http, "text/notes.md");
        await fx.IndexAndWaitAsync(http);
        return fx.Core.Db.GetFileByName("text/notes.md")!.Id;
    }

    [Fact]
    public async Task Rules_need_the_access_key_and_read_none_when_nothing_is_marked()
    {
        using var http = fx.Client();
        await PrepareAsync(http);
        using var anon = fx.Client(null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/rules")).StatusCode);

        var none = (await http.GetFromJsonAsync<JsonObject>("/api/rules"))!;
        Assert.Equal("No rules are set.", none["text"]!.GetValue<string>());
        Assert.Equal(0, none["count"]!.GetValue<int>());
        Assert.False(none["truncated"]!.GetValue<bool>());
        Assert.Matches("^[0-9a-f]{8}$", none["version"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_mode_is_set_over_rest_and_shows_in_the_file_list()
    {
        using var http = fx.Client();
        var id = await PrepareAsync(http);

        var files = (await http.GetFromJsonAsync<JsonArray>("/api/files"))!;
        Assert.All(files, f => Assert.Equal("reference", f!["mode"]!.GetValue<string>()));

        var bad = await http.PostAsJsonAsync("/api/files/mode", new { ids = new[] { id }, mode = "always" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/api/files/mode", new { ids = new[] { id } })).StatusCode);

        var ok = (await (await http.PostAsJsonAsync("/api/files/mode", new { ids = new[] { id, 99999L }, mode = "rule" })).Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(1, ok["changed"]!.GetValue<int>());
        var again = (await (await http.PostAsJsonAsync("/api/files/mode", new { ids = new[] { id }, mode = "rule" })).Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal(0, again["changed"]!.GetValue<int>());
        Assert.Equal("rule", (await http.GetFromJsonAsync<JsonObject>("/api/files/" + id))!["mode"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_upload_can_set_the_mode_and_a_wrong_mode_is_refused()
    {
        using var http = fx.Client();
        await PrepareAsync(http);
        async Task<HttpResponseMessage> Post(string? mode)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("Always answer politely.")), "files", "polite.txt");
            form.Add(new StringContent("rules/polite.txt"), "paths");
            if (mode is not null) form.Add(new StringContent(mode), "mode");
            return await http.PostAsync("/api/files", form);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("always")).StatusCode);
        Assert.Null(fx.Core.Db.GetFileByName("rules/polite.txt"));
        (await Post("rule")).EnsureSuccessStatusCode();
        Assert.Equal("rule", fx.Core.Db.GetFileByName("rules/polite.txt")!.Mode);
        fx.Core.DeleteFile(fx.Core.Db.GetFileByName("rules/polite.txt")!.Id);
    }

    [Fact]
    public async Task Rest_and_the_mcp_tool_give_the_same_text_and_the_resource_too()
    {
        using var http = fx.Client();
        var id = await PrepareAsync(http);
        fx.Core.Db.SetMode([id], "rule");

        var rest = (await http.GetFromJsonAsync<JsonObject>("/api/rules"))!;
        Assert.Equal(1, rest["count"]!.GetValue<int>());
        Assert.False(rest["truncated"]!.GetValue<bool>());
        var text = rest["text"]!.GetValue<string>();
        Assert.Contains("## text/notes.md", text);
        Assert.Contains("Лифты проверяются раз в год.", text);
        Assert.Equal(text.Length, rest["chars"]!.GetValue<int>());

        await using var client = await ConnectAsync();
        var viaTool = Text(await client.CallToolAsync("get_rules", new Dictionary<string, object?>()));
        Assert.Equal(text, viaTool);

        var resources = await client.ListResourcesAsync();
        Assert.Contains(resources, r => r.Uri == "ezrag://rules");
        var read = await client.ReadResourceAsync("ezrag://rules");
        Assert.Equal(text, read.Contents.OfType<TextResourceContents>().Single().Text);

        // the limit is honoured and a text that does not fit says so
        var small = (await http.GetFromJsonAsync<JsonObject>("/api/rules?max_chars=1000"))!;
        Assert.Equal(1, small["count"]!.GetValue<int>()); // the notes file is small enough for 1000
        var tiny = Text(await client.CallToolAsync("get_rules", new Dictionary<string, object?> { ["max_chars"] = 1 }));
        Assert.Equal(text, tiny); // clamped to 1000 characters at least
    }

    [Fact]
    public async Task The_instructions_point_to_get_rules_only_when_there_are_rules()
    {
        using var http = fx.Client();
        var id = await PrepareAsync(http);

        await using (var before = await ConnectAsync())
        {
            Assert.Contains("Private document library", before.ServerInstructions);
            Assert.Contains("primary source", before.ServerInstructions);
            Assert.DoesNotContain("get_rules", before.ServerInstructions);
        }

        fx.Core.Db.SetMode([id], "rule");
        await using var after = await ConnectAsync();
        var instructions = after.ServerInstructions!;
        Assert.StartsWith("This library has standing rules (text/notes.md).", instructions);
        Assert.Contains("call `get_rules`", instructions);
        Assert.Contains("binding", instructions);
        Assert.Contains("every action and every answer", instructions);
        Assert.Contains("Private document library", instructions);
        // the rules themselves are not copied into the instructions
        Assert.DoesNotContain("Лифты проверяются", instructions);
    }
}

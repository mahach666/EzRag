using EzRag.Extract;
using EzRag.Indexing;
using System.Text.Json.Nodes;
using EzRag.Tests.Support;

namespace EzRag.Tests;

public class IndexingTests
{
    /// <summary>A Docling answer for a document with these pages and no text at all (what a scan looks like without OCR).</summary>
    private static JsonNode EmptyDoclingDocument(int pages)
    {
        var p = string.Join(",", Enumerable.Range(1, pages).Select(i => $"\"{i}\":{{\"page_no\":{i},\"size\":{{\"width\":595,\"height\":842}}}}"));
        return JsonNode.Parse($"{{\"schema_name\":\"DoclingDocument\",\"body\":{{\"children\":[]}},\"texts\":[],\"tables\":[],\"pictures\":[],\"groups\":[],\"pages\":{{{p}}}}}")!;
    }

    [Fact]
    public async Task Plain_files_are_indexed_and_found_with_page_free_hits()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path);
        await TestCore.UploadAsync(core, "text/notes.md");
        await TestCore.UploadAsync(core, "text/instruction.txt");
        await TestCore.UploadAsync(core, "code/RebarCalculator.cs");
        await TestCore.IndexAllAsync(core);

        Assert.All(core.Db.ListFiles(), f => Assert.Equal("indexed", f.Status));
        Assert.Empty(core.PendingIds());
        var hits = await core.Search.SearchAsync("лифты проверяются раз в год");
        Assert.Equal("text/notes.md", hits[0].File);
        var code = await core.Search.SearchAsync("расчёт массы арматуры", kind: "code");
        Assert.Equal("code/RebarCalculator.cs", code[0].File);
    }

    [Fact]
    public async Task Warnings_explain_what_was_missing_and_are_stored_with_the_file()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path, fakeModels: false);
        var id = await TestCore.UploadAsync(core, "text/instruction.txt");
        await TestCore.IndexAllAsync(core);
        var row = core.Db.GetFile(id)!;
        Assert.Equal("indexed", row.Status);
        Assert.Contains("no_embeddings", row.Warnings);
    }

    [Fact]
    public async Task A_second_index_run_reuses_the_cached_reading_unless_forced()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path);
        var id = await TestCore.UploadAsync(core, "text/instruction.txt");
        await TestCore.IndexAllAsync(core);
        var original = core.FilePath(core.Db.GetFile(id)!);
        File.Delete(original); // the cache must be enough for a plain re-index

        core.Worker.Enqueue([id]);
        await TestCore.WaitIdleAsync(core);
        Assert.Equal("indexed", core.Db.GetFile(id)!.Status);

        core.Worker.Enqueue([id], forceReread: true);
        await TestCore.WaitIdleAsync(core);
        Assert.Equal("error", core.Db.GetFile(id)!.Status); // a forced re-read needs the original again
    }

    [Fact]
    public async Task Uploading_the_same_name_replaces_the_file_and_the_same_content_changes_nothing()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path);
        var (id, _) = await core.SaveUploadAsync("Нормы/правила.txt", new MemoryStream("Первая версия про бетон."u8.ToArray()));
        await TestCore.IndexAllAsync(core);
        Assert.Single(await core.Search.SearchAsync("бетон", file: "правила"));

        var same = await core.SaveUploadAsync("Нормы/правила.txt", new MemoryStream("Первая версия про бетон."u8.ToArray()));
        Assert.Equal((id, false), same);
        Assert.Equal("indexed", core.Db.GetFile(id)!.Status);

        var (newId, replaced) = await core.SaveUploadAsync("Нормы\\правила.txt", new MemoryStream("Вторая версия про арматуру."u8.ToArray()));
        Assert.True(replaced);
        Assert.NotEqual(id, newId);
        Assert.Single(core.Db.ListFiles());
        Assert.False(Directory.Exists(Path.Combine(core.FilesDir, id.ToString())));
        await TestCore.IndexAllAsync(core);
        Assert.DoesNotContain(await core.Search.SearchAsync("бетон"), h => h.Text.Contains("Первая"));
        Assert.Single(await core.Search.SearchAsync("арматура"));
    }

    [Fact]
    public async Task Deleting_a_file_removes_everything_it_left_behind()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path);
        var id = await TestCore.UploadAsync(core, "text/instruction.txt");
        await TestCore.IndexAllAsync(core);
        Assert.True(Directory.Exists(core.DerivedPath(id)));
        core.DeleteFile(id);
        Assert.False(Directory.Exists(core.DerivedPath(id)));
        Assert.False(Directory.Exists(Path.Combine(core.FilesDir, id.ToString())));
        Assert.Empty(await core.Search.SearchAsync("привязь"));
    }

    [Fact]
    public async Task Upload_rules_names_empty_files_and_size_limit()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path, env: new() { ["EZRAG_MAX_UPLOAD_MB"] = "1" });
        await Assert.ThrowsAsync<UploadException>(() => core.SaveUploadAsync("a.txt", new MemoryStream([])));
        await Assert.ThrowsAsync<UploadException>(() => core.SaveUploadAsync("a.txt", new MemoryStream(new byte[2 * 1024 * 1024])));
        await Assert.ThrowsAsync<UploadException>(() => core.SaveUploadAsync("../..", new MemoryStream([1])));
        Assert.Empty(Directory.GetFiles(core.FilesDir, ".upload-*")); // no temporary leftovers

        Assert.Equal("a/b/c.txt", EzRagCore.CleanName("..\\a/./b//c.txt"));
        Assert.Equal("C_.txt".Length, EzRagCore.CleanName("C:\\..\\C?.txt").Length);
        Assert.DoesNotContain("..", EzRagCore.CleanName("a/../../etc/passwd"));
        Assert.True(EzRagCore.CleanName(new string('x', 400) + ".pdf").Length <= 240);
        Assert.EndsWith(".pdf", EzRagCore.CleanName(new string('x', 400) + ".pdf"));
    }

    [Fact]
    public async Task Unsupported_and_broken_files_get_a_status_and_a_message_but_do_not_stop_the_queue()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path);
        var (bad, _) = await core.SaveUploadAsync("data.bin", new MemoryStream([0, 1, 2, 0, 0, 3, 255, 0]));
        var (broken, _) = await core.SaveUploadAsync("broken.pdf", new MemoryStream("not a pdf"u8.ToArray()));
        var good = await TestCore.UploadAsync(core, "text/instruction.txt");
        await TestCore.IndexAllAsync(core);
        Assert.Equal("unsupported", core.Db.GetFile(bad)!.Status);
        Assert.NotEmpty(core.Db.GetFile(bad)!.Error);
        Assert.Equal("error", core.Db.GetFile(broken)!.Status);
        Assert.Equal("indexed", core.Db.GetFile(good)!.Status);
        Assert.Single(core.PendingIds()); // a file that failed is offered again on the next "index"; an unsupported one is not
    }

    [Fact]
    public async Task Cancel_leaves_no_file_stuck_in_the_queue()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path);
        for (var i = 0; i < 12; i++)
            await core.SaveUploadAsync($"f{i}.txt", new MemoryStream(System.Text.Encoding.UTF8.GetBytes($"Файл номер {i}. " + string.Concat(Enumerable.Repeat("текст ", 400)))));
        core.Worker.Enqueue(core.PendingIds());
        core.Worker.Cancel();
        await TestCore.WaitIdleAsync(core);
        Assert.All(core.Db.ListFiles(), f => Assert.Contains(f.Status, new[] { "indexed", "uploaded" }));
        // and the queue works again afterwards
        core.Worker.Enqueue(core.PendingIds());
        await TestCore.WaitIdleAsync(core);
        Assert.All(core.Db.ListFiles(), f => Assert.Equal("indexed", f.Status));
    }

    [Fact]
    public async Task Semantic_search_switches_on_later_and_old_files_are_embedded_without_new_upload()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path, fakeModels: false);
        var id = await TestCore.UploadAsync(core, "text/instruction.txt");
        await TestCore.IndexAllAsync(core);
        Assert.Empty(core.PendingIds());
        Assert.DoesNotContain("meaning", (await core.Search.SearchAsync("привязь"))[0].Sources);

        core.Settings.Update(JsonNode.Parse("""{"embeddings":{"enabled":true,"base_url":"fake:","model":"fake"}}""")!.AsObject());
        Assert.Equal([id], core.PendingIds()); // indexed, but without vectors of the current model
        await TestCore.IndexAllAsync(core);
        Assert.Empty(core.PendingIds());
        Assert.Contains("meaning", (await core.Search.SearchAsync("привязь"))[0].Sources);
    }

    [Fact]
    public async Task Pictures_in_documents_are_described_by_the_vision_model_and_stay_retrievable()
    {
        await using var serve = (await FakeDoclingServe.StartWithFixturesAsync()).Answer("original.docx", "technical_spec.docx");
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path, serve.Url);
        var id = await TestCore.UploadAsync(core, "office/technical_spec.docx");
        await TestCore.IndexAllAsync(core);
        var row = core.Db.GetFile(id)!;
        Assert.Equal("indexed", row.Status);
        Assert.True(row.FigureCount > 0);
        var figure = core.Db.FileChunks(id).First(c => c.Kind == "figure");
        Assert.Contains("Test description", figure.Text);
        var image = core.ChunkImage(figure.Id);
        Assert.NotNull(image);
        Assert.True(image!.Value.Data.Length > 100);
    }

    [Fact]
    public async Task Without_a_vision_model_pictures_are_kept_but_the_file_says_so()
    {
        await using var serve = (await FakeDoclingServe.StartWithFixturesAsync()).Answer("original.docx", "technical_spec.docx");
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path, serve.Url, fakeModels: false);
        var id = await TestCore.UploadAsync(core, "office/technical_spec.docx");
        await TestCore.IndexAllAsync(core);
        var row = core.Db.GetFile(id)!;
        Assert.Equal("indexed", row.Status);
        Assert.Contains("figures_not_described", row.Warnings);
        // the picture is not lost: it has a chunk with its picture, so a search finds it and get_image can show it
        var figure = core.Db.FileChunks(id).First(c => c.Kind == "figure");
        Assert.Contains("not described", figure.Text);
        Assert.Contains("technical_spec.docx", figure.Text);
        Assert.NotNull(core.ChunkImage(figure.Id));
    }

    [Fact]
    public void An_undescribed_picture_is_named_by_its_file_and_the_text_before_it_but_a_logo_and_a_crowd_are_not()
    {
        Block Pic(string image) => new() { Type = BlockType.Figure, Text = "", Page = 1, Image = image };
        var blocks = new List<Block>
        {
            Block.Of(BlockType.Heading, "Month-end close", null, 1),
            Block.Of(BlockType.Text, "The closing code is in the screenshot below.", null),
            Pic("figures/shot.png"),
            Pic("figures/logo.png"),
            Pic(""),
            new() { Type = BlockType.Figure, Text = "Already described", Image = "figures/ok.png" },
        };
        Indexer.NameUndescribedPictures(blocks, "guide.docx", image => image.Contains("logo") ? (32, 32) : (900, 500));
        Assert.Contains("guide.docx", blocks[2].Text);
        Assert.Contains("screenshot below", blocks[2].Text);
        Assert.Equal("true", blocks[2].Meta["undescribed"]);
        Assert.Equal("", blocks[3].Text);
        Assert.Equal("", blocks[4].Text);
        Assert.Equal("Already described", blocks[5].Text);

        var many = Enumerable.Range(0, 60).Select(i => Pic($"figures/{i}.png")).ToList();
        Indexer.NameUndescribedPictures(many, "deck.pptx", _ => (800, 600));
        Assert.Equal(40, many.Count(b => b.Text.Length > 0));
    }

    [Fact]
    public async Task Files_indexed_by_an_older_revision_are_listed_once_and_a_new_library_is_just_marked()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path);
        Assert.Empty(core.FilesNeedingNewRevision()); // empty library: nothing to do
        Assert.Equal(Indexer.Revision, core.Db.Revision);

        var id = await TestCore.UploadAsync(core, "text/instruction.txt");
        await TestCore.IndexAllAsync(core);
        Assert.Empty(core.FilesNeedingNewRevision()); // already current

        core.Db.Revision = Indexer.Revision - 1; // what a library made by the previous version looks like
        Assert.Equal([id], core.FilesNeedingNewRevision());
        Assert.Empty(core.FilesNeedingNewRevision());
        core.Worker.Enqueue([id]);
        await TestCore.WaitIdleAsync(core);
        Assert.Equal("indexed", core.Db.GetFile(id)!.Status);
    }

    [Fact]
    public async Task Scanned_pdf_pages_without_text_become_page_pictures_read_by_the_vision_model()
    {
        var serve = new FakeDoclingServe(new() { ["original.pdf"] = EmptyDoclingDocument(2) });
        await serve.StartAsync();
        await using var _ = serve;
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path, serve.Url);
        var id = await TestCore.UploadAsync(core, "pdf/scan_2pages.pdf");
        await TestCore.IndexAllAsync(core);
        Assert.Equal("indexed", core.Db.GetFile(id)!.Status);
        var pages = core.Db.FileChunks(id).Where(c => c.Kind == "page").ToList();
        Assert.Equal([1, 2], pages.Select(c => c.PageFrom!.Value).ToArray());
        Assert.All(pages, p => Assert.NotNull(core.ChunkImage(p.Id)));
    }

    [Fact]
    public async Task Scanned_pdf_without_vision_or_text_explains_how_to_fix_it()
    {
        var serve = new FakeDoclingServe(new() { ["original.pdf"] = EmptyDoclingDocument(2) });
        await serve.StartAsync();
        await using var _ = serve;
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path, serve.Url, fakeModels: false);
        var id = await TestCore.UploadAsync(core, "pdf/scan_2pages.pdf");
        await TestCore.IndexAllAsync(core);
        var row = core.Db.GetFile(id)!;
        Assert.Equal("error", row.Status);
        Assert.Contains("vision model", row.Error);
    }

    [Fact]
    public async Task A_vision_model_that_fails_is_reported_and_the_text_is_still_indexed()
    {
        await using var serve = (await FakeDoclingServe.StartWithFixturesAsync()).Answer("original.docx", "technical_spec.docx");
        using var dir = new TempDir();
        // a vision endpoint that answers 500 to everything
        using var broken = new BrokenModelServer();
        await broken.StartAsync();
        using var core = TestCore.Create(dir.Path, serve.Url, fakeModels: false,
            env: new() { ["EZRAG_VISION_URL"] = broken.Url + "/v1", ["EZRAG_VISION_MODEL"] = "x" });
        var id = await TestCore.UploadAsync(core, "office/technical_spec.docx");
        await TestCore.IndexAllAsync(core);
        var row = core.Db.GetFile(id)!;
        Assert.Equal("indexed", row.Status);
        Assert.Contains("vision_problem", row.Warnings);
        Assert.Contains(core.Db.FileChunks(id), c => c.Text.Contains("водонепроницаемости W8"));
    }

    [Fact]
    public async Task Chunk_images_cannot_escape_the_derived_folder()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path);
        var id = await TestCore.UploadAsync(core, "text/instruction.txt");
        File.WriteAllText(Path.Combine(dir.Path, "secret.txt"), "secret");
        core.Db.ReplaceChunks(id, [new Storage.NewChunk { Kind = "figure", Text = "x", Image = "../../secret.txt" }], ["x"], null, "");
        var chunk = core.Db.FileChunks(id).Single();
        Assert.Null(core.ChunkImage(chunk.Id));
    }

    [Fact]
    public async Task Pictures_of_a_russian_drawing_are_described_in_russian_unless_a_language_is_chosen()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path);
        var id = await TestCore.UploadAsync(core, "drawings/plan_floor1.dxf");
        await TestCore.IndexAllAsync(core);
        var figures = core.Db.FileChunks(id).Where(c => c.Kind == "figure").ToList();
        Assert.NotEmpty(figures);
        Assert.All(figures, f => Assert.Contains("language ru", f.Text));

        // a fixed language wins over what the text suggests
        core.Settings.Update(JsonNode.Parse("""{"vision":{"language":"de"}}""")!.AsObject());
        core.Worker.Enqueue([id], forceReread: true);
        await TestCore.WaitIdleAsync(core);
        var german = core.Db.FileChunks(id).Where(c => c.Kind == "figure").ToList();
        Assert.NotEmpty(german);
        Assert.All(german, f => Assert.DoesNotContain("language", f.Text));
    }

    [Fact]
    public async Task A_picture_without_any_text_leaves_the_language_to_the_model()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path);
        var id = await TestCore.UploadAsync(core, "images/site_photo.jpg");
        await TestCore.IndexAllAsync(core);
        var figure = core.Db.FileChunks(id).First(c => c.Kind == "figure");
        Assert.Contains("Test description", figure.Text);
        Assert.DoesNotContain("language", figure.Text);
    }

    [Fact]
    public async Task A_pdf_page_that_is_mostly_lines_gets_a_picture_and_a_description_even_with_a_text_layer()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path);
        var sheet = await TestCore.UploadAsync(core, "pdf/drawing_sheet.pdf");
        var text = await TestCore.UploadAsync(core, "pdf/standard_text.pdf");
        await TestCore.IndexAllAsync(core);

        var figure = Assert.Single(core.Db.FileChunks(sheet), c => c.Kind == "figure");
        Assert.Equal(1, figure.PageFrom);
        Assert.Contains("Test description of a figure", figure.Text);
        Assert.Contains("language ru", figure.Text);
        Assert.True(core.ChunkImage(figure.Id)!.Value.Data.Length > 1000);
        // its own text stays searchable next to the picture
        Assert.Contains(core.Db.FileChunks(sheet), c => c.Kind != "figure" && c.Text.Contains("Разрез 1-1"));
        // an ordinary text page, even with a few rules, is not a drawing
        Assert.DoesNotContain(core.Db.FileChunks(text), c => c.Kind == "figure");
    }

    [Fact]
    public async Task Connecting_a_vision_model_later_gives_a_drawing_pdf_its_picture_without_a_reread_from_scratch()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path, fakeModels: false);
        var sheet = await TestCore.UploadAsync(core, "pdf/drawing_sheet.pdf");
        await TestCore.IndexAllAsync(core);
        Assert.DoesNotContain(core.Db.FileChunks(sheet), c => c.Kind == "figure");

        core.Settings.Update(JsonNode.Parse("""{"vision":{"enabled":true,"base_url":"fake:","model":"fake"}}""")!.AsObject());
        core.Worker.Enqueue([sheet]);
        await TestCore.WaitIdleAsync(core);
        var figure = Assert.Single(core.Db.FileChunks(sheet), c => c.Kind == "figure");
        Assert.Equal(1, figure.PageFrom);
        Assert.NotNull(core.ChunkImage(figure.Id));
    }
}

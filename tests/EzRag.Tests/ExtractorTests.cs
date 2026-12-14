using System.Net.Http.Json;
using System.Text.Json.Nodes;
using EzRag.Extract;
using EzRag.Tests.Support;

namespace EzRag.Tests;

public class DoclingMapperTests
{
    private static ParsedDocument Map(string fixture, string outDir) =>
        DoclingMapper.ToBlocks(JsonNode.Parse(File.ReadAllText(Path.Combine(Paths.Fixtures, fixture + ".json")))!, outDir);

    private static string AllText(ParsedDocument doc) => string.Join("\n", doc.Blocks.Select(b => b.Text));

    [Fact]
    public void Word_document_keeps_headings_tables_and_pictures()
    {
        using var dir = new TempDir();
        var doc = Map("technical_spec.docx", dir.Path);
        Assert.Equal("docling", doc.Parser);
        Assert.Contains(doc.Blocks, b => b.Type == BlockType.Heading && b.Level >= 1);
        var table = Assert.Single(doc.Blocks, b => b.Type == BlockType.Table);
        Assert.Contains("Плотность, кг/м3", table.Text);
        Assert.Contains("|---|", table.Text); // a Markdown table
        var text = AllText(doc);
        Assert.Contains("ГОСТ 30247.0-94", text);
        Assert.Contains("водонепроницаемости W8", text);
        var figure = Assert.Single(doc.Blocks, b => b.Type == BlockType.Figure);
        Assert.True(File.Exists(Path.Combine(dir.Path, figure.Image)), "the embedded picture is saved next to the file");
    }

    [Fact]
    public void Excel_sheets_become_sections_with_tables()
    {
        using var dir = new TempDir();
        var doc = Map("materials.xlsx", dir.Path);
        Assert.Contains(doc.Blocks, b => b.Type == BlockType.Table && b.Text.Contains("Масса 1 м, кг"));
        Assert.Contains("Сталь С345", AllText(doc));
        Assert.Contains(doc.Blocks, b => b.Type == BlockType.Heading); // sheet names
    }

    [Fact]
    public void Powerpoint_slides_keep_their_text()
    {
        using var dir = new TempDir();
        var doc = Map("kickoff.pptx", dir.Path);
        Assert.Contains("Пилотный запуск модуля планируется на март", AllText(doc));
    }

    [Fact]
    public void Html_keeps_text_and_drops_scripts()
    {
        using var dir = new TempDir();
        var doc = Map("regulation.html", dir.Path);
        var text = AllText(doc);
        Assert.Contains("Регламент приёмки бетонных работ", text);
        Assert.Contains("Защитный слой", text);
        Assert.DoesNotContain("не должно попасть в индекс", text);
    }

    [Fact]
    public void Markdown_goes_through_the_same_mapper()
    {
        using var dir = new TempDir();
        var doc = Map("notes.md", dir.Path);
        Assert.Contains("Лифты проверяются раз в год", AllText(doc));
    }

    [Fact]
    public void Table_cells_are_escaped_and_headers_marked()
    {
        var data = JsonNode.Parse("""
            {"num_rows":2,"num_cols":2,"table_cells":[
              {"start_row_offset_idx":0,"end_row_offset_idx":1,"start_col_offset_idx":0,"end_col_offset_idx":1,"text":"Имя","column_header":true},
              {"start_row_offset_idx":0,"end_row_offset_idx":1,"start_col_offset_idx":1,"end_col_offset_idx":2,"text":"Значение","column_header":true},
              {"start_row_offset_idx":1,"end_row_offset_idx":2,"start_col_offset_idx":0,"end_col_offset_idx":1,"text":"a|b","column_header":false},
              {"start_row_offset_idx":1,"end_row_offset_idx":2,"start_col_offset_idx":1,"end_col_offset_idx":2,"text":"два\nстроки","column_header":false}]}
            """);
        var md = DoclingMapper.TableToMarkdown(data);
        var lines = md.Split('\n');
        Assert.Equal("| Имя | Значение |", lines[0]);
        Assert.StartsWith("|---|", lines[1]);
        Assert.Contains(@"a\|b", lines[2]);
        Assert.DoesNotContain("\n", lines[2].Replace("\n", ""));
        Assert.Equal(3, lines.Length); // a line break inside a cell does not break the row
    }
}

public class DoclingClientTests
{
    [Fact]
    public async Task Converts_through_the_async_api_and_polls_until_done()
    {
        await using var serve = await FakeDoclingServe.StartWithFixturesAsync();
        using var http = new HttpClient();
        var client = new DoclingClient(http, serve.Url);
        Assert.True(await client.IsHealthyAsync());

        using var dir = new TempDir();
        var path = dir.File("technical_spec.docx");
        File.WriteAllBytes(path, [1, 2, 3]);
        var json = await client.ConvertAsync(path, new ExtractOptions());
        Assert.NotNull(json["texts"]);
        Assert.Contains("technical_spec.docx", serve.Received);
        var form = serve.LastForm.First();
        Assert.Equal("json", form["to_formats"]);
        Assert.Equal("embedded", form["image_export_mode"]);
    }

    /// <summary>Answers like a docling-serve that ignores "wait": every status check returns at once, "started" a few times, then "success".</summary>
    private sealed class ImpatientDocling(int pending) : HttpMessageHandler
    {
        public int Polls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            object body;
            if (path.EndsWith("/convert/file/async", StringComparison.Ordinal)) body = new { task_id = "t1", task_status = "pending" };
            else if (path.Contains("/status/poll/", StringComparison.Ordinal)) body = new { task_id = "t1", task_status = Interlocked.Increment(ref Polls) > pending ? "success" : "started" };
            else body = new { document = new { json_content = new { texts = Array.Empty<string>() } }, status = "success" };
            return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(body) });
        }
    }

    [Fact]
    public async Task A_service_that_answers_status_checks_at_once_is_not_asked_in_a_tight_loop()
    {
        var handler = new ImpatientDocling(pending: 4);
        using var http = new HttpClient(handler);
        var client = new DoclingClient(http, "http://docling.test") { MinPollInterval = TimeSpan.FromMilliseconds(60), MaxPollInterval = TimeSpan.FromMilliseconds(60) };
        using var dir = new TempDir();
        var path = dir.File("a.docx");
        File.WriteAllBytes(path, [1]);

        var started = DateTime.UtcNow;
        await client.ConvertAsync(path, new ExtractOptions());
        var took = DateTime.UtcNow - started;

        Assert.Equal(5, handler.Polls);
        // four "started" answers, a pause after each of them; no pause once it has finished
        Assert.True(took >= TimeSpan.FromMilliseconds(4 * 60 - 20), $"took only {took.TotalMilliseconds:0} ms");
    }

    [Fact]
    public void The_pause_between_status_checks_defaults_to_half_a_second_up_to_three()
    {
        using var http = new HttpClient();
        var client = new DoclingClient(http, "http://docling.test");
        Assert.Equal(TimeSpan.FromMilliseconds(500), client.MinPollInterval);
        Assert.Equal(TimeSpan.FromSeconds(3), client.MaxPollInterval);
    }

    [Fact]
    public async Task A_failed_conversion_becomes_a_readable_error()
    {
        await using var serve = await FakeDoclingServe.StartWithFixturesAsync();
        using var http = new HttpClient();
        var client = new DoclingClient(http, serve.Url);
        using var dir = new TempDir();
        var path = dir.File("unknown.docx");
        File.WriteAllBytes(path, [1]);
        var e = await Assert.ThrowsAsync<ExtractorException>(() => client.ConvertAsync(path, new ExtractOptions()));
        Assert.Contains("Docling could not read this file", e.Message);
        Assert.Contains("no models", e.Message);
    }

    [Fact]
    public async Task An_unreachable_or_unconfigured_service_is_not_healthy()
    {
        using var http = new HttpClient();
        Assert.False(await new DoclingClient(http, null).IsHealthyAsync());
        Assert.False(await new DoclingClient(http, "http://127.0.0.1:9").IsHealthyAsync());
        await using var serve = await FakeDoclingServe.StartWithFixturesAsync();
        serve.Healthy = false;
        Assert.False(await new DoclingClient(http, serve.Url).IsHealthyAsync());
    }

    [Theory]
    [InlineData("off", new[] { "do_ocr=false" })]
    [InlineData("auto", new[] { "do_ocr=true", "ocr_engine=tesseract", "ocr_lang=rus", "ocr_lang=eng" })]
    [InlineData("tesseract", new[] { "do_ocr=true", "ocr_engine=tesseract", "ocr_lang=rus", "ocr_lang=eng" })]
    [InlineData("rapidocr", new[] { "do_ocr=true", "ocr_engine=rapidocr", "ocr_lang=ru", "ocr_lang=en" })]
    public void Ocr_settings_map_to_service_fields(string engine, string[] expected)
    {
        var fields = DoclingClient.OcrFields(new ExtractOptions { OcrEngine = engine, OcrLanguages = "rus,eng" });
        Assert.Equal(expected, fields.Select(f => $"{f.Key}={f.Value}").ToArray());
    }
}

public class PlainExtractorTests
{
    private static async Task<ParsedDocument> Read(string corpusFile)
    {
        using var dir = new TempDir();
        return await new PlainExtractor().ExtractAsync(Paths.CorpusFile(corpusFile), dir.Path, new ExtractOptions(), CancellationToken.None);
    }

    private static string AllText(ParsedDocument d) => string.Join("\n", d.Blocks.Select(b => b.Text));

    [Fact]
    public async Task Windows_1251_csv_is_decoded_and_becomes_a_table()
    {
        var doc = await Read("text/prices_cp1251.csv");
        var table = Assert.Single(doc.Blocks, b => b.Type == BlockType.Table);
        Assert.Contains("Цемент М500", table.Text);
        Assert.Contains("68 900", table.Text);
    }

    [Fact]
    public async Task Utf16_log_is_decoded()
    {
        Assert.Contains("Ошибка соединения с базой данных", AllText(await Read("text/log_utf16.txt")));
    }

    [Fact]
    public async Task Markdown_keeps_headings_and_fenced_code()
    {
        var doc = await Read("text/notes.md");
        Assert.Contains(doc.Blocks, b => b.Type == BlockType.Heading);
        Assert.Contains(doc.Blocks, b => b.Type == BlockType.Code);
        Assert.Contains("Лифты проверяются раз в год", AllText(doc));
    }

    [Fact]
    public async Task Source_code_stays_code_with_its_language()
    {
        var doc = await Read("code/RebarCalculator.cs");
        var block = Assert.Single(doc.Blocks);
        Assert.Equal(BlockType.Code, block.Type);
        Assert.Equal("csharp", block.Meta["language"]);
    }

    [Fact]
    public void Binary_data_is_refused()
    {
        var e = Assert.Throws<UnsupportedException>(() => PlainExtractor.Decode([0x50, 0x4B, 0, 0, 1, 2, 3, 0]));
        Assert.Contains("Binary", e.Message);
    }

    [Fact]
    public void Cp866_text_is_recognised_when_it_is_not_valid_utf8()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var raw = System.Text.Encoding.GetEncoding(866).GetBytes("Привет, мир! Это тест кодировки DOS для проверки определения.");
        Assert.Contains("Привет, мир", PlainExtractor.Decode(raw));
    }
}

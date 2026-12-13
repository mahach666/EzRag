using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using DocShelf.Extract;
using DocShelf.Models;
using DocShelf.Tests.Support;
using SkiaSharp;

namespace DocShelf.Tests;

public class PdfToolsTests
{
    [Fact]
    public void Text_layer_and_page_count_of_a_normal_pdf()
    {
        var path = Paths.CorpusFile("pdf/standard_text.pdf");
        Assert.True(PdfTools.PageCount(path) >= 1);
        var text = string.Join("\n", PdfTools.PageTexts(path));
        Assert.Contains("ГОСТ Р 21.101-2020", text);
        Assert.Contains("Основная надпись", text);
    }

    [Fact]
    public void A_page_renders_to_a_jpeg_picture()
    {
        var jpeg = PdfTools.RenderPage(Paths.CorpusFile("pdf/standard_text.pdf"), 1);
        Assert.True(jpeg is [0xFF, 0xD8, ..]);
        var (w, h) = ImageTools.Size(jpeg)!.Value;
        Assert.InRange(Math.Max(w, h), 800, 2200);
    }

    [Fact]
    public void Asking_for_a_missing_page_gives_a_clear_error()
    {
        var e = Assert.Throws<ExtractorException>(() => PdfTools.RenderPage(Paths.CorpusFile("pdf/standard_text.pdf"), 99));
        Assert.Contains("pages", e.Message);
    }

    [Fact]
    public void A_file_that_is_not_a_pdf_is_reported_not_crashed()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("fake.pdf"), "this is not a pdf");
        Assert.Throws<ExtractorException>(() => PdfTools.PageCount(dir.File("fake.pdf")));
        Assert.Throws<ExtractorException>(() => PdfTools.PageTexts(dir.File("fake.pdf")));
    }

    [Fact]
    public void Scanned_pages_have_no_text_layer()
    {
        var texts = PdfTools.PageTexts(Paths.CorpusFile("pdf/scan_2pages.pdf"));
        Assert.Equal(2, texts.Count);
        Assert.All(texts, t => Assert.True(t.Length < PdfTools.PoorPageChars));
    }
}

public class OcrTests
{
    private static double Recall(string truth, string recognised)
    {
        static HashSet<string> Words(string s) => [.. System.Text.RegularExpressions.Regex.Matches(s.ToLowerInvariant().Replace('ё', 'е'), @"[\w\-+,.№]+").Select(m => m.Value)];
        var t = Words(truth);
        var r = Words(recognised);
        return t.Count == 0 ? 1 : (double)t.Count(r.Contains) / t.Count;
    }

    [Fact]
    public void Tsv_is_turned_back_into_lines_and_paragraphs_and_scored_by_confident_words()
    {
        const string tsv =
            "level\tpage_num\tblock_num\tpar_num\tline_num\tword_num\tleft\ttop\twidth\theight\tconf\ttext\n" +
            "5\t1\t1\t1\t1\t1\t0\t0\t10\t10\t95\tПривет\n" +
            "5\t1\t1\t1\t1\t2\t0\t0\t10\t10\t92\tмир\n" +
            "5\t1\t1\t1\t2\t1\t0\t0\t10\t10\t30\tшум\n" +
            "5\t1\t2\t1\t1\t1\t0\t0\t10\t10\t90\tНовый\n" +
            "5\t1\t2\t1\t1\t2\t0\t0\t10\t10\t-1\t\n";
        var reading = Tesseract.ParseTsv(tsv);
        Assert.Equal("Привет мир\nшум\n\nНовый", reading.Text);
        Assert.Equal("Привет".Length + "мир".Length + "Новый".Length, reading.Score); // the noisy word does not count
    }

    [Fact]
    public void Line_stripping_removes_grids_and_leaves_plain_text_alone()
    {
        var (png, changed) = OcrPrep.StripLines(File.ReadAllBytes(Paths.CorpusFile("images/scan_table.png")));
        Assert.True(changed);
        Assert.NotNull(ImageTools.Size(png));

        using var surface = SKSurface.Create(new SKImageInfo(600, 200));
        surface.Canvas.Clear(SKColors.White);
        using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
        using var font = new SKFont { Size = 28 };
        surface.Canvas.DrawText("Just some text", 20, 100, SKTextAlign.Left, font, paint);
        using var image = surface.Snapshot();
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        Assert.False(OcrPrep.StripLines(encoded.ToArray()).Changed);
    }

    [NeedsTesseractFact]
    public async Task A_grid_table_scan_is_read_well_enough_to_search()
    {
        var text = await Tesseract.RecognizeAsync(File.ReadAllBytes(Paths.CorpusFile("images/scan_table.png")), "rus,eng");
        Assert.True(Recall("Сортамент прокатных профилей Двутавр 20Б1 21,0 Двутавр 25Б1 27,9 Швеллер 20П 18,4", text) >= 0.5, text);
    }

    [NeedsTesseractFact]
    public async Task A_photographed_page_is_read()
    {
        var text = await Tesseract.RecognizeAsync(File.ReadAllBytes(Paths.CorpusFile("images/photo_page.jpg")), "rus,eng");
        Assert.True(text.Length > 100);
    }

    [NeedsTesseractFact]
    public async Task Pdf_without_docling_reads_scanned_pages_with_tesseract_and_keeps_page_pictures()
    {
        using var dir = new TempDir();
        var doc = await PdfFallback.ExtractAsync(Paths.CorpusFile("pdf/scan_2pages.pdf"), dir.Path, new ExtractOptions(), CancellationToken.None);
        Assert.Equal("pdf-text-layer", doc.Parser);
        Assert.Equal(2, doc.Pages);
        var text = string.Join("\n", doc.Blocks.Select(b => b.Text));
        Assert.True(Recall("Для обеспечения предела огнестойкости R90 стальных колонн толщина покрытия составляет 2,4 мм Акт № 47 арматурный прокат класса А500С", text) >= 0.8, text);
        var pages = doc.Blocks.Where(b => b.Type == BlockType.PageImage).ToList();
        Assert.Equal([1, 2], pages.Select(b => b.Page!.Value).ToArray());
        Assert.All(pages, p => Assert.True(File.Exists(Path.Combine(dir.Path, p.Image))));
        Assert.Contains(doc.Warnings, w => w.Code == "tesseract_fallback");
    }

    [Fact]
    public async Task Pdf_with_text_layer_is_read_without_ocr()
    {
        using var dir = new TempDir();
        var doc = await PdfFallback.ExtractAsync(Paths.CorpusFile("pdf/standard_text.pdf"), dir.Path, new ExtractOptions { OcrEngine = "off" }, CancellationToken.None);
        Assert.Contains("297×420", string.Join("\n", doc.Blocks.Select(b => b.Text)));
        Assert.DoesNotContain(doc.Warnings, w => w.Code == "tesseract_fallback");
    }
}

public class DrawingTests
{
    private static async Task<ParsedDocument> Read(string path, string outDir) =>
        await new DxfExtractor().ExtractAsync(path, outDir, new ExtractOptions(), CancellationToken.None);

    [Fact]
    public async Task Texts_title_block_attributes_and_dimensions_of_a_floor_plan_are_extracted()
    {
        using var dir = new TempDir();
        var doc = await Read(Paths.CorpusFile("drawings/plan_floor1.dxf"), dir.Path);
        var text = string.Join("\n", doc.Blocks.Select(b => b.Text));
        foreach (var phrase in new[] { "101 Холл", "102 Кабинет", "Экспликация помещений", "21-ПЗ-АР", "Жилой дом № 5" })
            Assert.Contains(phrase, text);
        Assert.Contains("Слои чертежа", text);
    }

    [Fact]
    public async Task A_detail_drawing_is_read()
    {
        using var dir = new TempDir();
        var doc = await Read(Paths.CorpusFile("drawings/detail_k1.dxf"), dir.Path);
        var text = string.Join("\n", doc.Blocks.Select(b => b.Text));
        Assert.Contains("Узел К-1", text);
        Assert.Contains("Анкерные болты М24", text);
    }

    [NeedsLibreOfficeFact]
    public async Task The_drawing_is_also_rendered_as_a_picture_with_ink_on_it()
    {
        using var dir = new TempDir();
        var doc = await Read(Paths.CorpusFile("drawings/plan_floor1.dxf"), dir.Path);
        var figure = Assert.Single(doc.Blocks, b => b.Type == BlockType.Figure);
        Assert.Equal("true", figure.Meta["drawing"]);
        using var bmp = SKBitmap.Decode(Path.Combine(dir.Path, figure.Image));
        Assert.True(bmp.Width >= 800);
        var dark = 0;
        for (var y = 0; y < bmp.Height; y += 4)
            for (var x = 0; x < bmp.Width; x += 4)
                if (bmp.GetPixel(x, y).Red < 128) dark++;
        Assert.True(dark > 200, "the picture should show the lines of the drawing");
    }

    [Fact]
    public async Task Dwg_files_are_read_through_the_same_path()
    {
        using var dir = new TempDir();
        var cad = new CadDocument();
        cad.Entities.Add(new TextEntity { Value = "Лист 7 Жилой дом", InsertPoint = new CSMath.XYZ(10, 10, 0), Height = 2.5 });
        var dwg = dir.File("sheet.dwg");
        using (var writer = new DwgWriter(dwg, cad)) writer.Write();
        var doc = await Read(dwg, dir.Path);
        Assert.Contains("Лист 7 Жилой дом", string.Join("\n", doc.Blocks.Select(b => b.Text)));
    }

    [Fact]
    public async Task Texts_on_a_paper_layout_are_read_too()
    {
        // AutoCAD keeps title blocks and sheet notes on paper layouts, not in model space.
        using var dir = new TempDir();
        var cad = new CadDocument();
        cad.PaperSpace.Entities.Add(new TextEntity { Value = "Штамп листа 21-ПЗ", InsertPoint = new CSMath.XYZ(10, 10, 0), Height = 2.5 });
        var dwg = dir.File("layout.dwg");
        using (var writer = new DwgWriter(dwg, cad)) writer.Write();
        var doc = await Read(dwg, dir.Path);
        Assert.Contains("Штамп листа 21-ПЗ", string.Join("\n", doc.Blocks.Select(b => b.Text)));
    }

    [Fact]
    public async Task A_broken_drawing_is_reported()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("bad.dxf"), "this is not a drawing");
        await Assert.ThrowsAsync<ExtractorException>(() => Read(dir.File("bad.dxf"), dir.Path));
    }
}

public class HubTests
{
    private static ExtractorHub Hub(string? doclingUrl = null) => new(new DoclingClient(new HttpClient(), doclingUrl));

    [Fact]
    public async Task Unknown_binary_files_are_unsupported()
    {
        using var dir = new TempDir();
        File.WriteAllBytes(dir.File("data.xyz"), [0, 1, 2, 3, 0, 0, 255, 254, 0, 0]);
        await Assert.ThrowsAsync<UnsupportedException>(() => Hub().ExtractAsync(dir.File("data.xyz"), dir.File("out"), new ExtractOptions()));
    }

    [Fact]
    public async Task Office_files_without_a_docling_service_say_what_is_missing()
    {
        var e = await Assert.ThrowsAsync<UnsupportedException>(() =>
            Hub().ExtractAsync(Paths.CorpusFile("office/technical_spec.docx"), Path.Combine(Path.GetTempPath(), "ds-x"), new ExtractOptions()));
        Assert.Contains("DOCSHELF_DOCLING_URL", e.Message);
    }

    [Fact]
    public async Task A_docling_service_that_is_down_is_reported_as_such()
    {
        var e = await Assert.ThrowsAsync<UnsupportedException>(() =>
            Hub("http://127.0.0.1:9").ExtractAsync(Paths.CorpusFile("office/technical_spec.docx"), Path.Combine(Path.GetTempPath(), "ds-y"), new ExtractOptions()));
        Assert.Contains("does not answer", e.Message);
    }

    [Fact]
    public async Task Office_files_go_through_docling_and_come_back_as_blocks()
    {
        await using var serve = await FakeDoclingServe.StartWithFixturesAsync();
        using var dir = new TempDir();
        var doc = await Hub(serve.Url).ExtractAsync(Paths.CorpusFile("office/materials.xlsx"), dir.Path, new ExtractOptions());
        Assert.Equal("docling", doc.Parser);
        Assert.Contains(doc.Blocks, b => b.Text.Contains("Сталь С345"));
        Assert.Contains("materials.xlsx", serve.Received);
    }

    [NeedsLibreOfficeFact]
    public async Task Legacy_office_files_are_converted_first_and_then_read_by_docling()
    {
        var docs = new Dictionary<string, System.Text.Json.Nodes.JsonNode>
        {
            ["old_spec.docx"] = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(Paths.Fixtures, "technical_spec.docx.json")))!,
        };
        var serve = new FakeDoclingServe(docs);
        await serve.StartAsync();
        await using var _ = serve;
        using var dir = new TempDir();
        var doc = await Hub(serve.Url).ExtractAsync(Paths.CorpusFile("legacy/old_spec.doc"), dir.Path, new ExtractOptions(), "legacy/old_spec.doc");
        Assert.Contains("old_spec.docx", serve.Received);
        Assert.Contains(doc.Warnings, w => w.Code == "legacy_converted");
    }

    [NeedsTesseractFact]
    public async Task A_photo_without_docling_is_read_with_tesseract_and_kept_as_a_picture()
    {
        using var dir = new TempDir();
        var doc = await Hub().ExtractAsync(Paths.CorpusFile("images/stamp_titleblock.png"), dir.Path, new ExtractOptions());
        Assert.Equal("tesseract", doc.Parser);
        var figure = Assert.Single(doc.Blocks, b => b.Type == BlockType.Figure);
        Assert.Equal("true", figure.Meta["whole_image"]);
        Assert.True(File.Exists(Path.Combine(dir.Path, "original.jpg")));
        Assert.Contains(doc.Blocks, b => b.Type == BlockType.Text && b.Text.Length > 30);
    }
}

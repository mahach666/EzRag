using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using EzRag.Extract;
using EzRag.Models;
using EzRag.Tests.Support;
using SkiaSharp;

namespace EzRag.Tests;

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
        Assert.Contains(doc.Warnings, w => w.Code == "tesseract_pages");
    }

    [Fact]
    public async Task Pdf_with_text_layer_is_read_without_ocr()
    {
        using var dir = new TempDir();
        var doc = await PdfFallback.ExtractAsync(Paths.CorpusFile("pdf/standard_text.pdf"), dir.Path, new ExtractOptions { OcrEngine = "off" }, CancellationToken.None);
        Assert.Contains("297×420", string.Join("\n", doc.Blocks.Select(b => b.Text)));
        Assert.DoesNotContain(doc.Warnings, w => w.Code == "tesseract_pages");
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
        foreach (var phrase in new[] { "101 Холл", "102 Кабинет", "Экспликация помещений", "21-ПЗ-АР", "Жилой дом № 5", "12000" })
            Assert.Contains(phrase, text);
        Assert.Contains("Drawing layers", text);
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

    [Fact]
    public async Task The_drawing_is_also_rendered_as_a_picture_with_ink_on_it()
    {
        using var dir = new TempDir();
        var doc = await Read(Paths.CorpusFile("drawings/plan_floor1.dxf"), dir.Path);
        var figure = Assert.Single(doc.Blocks, b => b.Type == BlockType.Figure);
        Assert.Equal("true", figure.Meta["drawing"]);
        using var bmp = SKBitmap.Decode(Path.Combine(dir.Path, figure.Image));
        Assert.True(bmp.Width >= 800);
        Assert.True(DarkPixels(bmp) > 200, "the picture should show the lines of the drawing");
    }

    private static int DarkPixels(SKBitmap bmp)
    {
        var dark = 0;
        for (var y = 0; y < bmp.Height; y += 2)
            for (var x = 0; x < bmp.Width; x += 2)
                if (bmp.GetPixel(x, y).Red < 160) dark++;
        return dark;
    }

    [Fact]
    public async Task A_dwg_is_drawn_too_and_white_lines_show_dark_on_the_page()
    {
        using var dir = new TempDir();
        var cad = new CadDocument();
        // ACI 7 is "white" in a CAD viewer and must not vanish on a white picture
        cad.Entities.Add(new ACadSharp.Entities.Line { StartPoint = new CSMath.XYZ(0, 0, 0), EndPoint = new CSMath.XYZ(100, 0, 0), Color = new ACadSharp.Color(7) });
        cad.Entities.Add(new ACadSharp.Entities.Line { StartPoint = new CSMath.XYZ(100, 0, 0), EndPoint = new CSMath.XYZ(100, 60, 0), Color = new ACadSharp.Color(7) });
        cad.Entities.Add(new ACadSharp.Entities.Circle { Center = new CSMath.XYZ(50, 30, 0), Radius = 20 });
        cad.Entities.Add(new TextEntity { Value = "Деталь 5", InsertPoint = new CSMath.XYZ(10, 70, 0), Height = 6 });
        var dwg = dir.File("part.dwg");
        using (var writer = new DwgWriter(dwg, cad)) writer.Write();
        var doc = await Read(dwg, dir.Path);
        Assert.DoesNotContain(doc.Warnings, w => w.Code == "dxf_render_failed");
        var figure = Assert.Single(doc.Blocks, b => b.Type == BlockType.Figure);
        using var bmp = SKBitmap.Decode(Path.Combine(dir.Path, figure.Image));
        Assert.True(DarkPixels(bmp) > 300);
    }

    [Fact]
    public void Block_inserts_and_far_away_strays_do_not_break_the_picture()
    {
        var cad = new CadDocument();
        var block = new ACadSharp.Tables.BlockRecord("BOLT");
        block.Entities.Add(new ACadSharp.Entities.Circle { Center = new CSMath.XYZ(0, 0, 0), Radius = 5 });
        block.Entities.Add(new ACadSharp.Entities.Line { StartPoint = new CSMath.XYZ(-5, 0, 0), EndPoint = new CSMath.XYZ(5, 0, 0) });
        cad.BlockRecords.Add(block);
        for (var i = 0; i < 300; i++)
            cad.Entities.Add(new ACadSharp.Entities.Insert(block) { InsertPoint = new CSMath.XYZ(i % 30 * 12, i / 30 * 12, 0), Rotation = i * 0.1 });
        // one stray point of a long-forgotten construction line, a thousand times farther than everything else
        cad.Entities.Add(new ACadSharp.Entities.Line { StartPoint = new CSMath.XYZ(0, 0, 0), EndPoint = new CSMath.XYZ(400000, 400000, 0) });
        var png = DrawingRenderer.RenderPng(cad, 1200);
        using var bmp = SKBitmap.Decode(png);
        Assert.True(bmp.Width >= 600 && bmp.Height >= 300);
        Assert.True(DarkPixels(bmp) > 2000, "the bolts must stay big enough to see");
    }

    [Fact]
    public void An_empty_drawing_cannot_be_drawn()
    {
        Assert.Throws<ExtractorException>(() => DrawingRenderer.RenderPng(new CadDocument()));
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
    public async Task A_sheet_only_drawing_gets_a_picture_of_its_sheet_and_a_model_gets_both()
    {
        using var dir = new TempDir();
        var cad = new CadDocument();
        cad.PaperSpace.Entities.Add(new ACadSharp.Entities.Line { StartPoint = new CSMath.XYZ(0, 0, 0), EndPoint = new CSMath.XYZ(420, 0, 0) });
        cad.PaperSpace.Entities.Add(new ACadSharp.Entities.Line { StartPoint = new CSMath.XYZ(420, 0, 0), EndPoint = new CSMath.XYZ(420, 297, 0) });
        cad.PaperSpace.Entities.Add(new TextEntity { Value = "Титульный лист", InsertPoint = new CSMath.XYZ(40, 200, 0), Height = 14 });
        var sheetOnly = dir.File("title.dwg");
        using (var writer = new DwgWriter(sheetOnly, cad)) writer.Write();
        var doc = await Read(sheetOnly, dir.Path);
        var figure = Assert.Single(doc.Blocks, b => b.Type == BlockType.Figure);
        Assert.True(figure.Meta.ContainsKey("sheet"));
        using (var bmp = SKBitmap.Decode(Path.Combine(dir.Path, figure.Image))) Assert.True(DarkPixels(bmp) > 300);
        Assert.Contains("Титульный лист", string.Join("\n", doc.Blocks.Select(b => b.Text)));

        cad.Entities.Add(new ACadSharp.Entities.Circle { Center = new CSMath.XYZ(0, 0, 0), Radius = 50 });
        var both = dir.File("both.dwg");
        using (var writer = new DwgWriter(both, cad)) writer.Write();
        var doc2 = await Read(both, Path.Combine(dir.Path, "both"));
        Assert.Equal(2, doc2.Blocks.Count(b => b.Type == BlockType.Figure));
        Assert.Contains(doc2.Blocks, b => b.Type == BlockType.Figure && b.Image == "drawing.png");
    }

    private static (int MinX, int MaxX, int MinY, int MaxY) InkBox(SKBitmap bmp)
    {
        int minX = bmp.Width, maxX = -1, minY = bmp.Height, maxY = -1;
        for (var y = 0; y < bmp.Height; y++)
            for (var x = 0; x < bmp.Width; x++)
                if (bmp.GetPixel(x, y).Red < 160) { minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y); }
        return (minX, maxX, minY, maxY);
    }

    [Fact]
    public void Texts_between_two_points_run_from_the_first_to_the_second()
    {
        // "Fit" text: the insertion point is the start, the alignment point the end; it must not be centred on the end point
        var cad = new CadDocument();
        cad.Entities.Add(new ACadSharp.Entities.Line { StartPoint = new CSMath.XYZ(0, -20, 0), EndPoint = new CSMath.XYZ(0, 20, 0) });
        cad.Entities.Add(new ACadSharp.Entities.Line { StartPoint = new CSMath.XYZ(400, -20, 0), EndPoint = new CSMath.XYZ(400, 20, 0) });
        cad.Entities.Add(new TextEntity
        {
            Value = "ТИТУЛ ШКОЛЫ", InsertPoint = new CSMath.XYZ(0, 0, 0), AlignmentPoint = new CSMath.XYZ(400, 0, 0),
            HorizontalAlignment = TextHorizontalAlignment.Fit, Height = 10,
        });
        using var bmp = SKBitmap.Decode(DrawingRenderer.RenderPng(cad, 1200));
        // the two marker lines sit at the edges; the text ink must fill the space between them
        var inner = 0;
        for (var y = 0; y < bmp.Height; y++)
            for (var x = (int)(bmp.Width * 0.2); x < bmp.Width * 0.8; x++)
                if (bmp.GetPixel(x, y).Red < 160) { inner++; break; }
        Assert.True(inner > 5, "the stretched text must reach the middle of the span");
        var box = InkBox(bmp);
        Assert.True(box.MaxX - box.MinX > bmp.Width * 0.85, "ink spans the whole width between the markers");
    }

    [Fact]
    public void A_sheet_shows_the_model_through_its_view_window_clipped_and_at_the_window_scale()
    {
        var cad = new CadDocument();
        cad.Entities.Add(new ACadSharp.Entities.Circle { Center = new CSMath.XYZ(0, 0, 0), Radius = 30 });
        cad.Entities.Add(new ACadSharp.Entities.Line { StartPoint = new CSMath.XYZ(-5000, 0, 0), EndPoint = new CSMath.XYZ(5000, 0, 0) }); // far outside the window
        var sheet = new List<Entity>
        {
            new ACadSharp.Entities.Line { StartPoint = new CSMath.XYZ(0, 0, 0), EndPoint = new CSMath.XYZ(420, 0, 0) },
            new ACadSharp.Entities.Line { StartPoint = new CSMath.XYZ(420, 0, 0), EndPoint = new CSMath.XYZ(420, 297, 0) },
            new ACadSharp.Entities.Line { StartPoint = new CSMath.XYZ(420, 297, 0), EndPoint = new CSMath.XYZ(0, 297, 0) },
            new ACadSharp.Entities.Line { StartPoint = new CSMath.XYZ(0, 297, 0), EndPoint = new CSMath.XYZ(0, 0, 0) },
            new Viewport
            {
                Center = new CSMath.XYZ(210, 148, 0), Width = 300, Height = 200,
                ViewCenter = new CSMath.XY(0, 0), ViewHeight = 100, ViewDirection = new CSMath.XYZ(0, 0, 1),
            },
        };
        using var bmp = SKBitmap.Decode(DrawingRenderer.RenderPng(sheet, 1260, cad.ModelSpace.Entities, trimStrays: false));
        // the picture is the sheet (420 x 297), not the 10000 units the stray line would have made it
        Assert.InRange((double)bmp.Width / bmp.Height, 1.35, 1.5);
        var box = InkBox(bmp);
        Assert.True(box.MaxX - box.MinX > bmp.Width * 0.9, "the frame is whole");
        // the model line (10000 units long) is cut at the window: 300 of the 420 sheet units
        var frame = box.MaxX - box.MinX;
        var bestRow = 0; var bestCount = 0;
        for (var y = box.MinY + 5; y < box.MaxY - 5; y++)
        {
            var count = 0;
            for (var x = box.MinX + 5; x < box.MaxX - 5; x++) if (bmp.GetPixel(x, y).Red < 160) count++;
            if (count > bestCount) { bestCount = count; bestRow = y; }
        }
        int first = -1, last = -1;
        for (var x = box.MinX + 5; x < box.MaxX - 5; x++)
            if (bmp.GetPixel(x, bestRow).Red < 160) { if (first < 0) first = x; last = x; }
        var shown = (double)(last - first) / frame;
        Assert.InRange(shown, 0.66, 0.76);
    }

    [Fact]
    public void A_view_window_on_a_switched_off_layer_still_shows_the_model_only_its_frame_is_hidden()
    {
        var cad = new CadDocument();
        cad.Entities.Add(new ACadSharp.Entities.Circle { Center = new CSMath.XYZ(0, 0, 0), Radius = 30 });
        var paperLayer = new ACadSharp.Tables.Layer("PAPER") { IsOn = false };
        var sheet = new List<Entity>
        {
            new ACadSharp.Entities.Line { StartPoint = new CSMath.XYZ(0, 0, 0), EndPoint = new CSMath.XYZ(420, 297, 0) },
            new Viewport
            {
                Layer = paperLayer, Center = new CSMath.XYZ(210, 148, 0), Width = 300, Height = 200,
                ViewCenter = new CSMath.XY(0, 0), ViewHeight = 100, ViewDirection = new CSMath.XYZ(0, 0, 1),
            },
        };
        using var bmp = SKBitmap.Decode(DrawingRenderer.RenderPng(sheet, 1260, cad.ModelSpace.Entities, trimStrays: false));
        // the circle has radius 60 sheet units: a ring of ink around the middle that the diagonal alone does not make
        var cx = bmp.Width / 2; var cy = bmp.Height / 2;
        var ring = 0;
        for (var a = 0; a < 360; a += 5)
        {
            var x = cx + (int)(bmp.Width * 60.0 / 453.6 * Math.Cos(a * Math.PI / 180));
            var y = cy - (int)(bmp.Width * 60.0 / 453.6 * Math.Sin(a * Math.PI / 180));
            for (var dx = -2; dx <= 2 && true; dx++) { if (bmp.GetPixel(Math.Clamp(x + dx, 0, bmp.Width - 1), Math.Clamp(y, 0, bmp.Height - 1)).Red < 160) { ring++; break; } }
        }
        Assert.True(ring > 60, $"{ring} of 72 points of the circle found");
    }

    [Fact]
    public void Attribute_templates_inside_blocks_are_not_texts_but_constant_attributes_are()
    {
        var cad = new CadDocument();
        var block = new ACadSharp.Tables.BlockRecord("VIEWTITLE");
        block.Entities.Add(new AttributeDefinition { Tag = "VIEWNUMBER", Value = "####", InsertPoint = new CSMath.XYZ(0, 0, 0), Height = 3 });
        block.Entities.Add(new AttributeDefinition { Tag = "STANDARD", Value = "ГОСТ 21.101", InsertPoint = new CSMath.XYZ(0, -5, 0), Height = 3, Flags = AttributeFlags.Constant });
        cad.BlockRecords.Add(block);
        var insert = new Insert(block) { InsertPoint = new CSMath.XYZ(10, 10, 0) };
        insert.Attributes.Clear(); // the constructor copies the templates; files carry the real values (none in this sketch)
        cad.Entities.Add(insert);
        var text = string.Join("\n", DxfExtractor.ReadTexts(cad));
        Assert.DoesNotContain("VIEWNUMBER", text);
        Assert.DoesNotContain("####", text);
        Assert.Contains("ГОСТ 21.101", text);
    }

    [Fact]
    public void Long_mtext_lines_wrap_at_the_width_of_their_box()
    {
        float Measure(string x) => x.Length * 10;
        Assert.Equal(["Сталь С345", "сварка", "электродами"], DrawingRenderer.Wrap("Сталь С345 сварка электродами", Measure, 110));
        Assert.Equal(["короткая строка"], DrawingRenderer.Wrap("короткая строка", Measure, 500));
        Assert.Equal(["неделимоеслово"], DrawingRenderer.Wrap("неделимоеслово", Measure, 50));
    }

    [Fact]
    public void The_frame_of_a_sheet_is_never_cut_as_a_stray()
    {
        var cad = new CadDocument();
        // a dense cluster in the middle and a frame of four lines around it
        for (var i = 0; i < 1500; i++)
            cad.Entities.Add(new ACadSharp.Entities.Line { StartPoint = new CSMath.XYZ(150 + i % 100, 100 + i / 15, 0), EndPoint = new CSMath.XYZ(151 + i % 100, 100 + i / 15, 0) });
        cad.Entities.Add(new ACadSharp.Entities.Line { StartPoint = new CSMath.XYZ(0, 0, 0), EndPoint = new CSMath.XYZ(420, 0, 0) });
        cad.Entities.Add(new ACadSharp.Entities.Line { StartPoint = new CSMath.XYZ(420, 0, 0), EndPoint = new CSMath.XYZ(420, 297, 0) });
        cad.Entities.Add(new ACadSharp.Entities.Line { StartPoint = new CSMath.XYZ(420, 297, 0), EndPoint = new CSMath.XYZ(0, 297, 0) });
        cad.Entities.Add(new ACadSharp.Entities.Line { StartPoint = new CSMath.XYZ(0, 297, 0), EndPoint = new CSMath.XYZ(0, 0, 0) });
        // a sheet is drawn whole (the model path may cut far-away strays, which a thin frame could look like)
        using var bmp = SKBitmap.Decode(DrawingRenderer.RenderPng(cad.Entities, 1260, null, trimStrays: false));
        Assert.InRange((double)bmp.Width / bmp.Height, 1.35, 1.5);
    }

    [Fact]
    public void Formatting_codes_left_in_mtext_and_attributes_are_cleaned_in_the_extracted_texts()
    {
        var cad = new CadDocument();
        cad.Entities.Add(new MText { Value = "{\\fArial|b0;\\S1/2;} дюйма\\P\\W1.00;Сталь С345\\pxqc;Лист", InsertPoint = new CSMath.XYZ(0, 0, 0), Height = 3 });
        var text = string.Join("\n", DxfExtractor.ReadTexts(cad));
        Assert.Contains("1/2 дюйма", text);
        Assert.Contains("Сталь С345", text);
        Assert.Contains("Лист", text);
        Assert.DoesNotContain("\\", text);
        Assert.DoesNotContain("W1.00", text);
        Assert.DoesNotContain("xqc", text);
    }

    [Fact]
    public async Task A_broken_drawing_is_reported()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("bad.dxf"), "this is not a drawing");
        await Assert.ThrowsAsync<ExtractorException>(() => Read(dir.File("bad.dxf"), dir.Path));
    }
}

public class CadTextTests
{
    [Theory]
    [InlineData("6\"[152]%%C HSS", "6\"[152]Ø HSS")]
    [InlineData("\\A1;9T @ 11-{\\H0.7x;\\S1/4;}\"", "9T @ 11-1/4\"")]
    [InlineData("%%UPL-12 SECTION", "PL-12 SECTION")]
    [InlineData("Угол 45%%D, допуск %%P0,5", "Угол 45°, допуск ±0,5")]
    [InlineData("{\\fArial|b0|i0;Бетон}\\PКласс B25", "Бетон\nКласс B25")]
    [InlineData("Ось \\U+0414 и \\{скобки\\}", "Ось Д и {скобки}")]
    [InlineData("%%176C", "°C")]
    [InlineData("\\pxqc;Title", "Title")]
    [InlineData("\\pi is not a code", "\\pi is not a code")]
    [InlineData("plain text", "plain text")]
    public void Formatting_codes_are_removed_and_symbols_spelled_out(string raw, string expected) =>
        Assert.Equal(expected, CadText.Clean(raw));
}

public class ImageToolsTests
{
    [Fact]
    public void A_fax_tiff_is_decoded_page_by_page_with_its_resolution()
    {
        var data = File.ReadAllBytes(Paths.CorpusFile("images/fax_2pages.tif"));
        Assert.True(ImageTools.IsTiff(data));
        Assert.Equal(2, ImageTools.TiffPageCount(data));
        Assert.Equal(200, ImageTools.TiffDpi(data, 0), 1);
        using var page = ImageTools.DecodeOpaque(data);
        Assert.True(page.Width > 800 && page.Height > page.Width);
        var size = ImageTools.Size(data);
        Assert.Equal((page.Width, page.Height), size);
        var dark = 0;
        for (var y = 0; y < page.Height; y += 4)
            for (var x = 0; x < page.Width; x += 4)
                if (page.GetPixel(x, y).Red < 100) dark++;
        Assert.True(dark > 300, "the page should have text on it");
    }

    [Fact]
    public void The_pages_of_a_tiff_become_a_pdf_with_the_page_size_of_the_scan()
    {
        using var dir = new TempDir();
        var data = File.ReadAllBytes(Paths.CorpusFile("images/fax_2pages.tif"));
        var pdf = dir.File("pages.pdf");
        Assert.Equal(2, ImageTools.TiffToPdf(data, pdf));
        Assert.Equal(2, PdfTools.PageCount(pdf));
        var (w, h) = PdfTools.PageSize(pdf, 1);
        Assert.InRange(w * 200 / 72, 600, 3000);   // 200 dpi
        Assert.True(h > w);
    }

    [Fact]
    public void A_photo_stored_sideways_is_turned_upright_by_its_rotation_flag()
    {
        var upright = File.ReadAllBytes(Paths.CorpusFile("images/photo_page.jpg"));
        var sideways = File.ReadAllBytes(Paths.CorpusFile("images/photo_rotated.jpg"));
        Assert.False(ImageTools.NeedsNormalising(upright));
        Assert.True(ImageTools.NeedsNormalising(sideways));
        using var a = ImageTools.DecodeOpaque(upright);
        using var b = ImageTools.DecodeOpaque(sideways);
        Assert.Equal((a.Width, a.Height), (b.Width, b.Height));
        Assert.Equal((a.Width, a.Height), ImageTools.Size(sideways));
        // same picture: the mean difference of a coarse grey grid stays small (the file was re-compressed)
        double diff = 0; var n = 0;
        for (var y = 0; y < a.Height; y += 16)
            for (var x = 0; x < a.Width; x += 16) { diff += Math.Abs(a.GetPixel(x, y).Red - b.GetPixel(x, y).Red); n++; }
        Assert.True(diff / n < 25, $"mean difference {diff / n}");
    }

    [Theory]
    [InlineData(SKEncodedOrigin.TopRight)]
    [InlineData(SKEncodedOrigin.BottomRight)]
    [InlineData(SKEncodedOrigin.BottomLeft)]
    [InlineData(SKEncodedOrigin.LeftTop)]
    [InlineData(SKEncodedOrigin.RightTop)]
    [InlineData(SKEncodedOrigin.RightBottom)]
    [InlineData(SKEncodedOrigin.LeftBottom)]
    public void Every_exif_rotation_puts_the_marked_corner_back_where_it_belongs(SKEncodedOrigin origin)
    {
        // A 4x2 picture whose top-left pixel (as displayed) is red; stored the way a camera would store it.
        // Decoding must give back the red pixel at the top-left of the upright picture.
        var exifValue = origin switch
        {
            SKEncodedOrigin.TopRight => 2, SKEncodedOrigin.BottomRight => 3, SKEncodedOrigin.BottomLeft => 4,
            SKEncodedOrigin.LeftTop => 5, SKEncodedOrigin.RightTop => 6, SKEncodedOrigin.RightBottom => 7, _ => 8,
        };
        var jpeg = TestImages.ExifTagged(exifValue, out var storedSize);
        using var upright = ImageTools.DecodeOpaque(jpeg);
        var swapped = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        Assert.Equal(swapped ? (storedSize.Height, storedSize.Width) : (storedSize.Width, storedSize.Height), (upright.Width, upright.Height));
        // the marker lives in the first 16 x 16 block of the upright picture
        var c = upright.GetPixel(6, 6);
        Assert.True(c.Red > 150 && c.Green < 120 && c.Blue < 120, $"{origin}: expected red at the upright top-left, got {c}");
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
        Assert.Contains("EZRAG_DOCLING_URL", e.Message);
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

    [NeedsTesseractFact]
    public async Task A_multipage_fax_tiff_is_read_as_a_scanned_document()
    {
        using var dir = new TempDir();
        var doc = await Hub().ExtractAsync(Paths.CorpusFile("images/fax_2pages.tif"), dir.Path, new ExtractOptions());
        Assert.Equal(2, doc.Pages);
        Assert.Contains(doc.Warnings, w => w.Code == "tiff_pages");
        var text = string.Join("\n", doc.Blocks.Select(b => b.Text));
        Assert.Contains("огнестойкости", text);
        Assert.Contains("5589", text);
        Assert.Equal([1, 2], doc.Blocks.Where(b => b.Type == BlockType.PageImage).Select(b => b.Page!.Value).ToArray());
    }

    [NeedsTesseractFact]
    public async Task A_sideways_phone_photo_is_read_upright()
    {
        using var dir = new TempDir();
        var doc = await Hub().ExtractAsync(Paths.CorpusFile("images/photo_rotated.jpg"), dir.Path, new ExtractOptions());
        var text = string.Join("\n", doc.Blocks.Select(b => b.Text));
        Assert.Contains("Протокол", text);
        using var kept = SKBitmap.Decode(Path.Combine(dir.Path, "original.jpg"));
        Assert.True(kept.Height > kept.Width, "the stored picture must be upright");
    }

    [Fact]
    public async Task Docling_gets_the_upright_jpeg_for_a_sideways_photo_not_the_file_as_stored()
    {
        await using var serve = new FakeDoclingServe([]);
        await serve.StartAsync();
        serve.Answer("original.jpg", "notes.md");
        using var dir = new TempDir();
        var doc = await Hub(serve.Url).ExtractAsync(Paths.CorpusFile("images/photo_rotated.jpg"), dir.Path, new ExtractOptions { OcrEngine = "auto" });
        Assert.Contains("original.jpg", serve.Received);
        Assert.Equal("docling", doc.Parser);
    }

    [NeedsTesseractFact]
    public async Task A_table_that_docling_did_not_read_is_added_from_plain_tesseract()
    {
        // Docling "found" one word on a scanned table: the plain Tesseract text must be added
        var tiny = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(Paths.Fixtures, "notes.md.json")))!;
        tiny["texts"] = new System.Text.Json.Nodes.JsonArray(tiny["texts"]![0]!.DeepClone());
        tiny["texts"]![0]!["text"] = "Таблица";
        tiny["texts"]![0]!["orig"] = "Таблица";
        tiny["groups"] = new System.Text.Json.Nodes.JsonArray();
        tiny["body"]!["children"] = new System.Text.Json.Nodes.JsonArray(System.Text.Json.Nodes.JsonNode.Parse("""{"$ref": "#/texts/0"}"""));
        await using var serve = new FakeDoclingServe(new Dictionary<string, System.Text.Json.Nodes.JsonNode> { ["scan_table.png"] = tiny });
        await serve.StartAsync();
        using var dir = new TempDir();
        var doc = await Hub(serve.Url).ExtractAsync(Paths.CorpusFile("images/scan_table.png"), dir.Path, new ExtractOptions());
        Assert.Equal("docling", doc.Parser);
        Assert.Contains(doc.Warnings, w => w.Code == "ocr_supplemented");
        var text = string.Join("\n", doc.Blocks.Select(b => b.Text));
        Assert.Contains("Таблица", text);
        Assert.Contains("Двутавр", text);
    }

    [Theory]
    [InlineData(24, 18, true)]
    [InlineData(5000, 400, true)]
    [InlineData(19, 0, false)]
    [InlineData(11, 60, false)]
    [InlineData(80, 500, false)]
    public void A_pdf_page_is_a_drawing_when_it_has_many_paths_and_few_words(int paths, int words, bool drawing) =>
        Assert.Equal(drawing, PdfTools.LooksLikeDrawing(paths, words));

    [Fact]
    public void Drawing_pages_are_found_in_the_corpus_pdfs()
    {
        Assert.Equal([1], PdfTools.DrawingPages(Paths.CorpusFile("pdf/drawing_sheet.pdf"), 20));
        Assert.Empty(PdfTools.DrawingPages(Paths.CorpusFile("pdf/standard_text.pdf"), 20));
        Assert.Empty(PdfTools.DrawingPages(Paths.CorpusFile("pdf/scan_2pages.pdf"), 20));
        Assert.Empty(PdfTools.DrawingPages(Paths.CorpusFile("pdf/drawing_sheet.pdf"), 20, new HashSet<int> { 1 }));
    }
}

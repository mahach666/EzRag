using EzRag.Extract;
using EzRag.Tests.Support;

namespace EzRag.Tests;

public class ReportTemplateTests
{
    private static string Overview(ParsedDocument doc) => doc.Blocks.First(b => b.Type == BlockType.Text).Text;
    private static string Script(ParsedDocument doc) => doc.Blocks.First(b => b.Type == BlockType.Code && b.Meta["language"] == "csharp").Text;
    private static string Skeleton(ParsedDocument doc) => doc.Blocks.First(b => b.Type == BlockType.Code && b.Meta["language"] == "xml").Text;

    [Fact]
    public void A_repx_gets_an_outline_and_its_script_as_readable_code()
    {
        var doc = ReportTemplateExtractor.Read(Paths.CorpusFile("reports/chats_by_project.repx"), "chats_by_project");
        Assert.Equal("report-xtrareports", doc.Parser);
        Assert.Equal(BlockType.Heading, doc.Blocks[0].Type);
        Assert.Equal("chats_by_project", doc.Blocks[0].Text);

        var outline = Overview(doc);
        Assert.Contains("DevExpress XtraReports", outline);
        Assert.Contains("Project (\"Project\"), type RObject", outline); // the type is looked up in the object storage of the file
        Assert.Contains("GroupHeader1 (GroupHeaderBand, grouped by ParentId)", outline);
        Assert.Contains("MessagesDetailReport (DetailReportBand)", outline);
        Assert.Contains("label5: \"Сообщение\"", outline);
        Assert.Contains("tableCell1: \"[UserName]\"", outline); // a column shows a field
        Assert.Contains("DataSourceDemanded of PilotReport: PilotReport_DataSourceDemanded", outline);
        Assert.Contains("GetRealObject", outline);
        Assert.Contains("ReportDocument (class)", outline);

        var script = Script(doc);
        Assert.DoesNotContain("&#x", script);
        Assert.DoesNotContain("&gt;", script);
        Assert.Contains("\n", script); // real line breaks, not one long attribute
        Assert.Contains("LongRunning.Start(this, () => {", script);
        Assert.Contains(doc.Blocks, b => b.Type == BlockType.Code && b.Meta["language"] == "csharp");
    }

    [Fact]
    public void A_repx_shows_where_the_script_and_its_handlers_live_without_the_layout_noise()
    {
        var doc = ReportTemplateExtractor.Read(Paths.CorpusFile("reports/chats_by_project.repx"), "chats_by_project");
        var outline = Overview(doc);
        Assert.Contains("stored in the attribute ScriptsSource of the root element XtraReportsLayoutSerializer", outline);
        Assert.Contains("<Scripts OnDataSourceDemanded=\"PilotReport_DataSourceDemanded\" />", outline);

        var xml = Skeleton(doc);
        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<XtraReportsLayoutSerializer ", xml);
        Assert.Contains("ScriptsSource=\"(the C# script", xml); // the name of the attribute, not its escaped value
        Assert.DoesNotContain("LongRunning", xml);
        Assert.Contains("<Scripts Ref=", xml);
        Assert.Contains("OnDataSourceDemanded=\"PilotReport_DataSourceDemanded\"", xml);
        Assert.Contains("ControlType=\"DetailBand\"", xml);
        Assert.Contains("<ObjectStorage>", xml);
        Assert.Contains("Type=\"#Ref-", xml);
        Assert.Contains("styles left out", xml);
        Assert.DoesNotContain("Font=", xml);
        Assert.DoesNotContain("Padding=", xml);
        Assert.DoesNotContain("StylePriority", xml);
        Assert.True(xml.Length < 14_100);
        Assert.DoesNotContain("XtraReportsLayoutSerializer", Script(doc));
        System.Xml.Linq.XDocument.Parse(xml); // it stays well-formed XML
    }

    [Fact]
    public void A_frx_shows_the_script_element_and_the_start_attribute()
    {
        var doc = ReportTemplateExtractor.Read(Paths.CorpusFile("reports/selected_objects_with_children.frx"), "selected");
        Assert.Contains("stored in the element ScriptText of the root element Report as XML-escaped text, not in a CDATA section", Overview(doc));
        var xml = Skeleton(doc);
        Assert.Contains("StartReportEvent=\"_StartReport\"", xml);
        Assert.Contains("<ScriptText>(the C# script of the report as XML-escaped text, not a CDATA section; shown decoded as code)</ScriptText>", xml);
        Assert.Contains("<TableDataSource ", xml);
        Assert.Contains("<DataBand ", xml);
        Assert.DoesNotContain("BuildReportData", xml);
        Assert.DoesNotContain("Font=", xml);
        System.Xml.Linq.XDocument.Parse(xml);
    }

    [Fact]
    public void A_frx_gets_parameters_data_sources_totals_bands_and_its_script()
    {
        var doc = ReportTemplateExtractor.Read(Paths.CorpusFile("reports/selected_objects_with_children.frx"), "selected");
        Assert.Equal("report-fastreport", doc.Parser);
        var outline = Overview(doc);
        Assert.Contains("The report starts in script method _StartReport (the attribute StartReportEvent of the root element Report).", outline);
        Assert.Contains("source_types_names, type String, value ecm_doc", outline);
        Assert.Contains("Items: ParentId (String)", outline);
        Assert.Contains("SizeMb (Double)", outline);
        Assert.Contains("GroupCount (Count)", outline);
        Assert.Contains("GroupSize (Sum of [Items.SizeMb])", outline);
        Assert.Contains("GroupHeader1 (GroupHeaderBand, grouped by [Items.ParentId])", outline);
        Assert.Contains("Data1 (DataBand", outline);
        Assert.Contains("H1: \"Наименование\"", outline);
        Assert.Contains("Script methods: _StartReport", outline);
        Assert.Contains("ReportContainerKeeper.BuildReportData", Script(doc));
    }

    [Fact]
    public void Anything_that_is_not_a_report_template_is_refused_and_a_doctype_is_never_read()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("a.repx"), "<Other><x/></Other>");
        File.WriteAllText(dir.File("b.repx"), "<Report><ScriptText>");
        File.WriteAllText(dir.File("c.repx"), "<!DOCTYPE Report [<!ENTITY e SYSTEM \"file:///etc/passwd\">]><Report><ScriptText>&e;</ScriptText></Report>");
        foreach (var name in new[] { "a.repx", "b.repx", "c.repx" })
            Assert.Throws<ExtractorException>(() => ReportTemplateExtractor.Read(dir.File(name), "x"));
    }

    [Fact]
    public void A_template_without_a_script_still_has_its_outline()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("plain.frx"),
            "<Report><Dictionary><Parameter Name=\"Year\" DataType=\"System.Int32\"/></Dictionary><ReportPage Name=\"Page1\"><ReportTitleBand Name=\"T\"><TextObject Name=\"t1\" Text=\"Year [Year]\"/></ReportTitleBand></ReportPage></Report>");
        var doc = ReportTemplateExtractor.Read(dir.File("plain.frx"), "plain");
        Assert.DoesNotContain(doc.Blocks, b => b.Type == BlockType.Code && b.Meta["language"] == "csharp");
        Assert.Contains("Year, type Int32", Overview(doc));
        Assert.Contains("The template has no script.", Overview(doc));
    }

    [Fact]
    public async Task Templates_are_indexed_by_their_reader_found_by_the_words_of_the_script_and_a_broken_one_is_still_text()
    {
        using var dir = new TempDir();
        using var core = TestCore.Create(dir.Path);
        var repx = await TestCore.UploadAsync(core, "reports/chats_by_project.repx");
        var frx = await TestCore.UploadAsync(core, "reports/selected_objects_with_children.frx");
        var (broken, _) = await core.SaveUploadAsync("cut_off.repx", new MemoryStream("<XtraReportsLayoutSerializer ScriptsSource=\"int x;"u8.ToArray()));
        await TestCore.IndexAllAsync(core);

        Assert.Equal("code", FileKinds.Guess(".repx"));
        Assert.Equal("report-xtrareports", core.Db.GetFile(repx)!.Parser);
        Assert.Equal("report-fastreport", core.Db.GetFile(frx)!.Parser);
        var cut = core.Db.GetFile(broken)!;
        Assert.Equal("indexed", cut.Status);
        Assert.Equal("text", cut.Parser);
        Assert.Contains("report_read_as_text", cut.Warnings);

        var hits = await core.Search.SearchAsync("LoadMessages сообщения чата документа");
        Assert.Equal("reports/chats_by_project.repx", hits[0].File);
        Assert.All(core.Db.FileChunks(repx).Where(c => c.Kind == "code"), c => Assert.DoesNotContain("&#x", c.Text));
        Assert.Contains(core.Db.FileChunks(repx), c => c.Heading.EndsWith("Script (C#)"));
    }
}

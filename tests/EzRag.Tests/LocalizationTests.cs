using System.Text.Json;
using System.Text.RegularExpressions;
using EzRag.Indexing;
using EzRag.Tests.Support;

namespace EzRag.Tests;

/// <summary>
/// The web page is written in English and the English text is the key. Every other language is a table
/// "English text" -> "translation" in wwwroot/lang/&lt;code&gt;.json. These tests keep the tables complete and honest.
/// </summary>
public sealed partial class LocalizationTests
{
    private static readonly string[] Codes = ["en", "ru", "es", "pt", "fr", "de", "it", "zh-Hans", "ja", "ko"];

    private static readonly string WebRoot = Path.Combine(Paths.Root, "src", "EzRag.Server", "wwwroot");

    [GeneratedRegex(@"(?<![A-Za-z0-9_.])[tT]\(\s*(""(?:[^""\\]|\\.)*"")")]
    private static partial Regex TextCallRx();

    [GeneratedRegex(@"\{\w+\}")]
    private static partial Regex PlaceholderRx();

    [GeneratedRegex(@"\p{IsCyrillic}")]
    private static partial Regex CyrillicRx();

    [GeneratedRegex(@"[\p{IsHiragana}\p{IsKatakana}]")]
    private static partial Regex KanaRx();

    [GeneratedRegex(@"\p{IsHangulSyllables}")]
    private static partial Regex HangulRx();

    [GeneratedRegex(@"\p{IsCJKUnifiedIdeographs}")]
    private static partial Regex HanRx();

    /// <summary>Every text the page can show: the literals in t("...") and in the T("...") markers.</summary>
    private static List<string> Catalogue()
    {
        var source = File.ReadAllText(Path.Combine(WebRoot, "app.js"));
        var texts = new List<string>();
        foreach (Match m in TextCallRx().Matches(source))
        {
            var text = JsonSerializer.Deserialize<string>(m.Groups[1].Value)!;
            if (!texts.Contains(text)) texts.Add(text);
        }
        return texts;
    }

    private static Dictionary<string, string> Table(string code) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(WebRoot, "lang", code + ".json")))!;

    public static IEnumerable<object[]> Languages => Codes.Where(c => c != "en").Select(c => new object[] { c });

    [Fact]
    public void The_page_offers_the_same_ten_languages_as_NetIntelligentChat()
    {
        var list = JsonSerializer.Deserialize<List<Dictionary<string, string>>>(File.ReadAllText(Path.Combine(WebRoot, "lang", "languages.json")))!;
        Assert.Equal(Codes, list.Select(l => l["code"]).ToArray());
        Assert.All(list, l => Assert.False(string.IsNullOrWhiteSpace(l["name"])));
        Assert.Equal("English", list[0]["name"]);

        var files = Directory.GetFiles(Path.Combine(WebRoot, "lang"), "*.json").Select(Path.GetFileNameWithoutExtension).Order().ToArray();
        Assert.Equal(Codes.Where(c => c != "en").Append("languages").Order().ToArray(), files);
    }

    [Fact]
    public void The_catalogue_is_found_in_the_source()
    {
        var texts = Catalogue();
        Assert.True(texts.Count > 100, "the scan of app.js found only " + texts.Count + " texts");
        Assert.Contains("Upload documents, press Index, and connect your AI", texts);
        Assert.Contains("{n} page(s) have no readable text (scan or drawing). Connect a vision model in Settings.", texts);
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void Table_has_every_text_and_nothing_else(string code)
    {
        var table = Table(code);
        var texts = Catalogue();
        Assert.Empty(texts.Except(table.Keys));
        Assert.Empty(table.Keys.Except(texts));
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void Translations_keep_placeholders_and_layout(string code)
    {
        foreach (var (english, translation) in Table(code))
        {
            Assert.False(string.IsNullOrWhiteSpace(translation), $"{code}: empty translation of \"{english}\"");
            Assert.Equal(Placeholders(english), Placeholders(translation));
            Assert.Equal(english.Count(c => c == '\n'), translation.Count(c => c == '\n'));
            Assert.Equal(english.Length > 0 && char.IsWhiteSpace(english[^1]), translation.Length > 0 && char.IsWhiteSpace(translation[^1]));
            // Technical names must survive the translation.
            foreach (var token in new[] { "Docling", "Tesseract", "LibreOffice", "EZRAG_TOKEN", "docker compose", "Authorization: Bearer", "read_file", "list_files", "get_image", "MCP" })
                if (english.Contains(token, StringComparison.Ordinal))
                    Assert.True(translation.Contains(token, StringComparison.Ordinal), $"{code}: \"{token}\" is missing in the translation of \"{english}\"");
        }
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void Sentences_are_really_translated(string code)
    {
        // "Embeddings" is the same loanword in several languages; every real sentence has to differ.
        var untouched = Table(code).Where(p => p.Key.Length > 24 && p.Key == p.Value && !p.Key.StartsWith("Embeddings ", StringComparison.Ordinal)).Select(p => p.Key).ToList();
        Assert.Empty(untouched);
    }

    [Fact]
    public void Each_table_is_written_in_its_own_script()
    {
        Assert.Contains(Table("ru").Values, v => CyrillicRx().IsMatch(v));
        foreach (var code in Codes.Where(c => c is not "ru" and not "en"))
            Assert.DoesNotContain(Table(code).Values, v => CyrillicRx().IsMatch(v));

        Assert.True(Table("ja").Values.Count(v => KanaRx().IsMatch(v)) > 100);
        Assert.True(Table("ko").Values.Count(v => HangulRx().IsMatch(v)) > 100);
        Assert.True(Table("zh-Hans").Values.Count(v => HanRx().IsMatch(v)) > 100);
        Assert.DoesNotContain(Table("zh-Hans").Values, v => KanaRx().IsMatch(v) || HangulRx().IsMatch(v));
        Assert.DoesNotContain(Table("ko").Values, v => KanaRx().IsMatch(v));
    }

    [Fact]
    public void Code_and_page_are_written_in_English_only()
    {
        foreach (var name in new[] { "app.js", "app.css", "index.html" })
            Assert.DoesNotMatch(CyrillicRx(), File.ReadAllText(Path.Combine(WebRoot, name)));
    }

    [Fact]
    public void Every_note_the_server_can_raise_has_a_text_on_the_page()
    {
        var source = File.ReadAllText(Path.Combine(WebRoot, "app.js"));
        var coreDir = Path.Combine(Paths.Root, "src", "EzRag.Core");
        var codes = Directory.GetFiles(coreDir, "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"Warning\.Of\(""(\w+)""").Select(m => m.Groups[1].Value))
            .Distinct().Order().ToList();
        Assert.True(codes.Count >= 15);
        foreach (var code in codes)
            Assert.True(Regex.IsMatch(source, $@"\b{code}: T\("), $"app.js has no text for the note \"{code}\"");
    }

    [Fact]
    public void Stage_codes_of_the_server_are_known_to_the_page()
    {
        var source = File.ReadAllText(Path.Combine(WebRoot, "app.js"));
        Assert.Contains(Stages.Queued, source);
        Assert.Contains(Stages.Reading, source);
        Assert.Matches(@"^embedding \d+/\d+$", Stages.Embedding(3, 10));
        Assert.Matches(@"^describing \d+/\d+$", Stages.Describing(3, 10));
        Assert.Contains("embedding: T(", source);
        Assert.Contains("describing: T(", source);
    }

    private static string Placeholders(string text) =>
        string.Join(",", PlaceholderRx().Matches(text).Select(m => m.Value).Order());
}

using System.Text.Json;
using System.Text.RegularExpressions;
using EzRag.Models;
using EzRag.Tests.Support;

namespace EzRag.Tests;

public sealed class VisionPromptTests
{
    [Fact]
    public void Prompts_are_English_and_follow_the_language_of_the_picture_by_default()
    {
        foreach (var purpose in new[] { "figure", "page" })
        {
            var prompt = VisionPrompts.Build(purpose, VisionPrompts.Auto);
            Assert.DoesNotMatch(@"\p{IsCyrillic}", prompt);
            Assert.Contains("Write in the language of the text visible in the image (English if there is none).", prompt);
            Assert.Contains("EMPTY", prompt);
        }
        Assert.Contains("describe", VisionPrompts.Build("page", "auto"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Transcribe", VisionPrompts.Build("page", "auto"));
        Assert.Contains("at most 250 words", VisionPrompts.Build("figure", "auto"));
    }

    [Theory]
    [InlineData("ru", "Russian")]
    [InlineData("de", "German")]
    [InlineData("zh-Hans", "Simplified Chinese")]
    [InlineData("ZH-HANS", "Simplified Chinese")]
    [InlineData("ja", "Japanese")]
    public void A_chosen_language_is_named_in_the_prompt(string code, string name)
    {
        var prompt = VisionPrompts.Build("figure", code);
        // a small model must first say in full sentences what it sees, in the language that was asked for, and only then list labels
        Assert.Contains($"Write your answer in {name}. First say in two or three full {name} sentences what kind of picture this is and what it shows.", prompt);
        Assert.Contains("Then list every legible label, designation, dimension and number exactly as it appears.", prompt);
        Assert.Contains("answer with one word: EMPTY", prompt);
        Assert.DoesNotContain("language of the text visible", prompt);
        Assert.DoesNotMatch(@"\p{IsCyrillic}", prompt);

        // a page is a transcription, the language only matters for what is not text
        var page = VisionPrompts.Build("page", code);
        Assert.Contains($"Write in {name}, but copy text that is visible in the image exactly as it appears.", page);
        Assert.Contains("Transcribe", page);
    }

    [Theory]
    [InlineData("")]
    [InlineData("auto")]
    [InlineData("klingon")]
    public void An_unknown_language_means_the_language_of_the_picture(string code) =>
        Assert.Contains("language of the text visible", VisionPrompts.Build("figure", code));

    [Fact]
    public void The_languages_of_descriptions_are_the_languages_of_the_page()
    {
        var list = JsonSerializer.Deserialize<List<Dictionary<string, string>>>(
            File.ReadAllText(Path.Combine(Paths.Root, "src", "EzRag.Server", "wwwroot", "lang", "languages.json")))!;
        Assert.Equal(list.Select(l => l["code"]).Order(), VisionPrompts.LanguageNames.Keys.Order());
    }

    [Theory]
    [InlineData("EMPTY", true)]
    [InlineData("Empty.", true)]
    [InlineData("  empty! ", true)]
    [InlineData("", true)]
    [InlineData("A section drawing of a slab", false)]
    public void An_empty_answer_is_recognised(string answer, bool empty) => Assert.Equal(empty, VisionPrompts.IsEmptyAnswer(answer));

    [Fact]
    public void The_default_language_of_descriptions_is_automatic() =>
        Assert.Equal("auto", new EzRag.Config.VisionCfg().Language);

    [Fact]
    public void Embedding_text_marks_the_kind_in_English()
    {
        var figure = new EzRag.Storage.NewChunk { Kind = "figure", Text = "Section A-A" };
        Assert.Contains("[figure] Section A-A", EzRag.Text.Chunker.EmbeddingText(figure, "plan.dxf"));
        Assert.Matches(new Regex(@"^[^\p{IsCyrillic}]*$"), EzRag.Text.Chunker.EmbeddingText(figure, "plan.dxf"));
    }

    [Theory]
    [InlineData("Разрез А-А. Фундаментная плита h=400. Масштаб 1:50. Жилой дом № 5", "ru")]
    [InlineData("Шифр 21-ПЗ-АР Лист 3 Стадия Р Жилой дом № 5 Разрез 1-1 section A-A", "ru")]
    [InlineData("基础平面图 比例 1:50 底板厚度 400 毫米 钢筋混凝土 施工说明 第三页", "zh-Hans")]
    [InlineData("基礎平面図 縮尺 1:50 ひび割れ補修の施工説明書 ページ三 です。確認してください", "ja")]
    [InlineData("기초 평면도 축척 1:50 바닥판 두께 400 밀리미터 철근 콘크리트 시공 설명", "ko")]
    public void The_language_of_a_document_is_taken_from_its_own_text_when_one_script_dominates(string text, string expected) =>
        Assert.Equal(expected, VisionPrompts.LanguageFromText(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Section A-A, scale 1:50, foundation slab h=400, sheet 3 of 12, residential building")]
    [InlineData("Разрез")]
    [InlineData("Schnitt A-A Fundamentplatte Maßstab 1:50 Wohnhaus Nr. 5 Blatt 3 von 12")]
    public void Latin_text_and_short_text_leave_the_choice_to_the_model(string? text) =>
        Assert.Null(VisionPrompts.LanguageFromText(text));

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("auto", true)]
    [InlineData("klingon", true)]
    [InlineData("de", false)]
    [InlineData("ZH-HANS", false)]
    public void Only_auto_and_unknown_values_follow_the_text(string? setting, bool auto) =>
        Assert.Equal(auto, VisionPrompts.IsAuto(setting));
}

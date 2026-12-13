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
        Assert.Contains($"Write in {name}, but copy text that is visible in the image exactly as it appears.", prompt);
        Assert.DoesNotContain("language of the text visible", prompt);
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
}

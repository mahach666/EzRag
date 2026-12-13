using DocShelf.Text;

namespace DocShelf.Tests;

public class TextToolsTests
{
    [Fact]
    public void Standard_number_is_indexed_whole_and_in_parts()
    {
        var tokens = TextTools.Tokens("ГОСТ Р 21.101-2020");
        Assert.Contains("21_101_2020", tokens);
        Assert.Contains("21", tokens);
        Assert.Contains("101", tokens);
        Assert.Contains("2020", tokens);
        Assert.Contains("гост", tokens);
    }

    [Fact]
    public void Russian_word_forms_share_a_stem()
    {
        Assert.Equal(TextTools.Tokens("огнестойкость")[0], TextTools.Tokens("огнестойкости")[0]);
        Assert.Equal(TextTools.Tokens("арматура")[0], TextTools.Tokens("арматуры")[0]);
        Assert.Equal(TextTools.Tokens("проверяются")[0], TextTools.Tokens("проверяется")[0]);
    }

    [Fact]
    public void Yo_and_ye_are_the_same_letter()
    {
        Assert.Equal(TextTools.Tokens("приёмка"), TextTools.Tokens("приемка"));
    }

    [Fact]
    public void English_words_are_stemmed_too()
    {
        Assert.Equal(TextTools.Tokens("calculations")[0], TextTools.Tokens("calculation")[0]);
    }

    [Fact]
    public void Query_is_an_or_of_quoted_tokens_without_duplicates()
    {
        var q = TextTools.FtsQuery("бетон бетон и 21.101-2020");
        Assert.Equal(1, q.Split(" OR ").Count(t => t == "\"" + TextTools.Tokens("бетон")[0] + "\""));
        Assert.Contains("\"21_101_2020\"", q);
        Assert.DoesNotContain("\"и\"", q); // one-letter tokens carry nothing
    }

    [Fact]
    public void Quotes_cannot_break_the_fts_query()
    {
        var q = TextTools.FtsQuery("\"привет\" OR NEAR(мир)");
        Assert.DoesNotContain("\"\"", q);
    }

    [Fact]
    public void Clip_cuts_at_a_word_boundary()
    {
        var clipped = TextTools.Clip("один два три четыре пять", 12);
        Assert.Equal("один два…", clipped);
        Assert.Equal("коротко", TextTools.Clip("  коротко  ", 50));
    }
}

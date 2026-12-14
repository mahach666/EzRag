using EzRag.Text;

namespace EzRag.Tests;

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
    public void A_hyphenated_word_is_also_indexed_written_together_so_either_spelling_finds_either()
    {
        Assert.Contains(TextTools.Tokens("email")[0], TextTools.Tokens("e-mail"));
        Assert.Contains(TextTools.Tokens("email")[0], TextTools.Tokens("Outgoing E-mails"));
        Assert.Contains("mail", TextTools.Tokens("e-mail")); // the parts stay, a search for the second half still works
        Assert.Contains(TextTools.Tokens("online")[0], TextTools.Tokens("on-line"));
        Assert.Contains(TextTools.Tokens("интернетмагазин")[0], TextTools.Tokens("интернет-магазин"));
        var body = TextTools.FtsBody("Send every outgoing e-mail through the gateway.");
        foreach (var query in new[] { "email", "e-mail", "emails" })
            Assert.Contains(TextTools.Tokens(query).Last(), body.Split(' '));
    }

    [Fact]
    public void Codes_and_section_marks_are_not_joined()
    {
        Assert.Equal(["21_101_2020", "21", "101", "2020"], TextTools.Tokens("21.101-2020"));
        Assert.Equal(["а", "а"], TextTools.Tokens("А-А")); // a section mark is not a word
        Assert.DoesNotContain("a1b2", TextTools.Tokens("a1-b2")); // a part with a digit is a code, not a word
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
    public void A_snippet_shows_the_lines_that_matched_not_the_start_of_a_long_fragment()
    {
        var code = string.Join('\n', Enumerable.Range(1, 80).Select(i => i == 70 ? "var real = obj.Attributes[SystemAttributes.SHORTCUT_OBJECT_ID];" : $"var filler{i} = Step({i}); // nothing here"));
        var snippet = TextTools.Snippet(code, "ярлык SHORTCUT_OBJECT_ID в отчёте", 600);
        Assert.Contains("SHORTCUT_OBJECT_ID", snippet);
        Assert.StartsWith("…\n", snippet);
        Assert.True(snippet.Length <= 620);
        // what fits is returned as it is, and a query that matches nothing falls back to the start
        Assert.Equal("коротко", TextTools.Snippet("коротко", "что угодно", 600));
        Assert.StartsWith("var filler1 =", TextTools.Snippet(code, "совсем другое слово", 600));
        // the window with more of the query's words wins over one with a single repeated word
        var text = string.Join('\n', Enumerable.Range(1, 60).Select(i => i switch
        {
            5 => "apple apple apple apple",
            50 => "apple pear",
            _ => $"line {i} ............................................................",
        }));
        Assert.Contains("apple pear", TextTools.Snippet(text, "apple pear", 400));
    }

    [Fact]
    public void Clip_cuts_at_a_word_boundary()
    {
        var clipped = TextTools.Clip("один два три четыре пять", 12);
        Assert.Equal("один два…", clipped);
        Assert.Equal("коротко", TextTools.Clip("  коротко  ", 50));
    }
}

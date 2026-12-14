using EzRag.Extract;
using EzRag.Text;

namespace EzRag.Tests;

public class ChunkerTests
{
    private static Block H(string text, int level) => Block.Of(BlockType.Heading, text, null, level);
    private static Block T(string text, int? page = null) => Block.Of(BlockType.Text, text, page);

    [Fact]
    public void Heading_path_is_kept_for_each_chunk()
    {
        var chunks = Chunker.Build([H("Глава 1", 1), H("Бетон", 2), T("Класс бетона B25."), H("Арматура", 2), T("Класс арматуры А500С.")]);
        Assert.Equal(2, chunks.Count);
        Assert.Equal("Глава 1 › Бетон", chunks[0].Heading);
        Assert.Equal("Глава 1 › Арматура", chunks[1].Heading);
    }

    [Fact]
    public void A_heading_with_nothing_under_it_is_still_searchable()
    {
        // "Разрез А-А" is a caption of a drawing page: no text follows before the next heading of its rank, or the end
        var chunks = Chunker.Build([H("Альбом", 1), H("Разрез А-А", 2), H("Разрез Б-Б", 2), T("Отметка +3,600."), H("Узел 5", 2)]);
        Assert.Equal(3, chunks.Count);
        Assert.Equal("Разрез А-А", chunks[0].Text);
        Assert.Equal("Альбом", chunks[0].Heading);
        Assert.Equal("Отметка +3,600.", chunks[1].Text);
        Assert.Equal("Альбом › Разрез Б-Б", chunks[1].Heading);
        Assert.Equal("Узел 5", chunks[2].Text);
        Assert.Equal("Альбом", chunks[2].Heading);
    }

    [Fact]
    public void A_heading_followed_by_a_deeper_heading_or_content_does_not_get_a_chunk_of_its_own()
    {
        var chunks = Chunker.Build([H("Глава", 1), H("Раздел", 2), T("Текст раздела."), H("Другая глава", 1), Block.Of(BlockType.Table, "|a|\n|---|\n|1|")]);
        Assert.Equal(2, chunks.Count);
        Assert.Equal("Глава › Раздел", chunks[0].Heading);
        Assert.Equal("table", chunks[1].Kind);
        Assert.Equal("Другая глава", chunks[1].Heading);
    }

    [Fact]
    public void Short_paragraphs_are_merged_and_remember_their_pages()
    {
        var chunks = Chunker.Build([T("Первый абзац.", 1), T("Второй абзац.", 2), T("Третий абзац.", 2)]);
        var chunk = Assert.Single(chunks);
        Assert.Equal(1, chunk.PageFrom);
        Assert.Equal(2, chunk.PageTo);
        Assert.Contains("Второй", chunk.Text);
    }

    [Fact]
    public void Long_text_is_split_below_the_limit_and_neighbours_overlap()
    {
        var words = Enumerable.Range(1, 600).Select(i => $"слово{i}").ToArray();
        var text = string.Join(' ', words.Chunk(12).Select(c => string.Join(' ', c) + "."));
        var chunks = Chunker.Build([T(text)]);
        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c => Assert.True(c.Text.Length <= Chunker.MaxChars + 200));
        var seen = chunks.SelectMany(c => c.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Select(w => w.TrimEnd('.')).ToHashSet();
        Assert.All(words, w => Assert.Contains(w, seen)); // nothing is lost
        var firstTail = chunks[0].Text.Split(' ')[^1].TrimEnd('.');
        Assert.Contains(firstTail, chunks[1].Text); // the next chunk starts a little before the previous one ended
    }

    [Fact]
    public void A_big_table_is_split_by_rows_and_every_part_keeps_the_header()
    {
        var rows = Enumerable.Range(1, 400).Select(i => $"| Позиция {i} | {i * 3} |");
        var md = "| Название | Количество |\n| --- | --- |\n" + string.Join('\n', rows);
        var chunks = Chunker.Build([Block.Of(BlockType.Table, md)]);
        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c =>
        {
            Assert.Equal("table", c.Kind);
            Assert.StartsWith("| Название | Количество |", c.Text);
            Assert.True(c.Text.Length <= Chunker.TableMaxChars + 200);
        });
        Assert.Contains("Позиция 400", chunks[^1].Text);
    }

    [Fact]
    public void Code_is_split_in_overlapping_windows_with_line_numbers()
    {
        var code = string.Join('\n', Enumerable.Range(1, 200).Select(i => $"var x{i} = {i};"));
        var chunks = Chunker.Build([Block.Of(BlockType.Code, code)]);
        Assert.True(chunks.Count >= 3);
        Assert.Equal("1", chunks[0].Meta["line"]);
        Assert.True(int.Parse(chunks[1].Meta["line"]) < Chunker.CodeMaxLines); // overlap
        Assert.All(chunks, c => Assert.Equal("code", c.Kind));
    }

    [Fact]
    public void Code_windows_are_also_cut_by_size_so_long_lines_do_not_make_a_huge_chunk()
    {
        var code = string.Join('\n', Enumerable.Range(1, 60).Select(i => $"var value{i} = Compute({string.Join(", ", Enumerable.Range(0, 20).Select(j => $"argument{i}_{j}"))});"));
        Assert.True(code.Length > 4 * Chunker.CodeMaxChars);
        var chunks = Chunker.Build([Block.Of(BlockType.Code, code)]);
        Assert.True(chunks.Count >= 4);
        Assert.All(chunks, c => Assert.True(c.Text.Length <= Chunker.CodeMaxChars + 400, c.Text.Length.ToString()));
        Assert.Equal("1", chunks[0].Meta["line"]);
        // a single very long line is never cut
        var one = Chunker.Build([Block.Of(BlockType.Code, new string('x', 5000))]);
        Assert.Single(one);
    }

    [Fact]
    public void Described_figures_become_chunks_with_their_picture_and_empty_ones_do_not()
    {
        var withText = new Block { Type = BlockType.Figure, Text = "Разрез А-А", Page = 3, Image = "figures/f1.png" };
        var empty = new Block { Type = BlockType.Figure, Text = "  ", Page = 3, Image = "figures/f2.png" };
        var chunks = Chunker.Build([withText, empty]);
        var chunk = Assert.Single(chunks);
        Assert.Equal("figure", chunk.Kind);
        Assert.Equal("figures/f1.png", chunk.Image);
        Assert.Equal(3, chunk.PageFrom);
    }

    [Fact]
    public void Embedding_text_has_title_and_heading_but_shown_text_does_not()
    {
        var chunk = Chunker.Build([H("Раздел", 1), T("Содержимое.")], "Файл.docx").Single();
        Assert.DoesNotContain("Файл", chunk.Text);
        var embedded = Chunker.EmbeddingText(chunk, "Файл.docx");
        Assert.Contains("Файл.docx › Раздел", embedded);
        Assert.Contains("Содержимое.", embedded);
    }
}

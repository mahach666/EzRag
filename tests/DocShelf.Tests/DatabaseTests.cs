using DocShelf.Storage;
using DocShelf.Tests.Support;
using DocShelf.Text;

namespace DocShelf.Tests;

public class DatabaseTests
{
    private static NewChunk Chunk(string text, string kind = "text", string heading = "") => new() { Kind = kind, Text = text, Heading = heading };

    private static long AddIndexed(Database db, string name, params string[] texts)
    {
        var id = db.AddFile(name, Path.GetExtension(name), 10, "sha" + name);
        var chunks = texts.Select(t => Chunk(t)).ToList();
        db.ReplaceChunks(id, chunks, chunks.Select(c => TextTools.FtsBody(c.Text)).ToList(), null, "");
        db.FinishFile(id, "text", 0, chunks.Count, 0, "[]");
        return id;
    }

    [Fact]
    public void Added_files_get_increasing_ids_and_start_as_uploaded()
    {
        using var dir = new TempDir();
        using var db = new Database(dir.File("a.db"));
        var a = db.AddFile("a.txt", ".txt", 1, "x");
        var b = db.AddFile("b.txt", ".txt", 2, "y");
        Assert.True(b > a);
        Assert.Equal("uploaded", db.GetFile(a)!.Status);
        Assert.Equal(2, db.Counts().Files);
    }

    [Fact]
    public void Full_text_search_finds_stemmed_words_and_respects_filters()
    {
        using var dir = new TempDir();
        using var db = new Database(dir.File("a.db"));
        var one = AddIndexed(db, "one.txt", "Лифты проверяются раз в год.");
        var two = AddIndexed(db, "two.txt", "Армирование плиты выполняется стержнями А500С.");
        var hits = db.FtsSearch(TextTools.FtsQuery("проверка лифта"), 10);
        Assert.Single(hits);
        Assert.Equal(one, db.GetChunk(hits[0])!.FileId);
        Assert.Empty(db.FtsSearch(TextTools.FtsQuery("лифты"), 10, fileId: two));
        Assert.Single(db.FtsSearch(TextTools.FtsQuery("лифты"), 10, fileId: one, kind: "text"));
        Assert.Empty(db.FtsSearch(TextTools.FtsQuery("лифты"), 10, kind: "table"));
    }

    [Fact]
    public void Replacing_chunks_swaps_text_index_and_vectors_atomically()
    {
        using var dir = new TempDir();
        using var db = new Database(dir.File("a.db"));
        var id = db.AddFile("a.txt", ".txt", 1, "x");
        float[][] vectors = [[1f, 0f], [0f, 1f]];
        db.ReplaceChunks(id, [Chunk("старый текст"), Chunk("второй")], [TextTools.FtsBody("старый текст"), TextTools.FtsBody("второй")], vectors, "m1");
        Assert.Equal(2, db.LoadVectors("m1").Count);
        Assert.Equal(1, db.CountChunksWithoutVectors("m2") > 0 ? 1 : 0);

        db.ReplaceChunks(id, [Chunk("новый текст")], [TextTools.FtsBody("новый текст")], [[0.5f, 0.5f]], "m1");
        Assert.Single(db.FileChunks(id));
        Assert.Empty(db.FtsSearch(TextTools.FtsQuery("старый"), 5));
        Assert.Single(db.FtsSearch(TextTools.FtsQuery("новый"), 5));
        var loaded = Assert.Single(db.LoadVectors("m1"));
        Assert.Equal(8, loaded.Vec.Length); // two floats
    }

    [Fact]
    public void Deleting_a_file_removes_chunks_text_index_and_vectors()
    {
        using var dir = new TempDir();
        using var db = new Database(dir.File("a.db"));
        var id = db.AddFile("a.txt", ".txt", 1, "x");
        db.ReplaceChunks(id, [Chunk("удаляемый текст")], [TextTools.FtsBody("удаляемый текст")], [[1f]], "m");
        db.DeleteFile(id);
        Assert.Null(db.GetFile(id));
        Assert.Empty(db.FtsSearch(TextTools.FtsQuery("удаляемый"), 5));
        Assert.Empty(db.LoadVectors("m"));
        Assert.Equal(0, db.Counts().Chunks);
    }

    [Fact]
    public void Files_are_found_by_exact_name_or_by_a_part_even_with_special_characters_and_russian_case()
    {
        using var dir = new TempDir();
        using var db = new Database(dir.File("a.db"));
        db.AddFile("Нормы/ГОСТ_21.101.pdf", ".pdf", 1, "a");
        db.AddFile("Нормы/ГОСТ 100%.pdf", ".pdf", 1, "b");
        db.AddFile("other.txt", ".txt", 1, "c");
        Assert.Equal("Нормы/ГОСТ_21.101.pdf", db.FindFile("Нормы/ГОСТ_21.101.pdf")!.Name);
        Assert.Equal("Нормы/ГОСТ 100%.pdf", db.FindFile("100%")!.Name);
        Assert.Null(db.FindFile("%_")); // wildcards are literal
        Assert.Equal(2, db.FindFiles("гост", 5).Count);
        Assert.Equal("Нормы/ГОСТ_21.101.pdf", db.FindFile("21.101")!.Name);
    }

    [Fact]
    public void Version_changes_when_content_changes()
    {
        using var dir = new TempDir();
        using var db = new Database(dir.File("a.db"));
        var v0 = db.Version;
        var id = AddIndexed(db, "a.txt", "текст");
        Assert.True(db.Version > v0);
        var v1 = db.Version;
        db.DeleteFile(id);
        Assert.True(db.Version > v1);
    }

    [Fact]
    public void Cache_stores_and_overwrites_values()
    {
        using var dir = new TempDir();
        using var db = new Database(dir.File("a.db"));
        Assert.Null(db.CacheGet("k"));
        db.CachePut("k", "one");
        db.CachePut("k", "two");
        Assert.Equal("two", db.CacheGet("k"));
    }

    [Fact]
    public void Data_survives_reopening()
    {
        using var dir = new TempDir();
        var path = dir.File("a.db");
        using (var db = new Database(path)) AddIndexed(db, "a.txt", "сохранённый текст");
        using var again = new Database(path);
        Assert.Single(again.FtsSearch(TextTools.FtsQuery("сохранённый"), 5));
    }
}

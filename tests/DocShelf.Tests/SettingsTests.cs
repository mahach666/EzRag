using System.Text.Json.Nodes;
using DocShelf.Config;
using DocShelf.Tests.Support;

namespace DocShelf.Tests;

public class SettingsTests
{
    private static SettingsStore Store(TempDir dir, Dictionary<string, string>? env = null) =>
        new(dir.File("settings.json"), k => (env ?? []).GetValueOrDefault(k));

    [Fact]
    public void A_key_is_generated_once_revealed_once_and_survives_restart()
    {
        using var dir = new TempDir();
        var first = Store(dir);
        var key = first.Current.AccessKey;
        Assert.True(key.Length >= 24);
        Assert.Equal(key, first.RevealKeyOnce());
        Assert.Null(first.RevealKeyOnce()); // only the first browser gets it
        Assert.Equal(key, Store(dir).Current.AccessKey);
        Assert.Null(Store(dir).RevealKeyOnce());
    }

    [Fact]
    public void Rotating_the_key_changes_it_and_hands_out_the_new_one()
    {
        using var dir = new TempDir();
        var store = Store(dir);
        var old = store.Current.AccessKey;
        var fresh = store.RotateKey();
        Assert.NotEqual(old, fresh);
        Assert.Equal(fresh, store.Current.AccessKey);
    }

    [Fact]
    public void Public_view_never_contains_keys_only_whether_they_are_set()
    {
        using var dir = new TempDir();
        var store = Store(dir);
        store.Update(JsonNode.Parse("""{"embeddings":{"api_key":"sk-secret","base_url":"http://x/v1","model":"m","enabled":true}}""")!.AsObject());
        var view = store.PublicView().ToJsonString();
        Assert.DoesNotContain("sk-secret", view);
        Assert.DoesNotContain(store.Current.AccessKey, view);
        Assert.True(store.PublicView()["embeddings"]!["api_key_set"]!.GetValue<bool>());
    }

    [Fact]
    public void A_blank_api_key_in_a_patch_keeps_the_stored_key()
    {
        using var dir = new TempDir();
        var store = Store(dir);
        store.Update(JsonNode.Parse("""{"vision":{"api_key":"sk-one"}}""")!.AsObject());
        store.Update(JsonNode.Parse("""{"vision":{"api_key":"","model":"qwen"}}""")!.AsObject());
        Assert.Equal("sk-one", store.Current.Vision.ApiKey);
        Assert.Equal("qwen", store.Current.Vision.Model);
    }

    [Fact]
    public void The_access_key_cannot_be_changed_through_a_patch()
    {
        using var dir = new TempDir();
        var store = Store(dir);
        var key = store.Current.AccessKey;
        store.Update(JsonNode.Parse("""{"access_key":"hacked","key_revealed":false}""")!.AsObject());
        Assert.Equal(key, store.Current.AccessKey);
    }

    [Fact]
    public void Environment_values_win_lock_the_field_and_are_not_written_to_disk()
    {
        using var dir = new TempDir();
        var env = new Dictionary<string, string>
        {
            ["DOCSHELF_EMBED_URL"] = "http://ollama:11434/v1",
            ["DOCSHELF_EMBED_MODEL"] = "qwen3-embedding:0.6b",
            ["DOCSHELF_EMBED_QUERY_PREFIX"] = "Instruct: find\\nQuery: ",
            ["DOCSHELF_TOKEN"] = "fixed-token",
        };
        var store = Store(dir, env);
        Assert.Equal("fixed-token", store.Current.AccessKey);
        Assert.Equal("http://ollama:11434/v1", store.Current.Embeddings.BaseUrl);
        Assert.True(store.Current.Embeddings.Enabled);
        Assert.Equal("Instruct: find\nQuery: ", store.Current.Embeddings.QueryPrefix); // literal \n becomes a line break
        Assert.Contains("embeddings.base_url", store.LockedFields());
        Assert.Contains("access_key", store.LockedFields());

        store.Update(JsonNode.Parse("""{"embeddings":{"base_url":"http://evil/v1","document_prefix":"doc: "}}""")!.AsObject());
        Assert.Equal("http://ollama:11434/v1", store.Current.Embeddings.BaseUrl); // locked
        Assert.Equal("doc: ", store.Current.Embeddings.DocumentPrefix); // free field still works

        var file = File.ReadAllText(dir.File("settings.json"));
        Assert.DoesNotContain("ollama", file);
        Assert.DoesNotContain("fixed-token", file);
    }

    [Fact]
    public void Corrupt_settings_file_falls_back_to_defaults()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("settings.json"), "{ not json");
        var store = Store(dir);
        Assert.False(store.Current.AutoIndex);
        Assert.True(store.Current.AccessKey.Length > 0);
    }
}

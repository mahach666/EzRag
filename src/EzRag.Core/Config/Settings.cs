using System.Text.Json;
using System.Text.Json.Nodes;

namespace EzRag.Config;

/// <summary>An OpenAI-compatible HTTP endpoint (Ollama, OpenRouter, OpenAI, vLLM, ...).</summary>
public class Endpoint
{
    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public string ApiKey { get; set; } = "";

    public bool Ready => Enabled && BaseUrl.Length > 0 && Model.Length > 0;
}

public sealed class EmbeddingsCfg : Endpoint
{
    public string QueryPrefix { get; set; } = "";
    public string DocumentPrefix { get; set; } = "";
    /// <summary>0 = the model's default.</summary>
    public int Dimensions { get; set; }
}

public sealed class VisionCfg : Endpoint
{
    /// <summary>Language of the generated descriptions: "auto" (the language of the text in the picture) or an interface language code.</summary>
    public string Language { get; set; } = "auto";
    public bool DescribeFigures { get; set; } = true;
    /// <summary>Let the vision model read scanned or empty pages.</summary>
    public bool ReadPoorPages { get; set; } = true;
    /// <summary>Skip pictures smaller than this many pixels (icons, bullets).</summary>
    public int MinSide { get; set; } = 96;
}

public sealed class OcrCfg
{
    /// <summary>auto | tesseract | rapidocr | easyocr | off</summary>
    public string Engine { get; set; } = "auto";
    public string Languages { get; set; } = "rus,eng";
}

public sealed class Settings
{
    public string AccessKey { get; set; } = "";
    public bool KeyRevealed { get; set; }
    public bool AutoIndex { get; set; }
    public EmbeddingsCfg Embeddings { get; set; } = new();
    public VisionCfg Vision { get; set; } = new();
    public OcrCfg Ocr { get; set; } = new();
}

/// <summary>Thread-safe settings kept in a JSON file (mode 0600) with environment overrides.</summary>
public sealed class SettingsStore
{
    public const string EnvPrefix = "EZRAG_";

    // (section, property in snake_case) -> environment variable that overrides it and locks it in the UI
    private static readonly (string Section, string Name, string Env)[] EnvOverrides =
    [
        ("", "access_key", "TOKEN"),
        ("embeddings", "base_url", "EMBED_URL"),
        ("embeddings", "model", "EMBED_MODEL"),
        ("embeddings", "api_key", "EMBED_KEY"),
        ("embeddings", "query_prefix", "EMBED_QUERY_PREFIX"),
        ("embeddings", "document_prefix", "EMBED_DOCUMENT_PREFIX"),
        ("vision", "base_url", "VISION_URL"),
        ("vision", "model", "VISION_MODEL"),
        ("vision", "api_key", "VISION_KEY"),
        ("ocr", "engine", "OCR_ENGINE"),
        ("ocr", "languages", "OCR_LANGS"),
    ];

    private readonly object _lock = new();
    private readonly string _path;
    private readonly Func<string, string?> _env;
    private Settings _settings;

    public SettingsStore(string path, Func<string, string?>? env = null)
    {
        _path = path;
        _env = env ?? Environment.GetEnvironmentVariable;
        _settings = Load();
        EnsureKey();
    }

    public Settings Current
    {
        get { lock (_lock) return _settings; }
    }

    public Settings Update(JsonObject patch)
    {
        lock (_lock)
        {
            var node = JsonSerializer.SerializeToNode(_settings, Json.Options)!.AsObject();
            Merge(node, patch, "");
            var merged = node.Deserialize<Settings>(Json.Options) ?? throw new ArgumentException("Invalid settings");
            ApplyEnv(merged);
            _settings = merged;
            Save();
            return _settings;
        }
    }

    public IReadOnlyList<string> LockedFields() =>
        [.. EnvOverrides.Where(o => !string.IsNullOrEmpty(_env(EnvPrefix + o.Env)))
            .Select(o => o.Section.Length > 0 ? $"{o.Section}.{o.Name}" : o.Name)];

    /// <summary>Returns the access key on first run only (the first browser to ask gets it).</summary>
    public string? RevealKeyOnce()
    {
        lock (_lock)
        {
            if (_settings.KeyRevealed) return null;
            _settings.KeyRevealed = true;
            Save();
            return _settings.AccessKey;
        }
    }

    public string RotateKey()
    {
        lock (_lock)
        {
            _settings.AccessKey = NewKey();
            _settings.KeyRevealed = true;
            Save();
            return _settings.AccessKey;
        }
    }

    /// <summary>Settings for the browser: no keys, only whether they are set.</summary>
    public JsonObject PublicView()
    {
        var s = Current;
        var node = JsonSerializer.SerializeToNode(s, Json.Options)!.AsObject();
        node.Remove("access_key");
        node.Remove("key_revealed");
        foreach (var section in new[] { "embeddings", "vision" })
        {
            var obj = node[section]!.AsObject();
            var key = obj["api_key"]?.GetValue<string>() ?? "";
            obj.Remove("api_key");
            obj["api_key_set"] = key.Length > 0;
        }
        node["locked"] = new JsonArray([.. LockedFields().Select(x => (JsonNode)JsonValue.Create(x)!)]);
        return node;
    }

    private Settings Load()
    {
        var s = new Settings();
        if (File.Exists(_path))
        {
            try
            {
                s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(_path), Json.Options) ?? new Settings();
            }
            catch (Exception e) when (e is IOException or JsonException)
            {
                s = new Settings();
            }
        }
        ApplyEnv(s);
        return s;
    }

    private void ApplyEnv(Settings s)
    {
        foreach (var (section, name, env) in EnvOverrides)
        {
            var value = _env(EnvPrefix + env);
            if (string.IsNullOrEmpty(value)) continue;
            if (name.EndsWith("_prefix", StringComparison.Ordinal)) value = value.Replace("\\n", "\n");
            object target = section switch { "embeddings" => s.Embeddings, "vision" => s.Vision, "ocr" => s.Ocr, _ => s };
            var prop = target.GetType().GetProperties().First(p => Json.SnakeCase(p.Name) == name);
            prop.SetValue(target, value);
        }
        if (!string.IsNullOrEmpty(_env(EnvPrefix + "EMBED_URL")) && !string.IsNullOrEmpty(_env(EnvPrefix + "EMBED_MODEL")))
            s.Embeddings.Enabled = true;
        if (!string.IsNullOrEmpty(_env(EnvPrefix + "VISION_URL")) && !string.IsNullOrEmpty(_env(EnvPrefix + "VISION_MODEL")))
            s.Vision.Enabled = true;
    }

    private void EnsureKey()
    {
        lock (_lock)
        {
            if (_settings.AccessKey.Length == 0)
            {
                _settings.AccessKey = NewKey();
                _settings.KeyRevealed = false;
                Save();
            }
            else if (!string.IsNullOrEmpty(_env(EnvPrefix + "TOKEN")))
            {
                _settings.KeyRevealed = true; // chosen by the operator, nothing to reveal
            }
        }
    }

    private void Save()
    {
        // Values that come from the environment are never persisted: the file keeps the defaults for them.
        var node = JsonSerializer.SerializeToNode(_settings, Json.Options)!.AsObject();
        var defaults = JsonSerializer.SerializeToNode(new Settings(), Json.Options)!.AsObject();
        foreach (var (section, name, env) in EnvOverrides)
        {
            if (string.IsNullOrEmpty(_env(EnvPrefix + env))) continue;
            var from = section.Length > 0 ? defaults[section]!.AsObject() : defaults;
            var to = section.Length > 0 ? node[section]!.AsObject() : node;
            to[name] = from[name]?.DeepClone();
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, node.ToJsonString(Json.Pretty));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, _path, overwrite: true);
    }

    private void Merge(JsonObject target, JsonObject patch, string prefix)
    {
        foreach (var (key, value) in patch)
        {
            if (!target.ContainsKey(key)) continue;
            var full = prefix + key;
            if (LockedFields().Contains(full)) continue;
            if (key is "access_key" or "key_revealed") continue; // never editable through the generic patch
            if (target[key] is JsonObject child && value is JsonObject sub)
                Merge(child, sub, full + ".");
            else if (key == "api_key" && string.IsNullOrEmpty(value?.GetValue<string>()))
                continue; // blank means "keep the stored key"
            else
                target[key] = value?.DeepClone();
        }
    }

    private static string NewKey() =>
        Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
}

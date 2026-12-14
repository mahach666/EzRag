using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using EzRag.Config;

namespace EzRag.Models;

public interface IVision
{
    string ModelId { get; }
    /// <param name="purpose">"figure" for a picture or "page" for a whole page without readable text.</param>
    /// <param name="language">A language code that replaces the language setting for this picture (the indexer passes the language it
    /// worked out from the document's own text when the setting is "auto"); null keeps the setting.</param>
    Task<string> DescribeAsync(byte[] image, string purpose = "figure", CancellationToken ct = default, string? language = null);
}

public sealed class FakeVision : IVision
{
    public string ModelId => "fake-vision";

    public Task<string> DescribeAsync(byte[] image, string purpose = "figure", CancellationToken ct = default, string? language = null)
    {
        var (w, h) = ImageTools.Size(image) ?? (0, 0);
        var digest = Convert.ToHexString(SHA1.HashData(image))[..6].ToLowerInvariant();
        var lang = language is { Length: > 0 } ? $", language {language}" : "";
        return Task.FromResult($"Test description of a {purpose}: image {w}x{h}, code {digest}{lang}");
    }
}

public static partial class VisionPrompts
{
    /// <summary>Bump when the prompts change, so cached descriptions are made again.</summary>
    public const int Version = 3;

    /// <summary>The value of the language setting that follows the language of the text in the picture.</summary>
    public const string Auto = "auto";

    /// <summary>Interface language codes (the same set as the web page offers) and the English name the model is told.</summary>
    public static readonly IReadOnlyDictionary<string, string> LanguageNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = "English", ["ru"] = "Russian", ["es"] = "Spanish", ["pt"] = "Portuguese", ["fr"] = "French", ["de"] = "German",
        ["it"] = "Italian", ["zh-Hans"] = "Simplified Chinese", ["ja"] = "Japanese", ["ko"] = "Korean",
    };

    /// <summary>The instruction about the language of the answer: the language of the picture's own text, or a fixed one.</summary>
    public static string LanguageRule(string? language) =>
        language is { Length: > 0 } && LanguageNames.TryGetValue(language, out var name)
            ? $"Write in {name}, but copy text that is visible in the image exactly as it appears."
            : "Write in the language of the text visible in the image (English if there is none).";

    /// <summary>
    /// The language to ask for when the setting is "auto": small vision models do not follow "the language of the text in the image",
    /// so the indexer works it out from the text of the document itself. Returns an interface language code when one script clearly
    /// dominates (Cyrillic is taken as Russian), otherwise null and the model is left to decide (English when there is no text).
    /// </summary>
    public static string? LanguageFromText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        int letters = 0, cyrillic = 0, han = 0, kana = 0, hangul = 0;
        foreach (var c in text)
        {
            if (!char.IsLetter(c)) continue;
            letters++;
            if (c is >= '\u0400' and <= '\u04FF') cyrillic++;
            else if (c is >= '\u4E00' and <= '\u9FFF') han++;
            else if (c is >= '\u3040' and <= '\u30FF') kana++;
            else if (c is >= '\uAC00' and <= '\uD7AF' or >= '\u1100' and <= '\u11FF') hangul++;
        }
        if (letters < 20) return null;
        if (kana * 20 >= letters) return "ja";
        if (hangul * 5 >= letters) return "ko";
        if (cyrillic * 2 >= letters) return "ru";
        if (han * 10 >= letters * 3) return "zh-Hans";
        return null;
    }

    /// <summary>True when the setting follows the text in the picture (empty or unknown values behave the same way).</summary>
    public static bool IsAuto(string? language) => language is not { Length: > 0 } || !LanguageNames.ContainsKey(language);

    /// <param name="purpose">"figure" or "page".</param>
    public static string Build(string purpose, string? language)
    {
        var rule = LanguageRule(language);
        // Small models re-type the labels and ignore a language rule that is only a clause; a fixed language is asked for in plain words
        // first, and the description comes before the list of labels (this wording gave real descriptions with a 3B model).
        if (purpose != "page" && language is { Length: > 0 } && LanguageNames.TryGetValue(language, out var name))
            return "You help build a search index over documents. " +
                   $"Write your answer in {name}. First say in two or three full {name} sentences what kind of picture this is and what it shows. " +
                   "Then list every legible label, designation, dimension and number exactly as it appears. " +
                   "No preamble, at most 250 words. If it carries no meaning (logo, decoration, blank), answer with one word: EMPTY.";
        return purpose == "page"
            ? "This is a page of a document (scan, drawing or photo). Transcribe all legible text verbatim in reading order (tables as Markdown), " +
              "then describe non-text elements (diagrams, drawings, title blocks, stamps, signatures) in one or two sentences. " +
              $"{rule} No preamble. If the page is blank, answer with one word: EMPTY."
            : "You help build a search index over documents. Describe the image so it can be found by its description: what is shown, " +
              "its type (drawing, diagram, chart, table, photo, scan), every legible label, designation, dimension and number verbatim, " +
              $"axis titles and legend. {rule} No preamble, at most 250 words. If it carries no meaning (logo, decoration, blank), answer with one word: EMPTY.";
    }

    [GeneratedRegex(@"<think>.*?</think>", RegexOptions.Singleline)]
    private static partial Regex ThinkRx();

    public static string StripThink(string text) => ThinkRx().Replace(text, "");

    public static bool IsEmptyAnswer(string text)
    {
        var t = text.Trim();
        return t.Length == 0 || t.ToLowerInvariant().Trim('.', '!', ' ') is "empty";
    }
}

/// <summary>Any OpenAI-compatible /chat/completions endpoint that accepts images.</summary>
public sealed class OpenAiVision(VisionCfg cfg, HttpClient http) : IVision
{
    public string ModelId => cfg.Model;

    public async Task<string> DescribeAsync(byte[] image, string purpose = "figure", CancellationToken ct = default, string? language = null)
    {
        var (data, mime) = ImageTools.PrepareForModel(image);
        var url = cfg.BaseUrl.TrimEnd('/') + "/chat/completions";
        var body = new JsonObject
        {
            ["model"] = cfg.Model,
            ["max_tokens"] = purpose == "page" ? 1500 : 700,
            ["temperature"] = 0.1,
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = VisionPrompts.Build(purpose, language ?? cfg.Language) },
                        new JsonObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JsonObject { ["url"] = $"data:{mime};base64,{Convert.ToBase64String(data)}" },
                        },
                    },
                },
            },
        };
        Exception? last = null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
                if (cfg.ApiKey.Length > 0) req.Headers.Authorization = new("Bearer", cfg.ApiKey);
                using var resp = await http.SendAsync(req, ct);
                var code = (int)resp.StatusCode;
                if (code is 429 or 500 or 502 or 503 or 504) throw new RetryableException($"vision endpoint answered {code}");
                if (code >= 400) throw new ModelException(await ModelErrors.ShortAsync("vision", resp, ct));
                var json = await resp.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new ModelException("empty answer");
                var content = json["choices"]![0]!["message"]!["content"];
                var text = content is JsonArray parts
                    ? string.Join(' ', parts.Select(p => p?["text"]?.ToString() ?? ""))
                    : content?.ToString() ?? "";
                return VisionPrompts.StripThink(text).Trim();
            }
            catch (Exception e) when (e is HttpRequestException or RetryableException or NullReferenceException or InvalidOperationException or FormatException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                last = e;
                await Task.Delay(TimeSpan.FromSeconds(2.0 * (attempt + 1)), ct);
            }
            catch (ModelException e)
            {
                last = e;
                break;
            }
        }
        throw new ModelException($"Vision model failed: {last?.Message}");
    }
}

public static class ModelFactory
{
    public const string FakeUrl = "fake:";

    public static IEmbedder? Embedder(EmbeddingsCfg cfg, HttpClient http) =>
        !cfg.Ready ? null : cfg.BaseUrl.StartsWith(FakeUrl, StringComparison.Ordinal) ? new FakeEmbedder() : new OpenAiEmbedder(cfg, http);

    public static IVision? Vision(VisionCfg cfg, HttpClient http) =>
        !cfg.Ready ? null : cfg.BaseUrl.StartsWith(FakeUrl, StringComparison.Ordinal) ? new FakeVision() : new OpenAiVision(cfg, http);
}

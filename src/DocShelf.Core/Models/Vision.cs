using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DocShelf.Config;

namespace DocShelf.Models;

public interface IVision
{
    string ModelId { get; }
    /// <param name="purpose">"figure" for a picture or "page" for a whole page without readable text.</param>
    Task<string> DescribeAsync(byte[] image, string purpose = "figure", CancellationToken ct = default);
}

public sealed class FakeVision : IVision
{
    public string ModelId => "fake-vision";

    public Task<string> DescribeAsync(byte[] image, string purpose = "figure", CancellationToken ct = default)
    {
        var (w, h) = ImageTools.Size(image) ?? (0, 0);
        var digest = Convert.ToHexString(SHA1.HashData(image))[..6].ToLowerInvariant();
        return Task.FromResult($"Тестовое описание {purpose}: изображение {w}x{h}, код {digest}");
    }
}

public static partial class VisionPrompts
{
    public static readonly Dictionary<string, Dictionary<string, string>> Prompts = new()
    {
        ["ru"] = new()
        {
            ["figure"] = "Ты помогаешь строить поисковый индекс по документам. Опиши изображение так, чтобы его можно было найти по описанию: что изображено, тип (чертёж, схема, график, таблица, фото, скан, диаграмма), все различимые надписи, обозначения, размеры и числа дословно, подписи осей и легенду. Пиши по-русски, без вступлений, не больше 250 слов. Если изображение ничего не несёт по смыслу (логотип, декоративный элемент, пустое место), ответь одним словом: ПУСТО.",
            ["page"] = "Это страница документа (скан, чертёж или фото). Перепиши весь читаемый текст дословно в порядке чтения (таблицы оформи как Markdown), затем одной-двумя фразами опиши нетекстовые элементы: схемы, чертежи, штампы, печати, подписи. Без вступлений. Если на странице ничего нет, ответь: ПУСТО.",
        },
        ["en"] = new()
        {
            ["figure"] = "You help build a search index over documents. Describe the image so it can be found by its description: what is shown, its type (drawing, diagram, chart, table, photo, scan), every legible label, designation, dimension and number verbatim, axis titles and legend. No preamble, at most 250 words. If it carries no meaning (logo, decoration, blank), answer with one word: EMPTY.",
            ["page"] = "This is a page of a document (scan, drawing or photo). Transcribe all legible text verbatim in reading order (tables as Markdown), then describe non-text elements (diagrams, drawings, title blocks, stamps, signatures) in one or two sentences. No preamble. If the page is blank, answer: EMPTY.",
        },
    };

    [GeneratedRegex(@"<think>.*?</think>", RegexOptions.Singleline)]
    private static partial Regex ThinkRx();

    public static string StripThink(string text) => ThinkRx().Replace(text, "");

    public static bool IsEmptyAnswer(string text)
    {
        var t = text.Trim();
        return t.Length == 0 || t.ToLowerInvariant().Trim('.', '!', ' ') is "пусто" or "empty";
    }
}

/// <summary>Any OpenAI-compatible /chat/completions endpoint that accepts images.</summary>
public sealed class OpenAiVision(VisionCfg cfg, HttpClient http) : IVision
{
    public string ModelId => cfg.Model;

    public async Task<string> DescribeAsync(byte[] image, string purpose = "figure", CancellationToken ct = default)
    {
        var (data, mime) = ImageTools.PrepareForModel(image);
        var lang = VisionPrompts.Prompts.ContainsKey(cfg.Language) ? cfg.Language : "ru";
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
                        new JsonObject { ["type"] = "text", ["text"] = VisionPrompts.Prompts[lang][purpose] },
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

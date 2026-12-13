using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DocShelf.Config;
using DocShelf.Text;

namespace DocShelf.Models;

/// <summary>A model endpoint refused or failed; the message is shown to the user.</summary>
public class ModelException(string message) : Exception(message);

/// <summary>Temporary failure (rate limit, server hiccup): worth another attempt.</summary>
public sealed class RetryableException(string message) : ModelException(message);

public interface IEmbedder
{
    string ModelId { get; }
    Task<float[][]> EmbedDocumentsAsync(IReadOnlyList<string> texts, CancellationToken ct = default);
    Task<float[]> EmbedQueryAsync(string text, CancellationToken ct = default);
}

public static class Vec
{
    public static float[] Normalize(float[] v)
    {
        double sum = 0;
        foreach (var x in v) sum += (double)x * x;
        var norm = Math.Sqrt(sum);
        if (norm == 0) return v;
        var o = new float[v.Length];
        for (var i = 0; i < v.Length; i++) o[i] = (float)(v[i] / norm);
        return o;
    }

    public static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b) =>
        System.Numerics.Tensors.TensorPrimitives.Dot(a, b);
}

/// <summary>Deterministic hashing bag-of-words embedder: good enough to test the whole pipeline offline.</summary>
public sealed class FakeEmbedder(int dim = 256) : IEmbedder
{
    public string ModelId { get; } = $"fake-{dim}";

    private float[] One(string text)
    {
        var v = new float[dim];
        foreach (var t in TextTools.Tokens(text))
        {
            var h = BitConverter.ToUInt64(SHA256.HashData(Encoding.UTF8.GetBytes(t)), 0);
            v[(int)(h % (ulong)dim)] += 1f;
        }
        return Vec.Normalize(v);
    }

    public Task<float[][]> EmbedDocumentsAsync(IReadOnlyList<string> texts, CancellationToken ct = default) =>
        Task.FromResult(texts.Select(One).ToArray());

    public Task<float[]> EmbedQueryAsync(string text, CancellationToken ct = default) => Task.FromResult(One(text));
}

/// <summary>Any OpenAI-compatible /embeddings endpoint (Ollama, OpenAI, OpenRouter, vLLM, ...).</summary>
public sealed class OpenAiEmbedder(EmbeddingsCfg cfg, HttpClient http, int batch = 24) : IEmbedder
{
    public string ModelId { get; } = $"{cfg.Model}@{(cfg.Dimensions > 0 ? cfg.Dimensions.ToString() : "auto")}";

    private async Task<float[][]> PostAsync(IReadOnlyList<string> inputs, CancellationToken ct)
    {
        var url = cfg.BaseUrl.TrimEnd('/') + "/embeddings";
        var body = new JsonObject { ["model"] = cfg.Model, ["input"] = new JsonArray([.. inputs.Select(i => (JsonNode)JsonValue.Create(i)!)]) };
        if (cfg.Dimensions > 0) body["dimensions"] = cfg.Dimensions;
        Exception? last = null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
                if (cfg.ApiKey.Length > 0) req.Headers.Authorization = new("Bearer", cfg.ApiKey);
                using var resp = await http.SendAsync(req, ct);
                var code = (int)resp.StatusCode;
                if (code is 429 or 500 or 502 or 503 or 504) throw new RetryableException($"embeddings endpoint answered {code}");
                if (code >= 400) throw new ModelException(await ModelErrors.ShortAsync("embeddings", resp, ct));
                var json = await resp.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new ModelException("empty answer");
                var data = json["data"]!.AsArray().OrderBy(d => d!["index"]?.GetValue<int>() ?? 0).ToList();
                return [.. data.Select(d => d!["embedding"]!.AsArray().Select(x => x!.GetValue<float>()).ToArray())];
            }
            catch (Exception e) when (e is HttpRequestException or RetryableException or NullReferenceException or InvalidOperationException or FormatException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                last = e;
                await Task.Delay(TimeSpan.FromSeconds(1.5 * (attempt + 1)), ct);
            }
            catch (ModelException e)
            {
                last = e;
                break;
            }
        }
        throw new ModelException($"Embeddings failed: {last?.Message}");
    }

    public async Task<float[][]> EmbedDocumentsAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        var result = new List<float[]>();
        for (var i = 0; i < texts.Count; i += batch)
        {
            var part = texts.Skip(i).Take(batch).Select(t => cfg.DocumentPrefix + (t.Length > 8000 ? t[..8000] : t)).ToList();
            result.AddRange((await PostAsync(part, ct)).Select(Vec.Normalize));
        }
        return [.. result];
    }

    public async Task<float[]> EmbedQueryAsync(string text, CancellationToken ct = default) =>
        Vec.Normalize((await PostAsync([cfg.QueryPrefix + (text.Length > 2000 ? text[..2000] : text)], ct))[0]);
}

internal static class ModelErrors
{
    public static async Task<string> ShortAsync(string what, HttpResponseMessage r, CancellationToken ct)
    {
        var text = await r.Content.ReadAsStringAsync(ct);
        string detail = text;
        try
        {
            var node = JsonNode.Parse(text);
            var err = node?["error"];
            detail = err is JsonObject o ? o["message"]?.ToString() ?? err.ToJsonString() : err?.ToString() ?? text;
        }
        catch (System.Text.Json.JsonException)
        {
        }
        return $"{what} endpoint answered {(int)r.StatusCode}: {(detail.Length > 300 ? detail[..300] : detail)}";
    }
}

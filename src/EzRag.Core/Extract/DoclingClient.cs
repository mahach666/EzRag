using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace EzRag.Extract;

/// <summary>Talks to a docling-serve container (https://github.com/docling-project/docling-serve) over HTTP.</summary>
public sealed class DoclingClient(HttpClient http, string? baseUrl)
{
    public bool Configured => !string.IsNullOrWhiteSpace(baseUrl);

    /// <summary>
    /// Shortest and longest pause between two status checks of a running conversion. docling-serve is asked to hold the answer
    /// ("wait") but some versions answer at once, and without a pause the loop sent thousands of requests a minute.
    /// </summary>
    public TimeSpan MinPollInterval { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan MaxPollInterval { get; init; } = TimeSpan.FromSeconds(3);

    private Uri Url(string path) => new(baseUrl!.TrimEnd('/') + path);

    public async Task<bool> IsHealthyAsync(CancellationToken ct = default)
    {
        if (!Configured) return false;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(4));
            using var resp = await http.GetAsync(Url("/health"), cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    /// <summary>Converts one file and returns the DoclingDocument JSON. Uses the async API so long scans do not hit a request timeout.</summary>
    public async Task<JsonNode> ConvertAsync(string path, ExtractOptions opts, CancellationToken ct = default)
    {
        if (!Configured) throw new ExtractorException("Docling is not configured (set EZRAG_DOCLING_URL).");
        using var form = new MultipartFormDataContent();
        await using var stream = File.OpenRead(path);
        var file = new StreamContent(stream);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "files", Path.GetFileName(path));
        form.Add(new StringContent("json"), "to_formats");
        form.Add(new StringContent("embedded"), "image_export_mode");
        form.Add(new StringContent("true"), "include_images");
        form.Add(new StringContent("2.0"), "images_scale");
        foreach (var (key, value) in OcrFields(opts)) form.Add(new StringContent(value), key);

        JsonObject task;
        try
        {
            using var resp = await http.PostAsync(Url("/v1/convert/file/async"), form, ct);
            if (!resp.IsSuccessStatusCode) throw new ExtractorException($"Docling answered {(int)resp.StatusCode}: {Short(await resp.Content.ReadAsStringAsync(ct))}");
            task = await resp.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new ExtractorException("Docling returned an empty answer.");
        }
        catch (HttpRequestException e)
        {
            throw new ExtractorException($"Docling is not reachable: {e.Message}");
        }

        var id = task["task_id"]?.GetValue<string>() ?? throw new ExtractorException("Docling did not return a task id.");
        var deadline = DateTime.UtcNow + opts.Timeout;
        var interval = MinPollInterval;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (DateTime.UtcNow > deadline) throw new ExtractorException($"Docling did not finish within {opts.Timeout.TotalMinutes:0} minutes.");
            var status = task["task_status"]?.GetValue<string>() ?? "";
            if (status is "success" or "partial_success") break;
            if (status is "failure" or "skipped")
                throw new ExtractorException("Docling could not read this file: " + (task["error_message"]?.GetValue<string>() ?? task["failure"]?["message"]?.GetValue<string>() ?? status));
            var asked = DateTime.UtcNow;
            using var poll = await http.GetAsync(Url($"/v1/status/poll/{id}?wait=10"), ct);
            if (!poll.IsSuccessStatusCode) throw new ExtractorException($"Docling status check answered {(int)poll.StatusCode}.");
            task = await poll.Content.ReadFromJsonAsync<JsonObject>(ct) ?? task;
            // a server that held the request already paused; one that answered at once gets a growing pause (0.5 s, 0.75 s ... 3 s)
            var pause = interval - (DateTime.UtcNow - asked);
            interval = TimeSpan.FromTicks(Math.Min(MaxPollInterval.Ticks, (long)(interval.Ticks * 1.5)));
            if (pause > TimeSpan.Zero && task["task_status"]?.GetValue<string>() is not ("success" or "partial_success" or "failure" or "skipped"))
                await Task.Delay(pause, ct);
        }

        using var result = await http.GetAsync(Url($"/v1/result/{id}"), ct);
        if (!result.IsSuccessStatusCode) throw new ExtractorException($"Docling result answered {(int)result.StatusCode}.");
        var body = await result.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new ExtractorException("Docling returned an empty result.");
        return body["document"]?["json_content"] ?? throw new ExtractorException("Docling result has no JSON document.");
    }

    /// <summary>Maps our OCR settings to docling-serve form fields.</summary>
    public static List<(string Key, string Value)> OcrFields(ExtractOptions opts)
    {
        var fields = new List<(string, string)>();
        var engine = opts.OcrEngine.ToLowerInvariant();
        if (engine == "off")
        {
            fields.Add(("do_ocr", "false"));
            return fields;
        }
        fields.Add(("do_ocr", "true"));
        if (opts.ForceOcr) fields.Add(("force_ocr", "true"));
        var langs = opts.OcrLanguages.Replace(';', ',').Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var iso = new Dictionary<string, string> { ["rus"] = "ru", ["eng"] = "en" };
        if (engine is "rapidocr" or "easyocr")
        {
            fields.Add(("ocr_engine", engine));
            foreach (var l in langs) fields.Add(("ocr_lang", iso.GetValueOrDefault(l, l)));
        }
        else
        {
            // "auto" and "tesseract": the Docling image of this project ships Tesseract with Russian, and the
            // built-in default engines of docling-serve do not know Russian.
            // "tesseract" is the service's name for the Tesseract command line engine ("tesseract_cli" gets a 422).
            fields.Add(("ocr_engine", "tesseract"));
            foreach (var l in langs) fields.Add(("ocr_lang", l));
        }
        return fields;
    }

    private static string Short(string s) => s.Length > 300 ? s[..300] : s;
}

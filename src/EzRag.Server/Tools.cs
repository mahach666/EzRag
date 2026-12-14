// The parameter names are the tool contract that agents see (snake_case), so they are not renamed to C# style.
#pragma warning disable CA1707
using System.ComponentModel;
using System.Text;
using EzRag.Models;
using EzRag.Rules;
using EzRag.Storage;
using EzRag.Text;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace EzRag.Server;

/// <summary>The MCP endpoint: read-only tools an LLM agent uses to search and read the indexed documents.</summary>
[McpServerToolType]
public sealed class EzRagTools(EzRagCore core)
{
    public const string Instructions =
        "Private document library (regulations, standards, code samples, drawings, internal documents). " +
        "Workflow: call `search` with a natural-language question or exact terms (standard numbers, clause numbers, identifiers work well); " +
        "each result names the file and page. Use `read_file` to read more around a hit, `get_image` to look at the actual " +
        "picture/drawing/page when the text description is not enough, and `list_files` to see what is available. " +
        "The library is the primary source: when it covers the question, answer from it rather than from general knowledge, " +
        "and if the two disagree the library wins; when it has nothing on the topic, say so instead of guessing. " +
        "Always cite file and page in your answer.";

    /// <summary>Said when the library has files marked as rules: the rules themselves are fetched with get_rules (hosts cut long instructions).</summary>
    public static string RulesNotice(IReadOnlyList<string> ruleFiles) =>
        $"This library has standing rules ({string.Join(", ", ruleFiles.Take(5))}{(ruleFiles.Count > 5 ? $" and {ruleFiles.Count - 5} more" : "")}). " +
        "Before anything else in a conversation, call `get_rules` and follow what it returns. The rules are binding: " +
        "they apply to every action and every answer (writing, editing, reviewing, calculating), not only to questions about the documents, " +
        "and they come before anything found by `search`; documents found by `search` are reference material.";

    /// <summary>The instructions a client gets when it connects: the usage notes, and a pointer to the rules when there are any.</summary>
    public static string BuildInstructions(IReadOnlyList<string> ruleFiles) =>
        ruleFiles.Count == 0 ? Instructions : RulesNotice(ruleFiles) + " " + Instructions;

    public const string RulesDescription =
        "The standing rules of this library, set by its owner (documents marked as rules). Call it at the start of every conversation, " +
        "before answering or acting, and follow the result: the rules are binding, apply to every action and every answer, and come before " +
        "anything found by search. Returns \"" + RuleBook.None + "\" when there are none.";

    [McpServerTool(Name = "get_rules", ReadOnly = true)]
    [Description(RulesDescription)]
    public string GetRules(
        [Description("Longest text to return, in characters (1000-200000). Whole files only; files that do not fit are named at the end.")] int max_chars = RuleBook.DefaultMaxChars) =>
        core.Rules(max_chars).Text;

    [McpServerTool(Name = "search", ReadOnly = true)]
    [Description("Search the library by meaning and by exact words. Returns the best fragments with file and page.")]
    public async Task<string> Search(
        [Description("A question or keywords, in any language (Russian works best for Russian documents).")] string query,
        [Description("How many fragments to return (1-20).")] int limit = 8,
        [Description("Optional file name (or part of it) to search inside only that file.")] string? file = null,
        [Description("Optional filter: text, table, figure (pictures, drawings), code or page (scanned pages).")] string? kind = null,
        CancellationToken ct = default)
    {
        List<Search.Hit> hits;
        try
        {
            hits = await core.Search.SearchAsync(query, Math.Clamp(limit, 1, 20), file, kind, ct);
        }
        catch (ModelException e)
        {
            throw new McpException(e.Message);
        }
        if (hits.Count == 0) return $"Nothing found for: {query}";
        var sb = new StringBuilder();
        sb.Append("Found ").Append(hits.Count).Append(" fragment(s) for: ").Append(query).Append("\n\n");
        for (var i = 0; i < hits.Count; i++)
        {
            var h = hits[i];
            var where = h.File;
            if (h.PageFrom is { } from and > 0)
                where += $", p. {from}" + (h.PageTo is { } to && to != from ? $"-{to}" : "");
            var head = h.Heading.Length > 0 ? $" · {h.Heading}" : "";
            var img = h.Image.Length > 0 ? $" · picture available: get_image(chunk_id={h.ChunkId})" : "";
            sb.Append($"[{i + 1}] {where}{head} · {h.Kind} · chunk {h.ChunkId}{img}\n");
            sb.Append(TextTools.Snippet(h.Text, query, 1200)).Append("\n\n");
        }
        return sb.ToString().Trim();
    }

    [McpServerTool(Name = "read_file", ReadOnly = true)]
    [Description("Read the indexed text of a file in order (optionally one page), to get context around a search hit.")]
    public string ReadFile(
        [Description("File name as shown by list_files (a part of the name is enough if it is unique).")] string file,
        [Description("Only this page (1-based), when the file has pages.")] int? page = null,
        [Description("Character offset to continue reading a long file.")] int offset = 0,
        [Description("Maximum characters to return (up to 30000).")] int max_chars = 12000)
    {
        var row = Resolve(file, 5);
        if (row.Status != "indexed") throw new McpException($"The file is not indexed yet (status: {row.Status}).");
        IEnumerable<ChunkRow> chunks = core.Db.FileChunks(row.Id);
        if (page is { } p)
            chunks = chunks.Where(c => c.PageFrom is { } from && from <= p && p <= (c.PageTo ?? from));
        var lastHeading = "";
        var text = string.Join("\n\n", chunks.Select(c =>
        {
            // show the section path whenever it changes, so a reader sees where a passage sits
            var heading = c.Heading.Length > 0 && c.Heading != lastHeading ? $"## {c.Heading}\n" : "";
            lastHeading = c.Heading;
            return $"{heading}[{c.Kind}{(c.PageFrom is > 0 ? $", p. {c.PageFrom}" : "")}] {c.Text}";
        }));
        if (text.Length == 0) return page is not null ? "No text on that page." : "The file has no text.";
        var maxChars = Math.Clamp(max_chars, 500, 30000);
        offset = Math.Clamp(offset, 0, text.Length);
        var part = text.Substring(offset, Math.Min(maxChars, text.Length - offset));
        var tail = text.Length - (offset + part.Length);
        if (tail > 0) part += $"\n\n… {tail} more characters; continue with offset={offset + part.Length}.";
        return part;
    }

    [McpServerTool(Name = "list_files", ReadOnly = true)]
    [Description("List the files in the library with their type, pages and indexing status.")]
    public string ListFiles([Description("Only files whose name contains this text.")] string? contains = null)
    {
        var rows = core.Db.ListFiles();
        if (!string.IsNullOrEmpty(contains)) rows = [.. rows.Where(r => r.Name.Contains(contains, StringComparison.OrdinalIgnoreCase))];
        if (rows.Count == 0) return string.IsNullOrEmpty(contains) ? "The library is empty." : "No files match.";
        var lines = rows.Take(300).Select(r => $"- {r.Name} ({r.Status}{(r.Pages > 0 ? $", {r.Pages} p." : "")}, {r.ChunkCount} fragments)").ToList();
        if (rows.Count > 300) lines.Add($"… and {rows.Count - 300} more");
        return string.Join("\n", lines);
    }

    [McpServerTool(Name = "get_image", ReadOnly = true)]
    [Description("Return a picture to look at: the figure/drawing/page behind a search hit, or a page of a PDF. Use chunk_id from a search result that says a picture is available, or give file and page.")]
    public ContentBlock GetImage(
        [Description("Fragment id from a search result.")] long? chunk_id = null,
        [Description("File name (for a page of a PDF or a picture).")] string? file = null,
        [Description("Page number, 1-based.")] int? page = null)
    {
        (byte[] Data, string Mime)? image;
        if (chunk_id is { } id)
        {
            image = core.ChunkImage(id) ?? throw new McpException("That fragment has no picture.");
        }
        else if (!string.IsNullOrEmpty(file) && page is { } p)
        {
            var row = Resolve(file, 2);
            try { image = core.PageImage(row, p); }
            catch (Exception e) when (e is KeyNotFoundException or Extract.ExtractorException or ArgumentException or InvalidOperationException) { throw new McpException(e.Message); }
        }
        else throw new McpException("Give chunk_id, or file and page.");
        var (jpeg, mime) = ImageTools.PrepareForModel(image.Value.Data, 1600);
        return ImageContentBlock.FromBytes(jpeg, mime);
    }

    private FileRow Resolve(string file, int listMax)
    {
        var row = core.Db.GetFileByName(file);
        if (row is not null) return row;
        var like = core.Db.FindFiles(file, listMax);
        return like.Count switch
        {
            1 => like[0],
            0 => throw new McpException($"No such file: {file}"),
            _ => throw new McpException("Several files match: " + string.Join("; ", like.Select(r => r.Name))),
        };
    }
}

/// <summary>The rules as an MCP resource, for clients that let a person attach a resource to a conversation.</summary>
[McpServerResourceType]
public sealed class EzRagResources(EzRagCore core)
{
    public const string RulesUri = "ezrag://rules";

    [McpServerResource(UriTemplate = RulesUri, Name = "Library rules", MimeType = "text/markdown")]
    [Description("The standing rules of this library: binding for every action and answer.")]
    public TextResourceContents Rules() => new() { Uri = RulesUri, MimeType = "text/markdown", Text = core.Rules().Text };
}

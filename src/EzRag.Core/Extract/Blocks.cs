using System.Text.Json;
using EzRag.Config;

namespace EzRag.Extract;

/// <summary>Block types produced by extractors.</summary>
public static class BlockType
{
    public const string Heading = "heading";
    public const string Text = "text";
    public const string Table = "table";
    public const string Code = "code";
    /// <summary>A picture, drawing or diagram; <see cref="Block.Image"/> is a path relative to the output directory.</summary>
    public const string Figure = "figure";
    /// <summary>A whole page without readable text (a scan); <see cref="Block.Image"/> holds its render.</summary>
    public const string PageImage = "page_image";
}

public sealed class Block
{
    public string Type { get; set; } = BlockType.Text;
    public string Text { get; set; } = "";
    /// <summary>Headings: 1..6.</summary>
    public int Level { get; set; }
    public int? Page { get; set; }
    /// <summary>Relative path under the file's derived directory.</summary>
    public string Image { get; set; } = "";
    public Dictionary<string, string> Meta { get; set; } = [];

    public static Block Of(string type, string text, int? page = null, int level = 0) =>
        new() { Type = type, Text = text, Page = page, Level = level };
}

/// <summary>A note shown next to a file. The code lets the web page show it in the user's language.</summary>
public sealed class Warning
{
    public string Code { get; set; } = "";
    public string Text { get; set; } = "";
    public Dictionary<string, string> Args { get; set; } = [];

    public static Warning Of(string code, string text, params (string Key, string Value)[] args) =>
        new() { Code = code, Text = text, Args = args.ToDictionary(a => a.Key, a => a.Value) };
}

public sealed class ParsedDocument
{
    public List<Block> Blocks { get; set; } = [];
    public string Parser { get; set; } = "";
    public int Pages { get; set; }
    public List<Warning> Warnings { get; set; } = [];

    public string ToJson() => JsonSerializer.Serialize(this, Json.Options);
    public static ParsedDocument FromJson(string raw) =>
        JsonSerializer.Deserialize<ParsedDocument>(raw, Json.Options) ?? throw new InvalidDataException("empty cache entry");
}

public sealed class ExtractOptions
{
    public string OcrEngine { get; init; } = "auto";
    public string OcrLanguages { get; init; } = "rus,eng";
    public bool ForceOcr { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(20);
}

/// <summary>The file could not be read; the message is shown to the user.</summary>
public class ExtractorException(string message) : Exception(message);

/// <summary>Nothing here knows how to read this kind of file.</summary>
public sealed class UnsupportedException(string message) : ExtractorException(message);

public static class FileKinds
{
    public static readonly HashSet<string> Images = [".png", ".jpg", ".jpeg", ".tif", ".tiff", ".bmp", ".gif", ".webp"];
    public static readonly HashSet<string> Plain = [".txt", ".log", ".md", ".markdown", ".rst", ".csv", ".tsv"];
    public static readonly HashSet<string> Code =
    [
        ".py", ".cs", ".csproj", ".sln", ".js", ".mjs", ".ts", ".tsx", ".jsx", ".java", ".kt", ".go", ".rs", ".c", ".h", ".cpp",
        ".hpp", ".cc", ".sql", ".sh", ".bash", ".ps1", ".bat", ".cmd", ".json", ".jsonl", ".yaml", ".yml", ".toml", ".ini", ".cfg",
        ".conf", ".xml", ".xaml", ".config", ".props", ".targets", ".css", ".scss", ".lua", ".php", ".rb", ".swift", ".dart", ".vb",
        ".bas", ".pas", ".dpr", ".r", ".m", ".gradle", ".cmake", ".dockerfile", ".proto", ".graphql", ".razor", ".cshtml", ".vue",
        ".svelte",
    ];
    /// <summary>Formats sent to Docling.</summary>
    public static readonly HashSet<string> Docling =
    [
        ".pdf", ".docx", ".pptx", ".xlsx", ".html", ".htm", ".xhtml", ".epub", ".adoc", ".asciidoc", ".tex", ".latex", ".vtt",
        ".png", ".jpg", ".jpeg", ".tif", ".tiff", ".bmp", ".gif", ".webp",
    ];
    /// <summary>Old Office formats are converted by LibreOffice to the modern equivalent first.</summary>
    public static readonly Dictionary<string, string> LegacyOffice = new()
    {
        [".doc"] = "docx", [".dot"] = "docx", [".rtf"] = "docx", [".odt"] = "docx", [".wpd"] = "docx",
        [".xls"] = "xlsx", [".xlsm"] = "xlsx", [".ods"] = "xlsx", [".ppt"] = "pptx", [".pps"] = "pptx", [".odp"] = "pptx",
    };
    public static readonly HashSet<string> Drawings = [".dxf", ".dwg"];
    /// <summary>Report templates of Pilot: DevExpress XtraReports and FastReport. XML, but read by their own reader.</summary>
    public static readonly HashSet<string> ReportTemplates = [".repx", ".frx"];

    /// <summary>Coarse kind shown in the file list (the web page has a label for each).</summary>
    public static string Guess(string ext)
    {
        ext = ext.ToLowerInvariant();
        if (Images.Contains(ext)) return "image";
        if (Drawings.Contains(ext)) return "drawing";
        if (Code.Contains(ext) || ReportTemplates.Contains(ext)) return "code";
        if (Plain.Contains(ext)) return "text";
        if (ext == ".pdf") return "pdf";
        if (Docling.Contains(ext) || LegacyOffice.ContainsKey(ext)) return "document";
        return "other";
    }
}

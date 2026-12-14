using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace EzRag.Extract;

/// <summary>
/// Report templates of Pilot: DevExpress XtraReports (<c>.repx</c>) and FastReport (<c>.frx</c>). Both are XML, and read as plain
/// text they are nearly useless: a <c>.repx</c> keeps the whole C# script in one attribute with every line break written as
/// <c>&amp;#xD;&amp;#xA;</c>, the layout is pages of style noise, and a chunk may start in the middle of a method.
/// This reader gives a template what a person looks at first: an outline (parameters, calculated fields, data members, bands,
/// the texts and field bindings of the page, the event handlers and the methods of the script), the skeleton of the XML (the
/// names of the elements and attributes that wire the template together, without the layout noise) and then the script itself
/// as readable code. The skeleton matters to a model that has to write a new template: without it the model knows what a ready
/// report says but not where in the file it is written (it invents element names, and the script never runs).
/// </summary>
public sealed partial class ReportTemplateExtractor : IExtractor
{
    private const long MaxBytes = 64L * 1024 * 1024;
    private const int MaxListed = 100;
    private const int MaxScriptChars = 400_000;

    public string Name => "report";

    public Task<ParsedDocument> ExtractAsync(string path, string outDir, ExtractOptions opts, CancellationToken ct) =>
        Task.FromResult(Read(path, Path.GetFileNameWithoutExtension(path)));

    /// <param name="title">The name of the report: the file name without the extension.</param>
    /// <exception cref="ExtractorException">The file is not XML or not a report template.</exception>
    public static ParsedDocument Read(string path, string title)
    {
        if (new FileInfo(path).Length > MaxBytes) throw new ExtractorException("File is too large to read as a report template.");
        XDocument doc;
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            doc = XDocument.Load(reader);
        }
        catch (XmlException e)
        {
            throw new ExtractorException($"The report template is not valid XML: {e.Message}");
        }
        var root = doc.Root ?? throw new ExtractorException("The report template is empty.");
        return root.Name.LocalName switch
        {
            "XtraReportsLayoutSerializer" => Repx(root, title),
            "Report" => Frx(root, title),
            _ => throw new ExtractorException($"This XML is not a report template (the root element is <{root.Name.LocalName}>)."),
        };
    }

    // -- DevExpress XtraReports -----------------------------------------------------------------------
    private static ParsedDocument Repx(XElement root, string title)
    {
        var script = root.Attribute("ScriptsSource")?.Value ?? "";
        var types = (root.Element("ObjectStorage")?.Elements() ?? [])
            .Where(e => e.Attribute("Ref") is not null)
            .GroupBy(e => e.Attribute("Ref")!.Value).ToDictionary(g => g.Key, g => g.First().Attribute("Content")?.Value ?? "");

        var lines = new List<string>
        {
            $"Pilot report template, DevExpress XtraReports (.repx). {PageLine(root)}",
        };
        var handlers = root.Descendants("Scripts").SelectMany(s => s.Attributes().Where(a => a.Name.LocalName.StartsWith("On", StringComparison.Ordinal))
            .Select(a => (Event: a.Name.LocalName[2..], Owner: OwnerName(s), Attribute: a))).ToList();
        if (script.Length > 0)
            lines.Add("The C# script is stored in the attribute ScriptsSource of the root element XtraReportsLayoutSerializer (XML-escaped, as one attribute), not in an element; it is shown decoded below.");
        if (handlers.Count > 0)
        {
            var first = handlers[0].Attribute;
            lines.Add($"The script methods that run on events are named by On<Event> attributes of Scripts elements, for example <Scripts {first.Name.LocalName}=\"{first.Value}\" />, a child of the report or of a control; they are not attributes of the root element.");
        }
        if (root.Descendants("ExpressionBindings").Any())
            lines.Add("A control shows data through ExpressionBindings items (EventName, PropertyName, Expression); a parameter type is an ObjectStorage item referenced as Type=\"#Ref-N\".");

        var parameters = (root.Element("Parameters")?.Elements() ?? []).Select(p =>
        {
            var type = p.Attribute("Type")?.Value ?? "";
            if (type.StartsWith("#Ref-", StringComparison.Ordinal) && types.TryGetValue(type[5..], out var resolved)) type = resolved;
            var description = p.Attribute("Description")?.Value;
            return $"{p.Attribute("Name")?.Value}" + (string.IsNullOrEmpty(description) ? "" : $" (\"{description}\")") + $", type {Last(type)}"
                + (p.Attribute("Visible")?.Value == "false" ? ", hidden" : "");
        }).ToList();
        Section(lines, "Parameters", parameters);

        var fields = (root.Element("CalculatedFields")?.Elements() ?? []).Select(f =>
        {
            var handler = f.Descendants("Scripts").Select(s => s.Attribute("OnGetValue")?.Value).FirstOrDefault(v => v is not null);
            var expression = f.Attribute("Expression")?.Value;
            return $"{f.Attribute("Name")?.Value} ({f.Attribute("FieldType")?.Value ?? "String"}"
                + (f.Attribute("DataMember") is { } dm ? $", data member {dm.Value}" : "") + ")"
                + (handler is not null ? $", value computed by script method {handler}" : "")
                + (!string.IsNullOrEmpty(expression) ? $", expression {expression}" : "");
        }).ToList();
        Section(lines, "Calculated fields", fields);

        var bands = root.Descendants().Where(e => (e.Attribute("ControlType")?.Value ?? "").EndsWith("Band", StringComparison.Ordinal)).Select(b =>
        {
            var groups = b.Element("GroupFields")?.Elements().Select(g => g.Attribute("FieldName")?.Value).Where(v => !string.IsNullOrEmpty(v)).ToList() ?? [];
            return $"{b.Attribute("Name")?.Value} ({b.Attribute("ControlType")!.Value}"
                + (b.Attribute("DataMember") is { } dm ? $", data member {dm.Value}" : "")
                + (groups.Count > 0 ? $", grouped by {string.Join(", ", groups)}" : "") + ")";
        }).ToList();
        Section(lines, "Bands", bands);

        var texts = new List<string>();
        foreach (var e in root.Descendants().Where(e => (e.Attribute("ControlType")?.Value ?? "").StartsWith("XR", StringComparison.Ordinal)))
        {
            var text = e.Attribute("Text")?.Value ?? "";
            var bound = (e.Element("ExpressionBindings")?.Elements() ?? []).Where(b => b.Attribute("PropertyName")?.Value == "Text")
                .Select(b => b.Attribute("Expression")?.Value).FirstOrDefault(v => !string.IsNullOrEmpty(v))
                ?? (e.Element("DataBindings")?.Elements() ?? []).Where(b => b.Attribute("PropertyName")?.Value == "Text")
                    .Select(b => b.Attribute("DataMember")?.Value is { Length: > 0 } member ? $"[{member}]" : null).FirstOrDefault(v => v is not null);
            if (text.Trim().Length == 0 && bound is null) continue;
            texts.Add($"{e.Attribute("Name")?.Value}: \"{Clip(Flat(text), 160)}\"" + (bound is not null && bound != text ? $", shows {Clip(Flat(bound), 160)}" : ""));
        }
        Section(lines, "Texts and field bindings on the page", texts);

        Section(lines, "Event handlers", handlers.Select(h => $"{h.Event} of {h.Owner}: {h.Attribute.Value}").ToList());

        return Build(title, lines, Skeleton(root), script, "XtraReports");
    }

    // -- FastReport ----------------------------------------------------------------------------------
    private static ParsedDocument Frx(XElement root, string title)
    {
        var script = root.Element("ScriptText")?.Value ?? "";
        var lines = new List<string> { "Pilot report template, FastReport (.frx)." };
        if (script.Length > 0) lines.Add("The C# script is stored in the element ScriptText of the root element Report as XML-escaped text, not in a CDATA section (FastReport does not open a file that has one there); it is shown decoded below.");
        var start = root.Attribute("StartReportEvent")?.Value;
        if (!string.IsNullOrEmpty(start)) lines.Add($"The report starts in script method {start} (the attribute StartReportEvent of the root element Report).");

        var dictionary = root.Element("Dictionary");
        var parameters = (dictionary?.Elements("Parameter") ?? []).Select(p =>
            $"{p.Attribute("Name")?.Value}, type {Last(p.Attribute("DataType")?.Value ?? "String")}"
            + (p.Attribute("AsString") is { Value.Length: > 0 } v ? $", value {v.Value}" : "")
            + (p.Attribute("Expression") is { Value.Length: > 0 } x ? $", expression {x.Value}" : "")).ToList();
        Section(lines, "Parameters", parameters);

        var sources = (dictionary?.Elements().Where(e => e.Name.LocalName.EndsWith("DataSource", StringComparison.Ordinal)) ?? []).Select(s =>
            $"{s.Attribute("Name")?.Value}: " + string.Join(", ", s.Elements("Column").Select(c =>
                $"{c.Attribute("Name")?.Value} ({Last(c.Attribute("DataType")?.Value ?? "String")})"))).ToList();
        Section(lines, "Data sources and their columns", sources);

        var totals = (dictionary?.Elements("Total") ?? []).Select(t =>
            $"{t.Attribute("Name")?.Value} ({t.Attribute("TotalType")?.Value ?? "Sum"}"
            + (t.Attribute("Expression") is { Value.Length: > 0 } x ? $" of {x.Value}" : "") + ")").ToList();
        Section(lines, "Totals", totals);

        var bands = root.Descendants().Where(e => e.Name.LocalName.EndsWith("Band", StringComparison.Ordinal) && e.Attribute("Name") is not null).Select(b =>
            $"{b.Attribute("Name")!.Value} ({b.Name.LocalName}"
            + (b.Attribute("DataSource") is { } ds ? $", data source {ds.Value}" : "")
            + (b.Attribute("Condition") is { } c ? $", grouped by {c.Value}" : "") + ")").ToList();
        Section(lines, "Bands", bands);

        var texts = root.Descendants().Where(e => e.Attribute("Text") is not null && (e.Name.LocalName.EndsWith("Object", StringComparison.Ordinal) || e.Name.LocalName == "TableCell"))
            .Select(e => (Name: e.Attribute("Name")?.Value, Text: e.Attribute("Text")!.Value)).Where(t => t.Text.Trim().Length > 0)
            .Select(t => $"{t.Name}: \"{Clip(Flat(t.Text), 160)}\"").ToList();
        Section(lines, "Texts and field bindings on the page", texts);

        return Build(title, lines, Skeleton(root), script, "FastReport");
    }

    // -- common --------------------------------------------------------------------------------------
    private static ParsedDocument Build(string title, List<string> outline, string skeleton, string script, string engine)
    {
        var blocks = new List<Block> { Block.Of(BlockType.Heading, title, level: 1) };
        script = script.Replace("\r\n", "\n").Replace('\r', '\n').Trim('\n', ' ', '\t');
        if (script.Length > MaxScriptChars) script = script[..MaxScriptChars];
        if (script.Length > 0)
        {
            var methods = Methods(script);
            if (methods.Count > 0) outline.Add("Script methods: " + string.Join(", ", methods.Take(MaxListed)) + ".");
        }
        blocks.Add(Block.Of(BlockType.Text, string.Join('\n', outline)));
        blocks.Add(Block.Of(BlockType.Heading, "Structure of the file (XML skeleton, layout left out)", level: 2));
        blocks.Add(new Block { Type = BlockType.Code, Text = skeleton, Meta = { ["language"] = "xml" } });
        if (script.Length > 0)
        {
            blocks.Add(Block.Of(BlockType.Heading, "Script (C#)", level: 2));
            blocks.Add(new Block { Type = BlockType.Code, Text = script, Meta = { ["language"] = "csharp" } });
        }
        else
        {
            outline.Add("The template has no script.");
            blocks[1].Text = string.Join('\n', outline);
        }
        return new ParsedDocument { Blocks = blocks, Parser = "report-" + engine.ToLowerInvariant() };
    }

    // -- the XML skeleton ----------------------------------------------------------------------------
    private const int SkeletonMaxChars = 14_000;
    private const int MaxSiblingsTop = 25;
    private const int MaxSiblingsDeep = 4;

    /// <summary>Attributes that say what a template is made of or how it is wired; the rest (fonts, sizes, colours, padding) is layout.</summary>
    private static readonly HashSet<string> SkeletonAttributes = new(StringComparer.Ordinal)
    {
        "Ref", "ControlType", "Name", "Description", "Type", "ValueInfo", "Key", "Value", "Text", "DataMember", "DataSource", "FieldName",
        "Expression", "PropertyName", "EventName", "FieldType", "Level", "ObjectType", "Content", "SerializerVersion", "Version", "PaperKind",
        "PageWidth", "PageHeight", "Landscape", "Visible", "Running", "ScriptsSource", "ScriptLanguage", "ReferenceName", "DataType", "Enabled",
        "TableName", "AsString", "Condition", "TotalType", "Evaluator",
    };

    private sealed class Budget(int nodes)
    {
        public int Left = nodes;
    }

    /// <summary>
    /// The template as XML, cut down to what wires it: the root with its identifying attributes, parameters, bands and controls with
    /// their names and bindings, the Scripts elements with their handler attributes, the object storage. The script itself is replaced by a
    /// note (it is shown as code next to it), the style sheet and the style priorities are left out.
    /// </summary>
    private static string Skeleton(XElement root)
    {
        var copy = new XElement(root.Name);
        foreach (var a in root.Attributes()) AddAttribute(copy, a);
        foreach (var child in root.Elements())
        {
            var name = child.Name.LocalName;
            if (name == "ScriptText") copy.Add(new XElement(child.Name, "(the C# script of the report as XML-escaped text, not a CDATA section; shown decoded as code)"));
            else if (name == "StyleSheet") copy.Add(new XElement(child.Name, new XComment($" {child.Elements().Count()} styles left out ")));
            else copy.Add(Prune(child, 1, new Budget(name is "Bands" or "ReportPage" ? 40 : 20)));
        }
        // every ready template starts with the declaration, and a loader that wants a file (not a string) refuses one without it
        var text = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + copy;
        if (text.Length <= SkeletonMaxChars) return text;
        var cut = text.LastIndexOf('\n', SkeletonMaxChars);
        return text[..(cut > 0 ? cut : SkeletonMaxChars)] + "\n<!-- … the rest of the skeleton is left out -->";
    }

    private static XElement Prune(XElement e, int depth, Budget budget)
    {
        budget.Left--;
        var copy = new XElement(e.Name);
        foreach (var a in e.Attributes()) AddAttribute(copy, a);
        var children = e.Elements().Where(c => c.Name.LocalName != "StylePriority").ToList();
        if (children.Count == 0)
        {
            var text = Flat(e.Value);
            if (text.Length is > 0 and <= 120) copy.Value = text;
            return copy;
        }
        var shown = 0;
        foreach (var c in children)
        {
            if (budget.Left <= 0 || shown >= (depth <= 1 ? MaxSiblingsTop : MaxSiblingsDeep))
            {
                copy.Add(new XComment($" … {children.Count - shown} more elements left out "));
                break;
            }
            copy.Add(Prune(c, depth + 1, budget));
            shown++;
        }
        return copy;
    }

    private static void AddAttribute(XElement copy, XAttribute a)
    {
        if (a.IsNamespaceDeclaration) return;
        var name = a.Name.LocalName;
        var handler = (name.Length > 2 && name.StartsWith("On", StringComparison.Ordinal) && char.IsUpper(name[2])) || name.EndsWith("Event", StringComparison.Ordinal);
        if (!handler && !SkeletonAttributes.Contains(name)) return;
        var value = name == "ScriptsSource" ? "(the C# script of the report, XML-escaped; shown decoded as code)"
            : Clip(Flat(a.Value), name is "ControlType" or "Type" or "Content" ? 200 : 140);
        copy.SetAttributeValue(a.Name, value);
    }

    private static void Section(List<string> lines, string name, List<string> items)
    {
        if (items.Count == 0) return;
        lines.Add($"{name}:");
        lines.AddRange(items.Take(MaxListed).Select(i => "- " + i));
        if (items.Count > MaxListed) lines.Add($"- … and {items.Count - MaxListed} more");
    }

    private static string PageLine(XElement root)
    {
        var kind = root.Attribute("PaperKind")?.Value;
        var landscape = root.Attribute("Landscape")?.Value == "true";
        return $"Page {(string.IsNullOrEmpty(kind) ? "custom size" : kind)}{(landscape ? ", landscape" : "")}.";
    }

    /// <summary>The control or the report a <c>Scripts</c> element belongs to.</summary>
    private static string OwnerName(XElement scripts) =>
        scripts.Ancestors().Select(a => a.Attribute("Name")?.Value).FirstOrDefault(n => !string.IsNullOrEmpty(n)) ?? "the report";

    private static string Last(string typeName)
    {
        var comma = typeName.IndexOf(',');
        if (comma > 0) typeName = typeName[..comma];
        var dot = typeName.LastIndexOf('.');
        return dot >= 0 ? typeName[(dot + 1)..] : typeName;
    }

    private static string Flat(string s) => WhitespaceRx().Replace(s, " ").Trim();

    private static string Clip(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    /// <summary>Names of the methods and classes declared in a script (a regex, not a parser: good enough for an outline).</summary>
    private static List<string> Methods(string script)
    {
        var names = new List<string>();
        foreach (Match m in MethodRx().Matches(script))
        {
            var name = m.Groups["name"].Value;
            if (name is "if" or "for" or "foreach" or "while" or "switch" or "using" or "lock" or "return" or "catch" or "new" or "else") continue;
            if (!names.Contains(name)) names.Add(name);
        }
        foreach (Match m in ClassRx().Matches(script))
            if (!names.Contains(m.Groups["name"].Value)) names.Add(m.Groups["name"].Value + " (class)");
        return names;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRx();

    [GeneratedRegex(@"^[ \t]*(?:(?:public|private|protected|internal|static|override|virtual|async)\s+)+[\w<>\[\],.? ]+?\s+(?<name>\w+)\s*\([^)\n]*\)\s*$", RegexOptions.Multiline)]
    private static partial Regex MethodRx();

    [GeneratedRegex(@"^[ \t]*(?:(?:public|private|internal|static|sealed|partial)\s+)*class\s+(?<name>\w+)", RegexOptions.Multiline)]
    private static partial Regex ClassRx();
}

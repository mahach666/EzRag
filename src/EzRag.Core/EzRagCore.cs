using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EzRag.Config;
using EzRag.Extract;
using EzRag.Indexing;
using EzRag.Models;
using EzRag.Rules;
using EzRag.Search;
using EzRag.Storage;

namespace EzRag;

public sealed class UploadException(string message) : Exception(message);

/// <summary>The application core: wires storage, readers, models, search and the background worker together.</summary>
public sealed partial class EzRagCore : IDisposable
{
    private const int MaxName = 240;

    private readonly object _lock = new();
    private (string Sig, IEmbedder? Value)? _embedder;
    private (string Sig, IVision? Value)? _vision;

    public string DataDir { get; }
    public string FilesDir { get; }
    public string DerivedDir { get; }
    public SettingsStore Settings { get; }
    public Database Db { get; }
    public HttpClient Http { get; }
    public ExtractorHub Hub { get; }
    public SearchEngine Search { get; }
    public IndexWorker Worker { get; }
    public long MaxUploadBytes { get; }

    public EzRagCore(string dataDir, string? doclingUrl = null, HttpClient? http = null, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        DataDir = Path.GetFullPath(dataDir);
        FilesDir = Path.Combine(DataDir, "files");
        DerivedDir = Path.Combine(DataDir, "derived");
        Directory.CreateDirectory(FilesDir);
        Directory.CreateDirectory(DerivedDir);
        Http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        Settings = new SettingsStore(Path.Combine(DataDir, "settings.json"), env);
        Db = new Database(Path.Combine(DataDir, "ezrag.db"));
        Hub = new ExtractorHub(new DoclingClient(Http, doclingUrl ?? env("EZRAG_DOCLING_URL")));
        Search = new SearchEngine(Db, Embedder);
        MaxUploadBytes = (long.TryParse(env("EZRAG_MAX_UPLOAD_MB"), out var mb) && mb > 0 ? mb : 600) * 1024 * 1024;
        Worker = new IndexWorker(this);
    }

    // -- model clients (rebuilt when settings change) ---------------------------------------------
    public IEmbedder? Embedder()
    {
        var c = Settings.Current.Embeddings;
        var sig = string.Join('\u0001', c.Enabled, c.BaseUrl, c.Model, c.ApiKey, c.Dimensions, c.QueryPrefix, c.DocumentPrefix);
        lock (_lock)
        {
            if (_embedder is null || _embedder.Value.Sig != sig) _embedder = (sig, ModelFactory.Embedder(c, Http));
            return _embedder.Value.Value;
        }
    }

    public IVision? Vision()
    {
        var c = Settings.Current.Vision;
        var sig = string.Join('\u0001', c.Enabled, c.BaseUrl, c.Model, c.ApiKey, c.Language);
        lock (_lock)
        {
            if (_vision is null || _vision.Value.Sig != sig) _vision = (sig, ModelFactory.Vision(c, Http));
            return _vision.Value.Value;
        }
    }

    // -- paths --------------------------------------------------------------------------------------
    /// <summary>Readers pick the format from the extension, so keep it (but only harmless characters).</summary>
    private static string SafeExt(string ext) => SafeExtRx().IsMatch(ext ?? "") ? ext! : "";

    public string FilePath(FileRow row) => Path.Combine(FilesDir, row.Id.ToString(), "original" + SafeExt(row.Ext));
    public string DerivedPath(long fileId) => Path.Combine(DerivedDir, fileId.ToString());

    [GeneratedRegex(@"^\.[a-z0-9]{1,10}$")]
    private static partial Regex SafeExtRx();
    [GeneratedRegex(@"[\x00-\x1f<>:""|?*\\]")]
    private static partial Regex BadCharsRx();
    [GeneratedRegex(@"^[A-Za-z]:$")]
    private static partial Regex DriveRx();

    /// <summary>Relative path with forward slashes; the folder structure of an upload is kept.</summary>
    public static string CleanName(string? raw)
    {
        raw = (raw ?? "").Replace('\\', '/').Trim().Trim('/');
        var parts = raw.Split('/')
            .Where(p => p is not ("" or "." or "..") && !DriveRx().IsMatch(p))
            .Select(p => BadCharsRx().Replace(p, "_").Trim(' ', '.'))
            .Where(p => p.Length > 0)
            .ToList();
        if (parts.Count == 0) throw new UploadException("The file name is empty.");
        var name = string.Join('/', parts);
        if (name.Length > MaxName)
        {
            var dot = name.LastIndexOf('.');
            name = dot > 0 && name.Length - dot - 1 < 12
                ? name[..(MaxName - (name.Length - dot))] + name[dot..]
                : name[..MaxName];
        }
        return name;
    }

    // -- files --------------------------------------------------------------------------------------
    /// <summary>
    /// Stores an uploaded file. Returns the file id and whether an existing file was replaced. A file of the same name keeps its mode
    /// (rule or reference) unless <paramref name="mode"/> says otherwise.
    /// </summary>
    public async Task<(long Id, bool Replaced)> SaveUploadAsync(string rawName, Stream stream, CancellationToken ct = default, string? mode = null)
    {
        if (mode is { Length: > 0 } && !FileModes.IsValid(mode)) throw new UploadException($"Unknown mode: {mode}");
        var name = CleanName(rawName);
        var ext = Path.GetExtension(name).ToLowerInvariant();
        var tmp = Path.Combine(FilesDir, $".upload-{Guid.NewGuid():N}");
        long size = 0;
        string sha;
        try
        {
            using var hash = SHA256.Create();
            await using (var output = File.Create(tmp))
            {
                var buffer = new byte[1024 * 1024];
                int n;
                while ((n = await stream.ReadAsync(buffer, ct)) > 0)
                {
                    size += n;
                    if (size > MaxUploadBytes) throw new UploadException($"The file is larger than {MaxUploadBytes / (1024 * 1024)} MB.");
                    hash.TransformBlock(buffer, 0, n, null, 0);
                    await output.WriteAsync(buffer.AsMemory(0, n), ct);
                }
                hash.TransformFinalBlock([], 0, 0);
            }
            if (size == 0) throw new UploadException("The file is empty.");
            sha = Convert.ToHexString(hash.Hash!).ToLowerInvariant();

            var replaced = false;
            var existing = Db.GetFileByName(name);
            if (existing is not null)
            {
                if (existing.Sha256 == sha)
                {
                    File.Delete(tmp);
                    if (FileModes.IsValid(mode)) Db.SetMode([existing.Id], mode!);
                    return (existing.Id, false);
                }
                DeleteFile(existing.Id);
                replaced = true;
            }
            var id = Db.AddFile(name, ext, size, sha);
            var keep = FileModes.IsValid(mode) ? mode! : existing?.Mode ?? FileModes.Reference;
            if (keep != FileModes.Reference) Db.SetMode([id], keep);
            var target = Path.Combine(FilesDir, id.ToString());
            Directory.CreateDirectory(target);
            File.Move(tmp, Path.Combine(target, "original" + SafeExt(ext)), true);
            if (Settings.Current.AutoIndex) Worker.Enqueue([id]);
            return (id, replaced);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    public void DeleteFile(long id)
    {
        Worker.Forget(id);
        Db.DeleteFile(id);
        TryDelete(Path.Combine(FilesDir, id.ToString()));
        TryDelete(DerivedPath(id));
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch (IOException) { /* a reader may still hold the folder; it is removed with the next delete */ }
    }

    public object FileDto(FileRow r) => new
    {
        id = r.Id,
        name = r.Name,
        ext = r.Ext,
        kind = FileKinds.Guess(r.Ext),
        size = r.Size,
        status = r.Status,
        stage = r.Stage,
        error = r.Error,
        warnings = JsonSerializer.Deserialize<JsonElement>(string.IsNullOrEmpty(r.Warnings) ? "[]" : r.Warnings),
        parser = r.Parser,
        pages = r.Pages,
        chunks = r.ChunkCount,
        figures = r.FigureCount,
        added_at = r.AddedAt,
        indexed_at = r.IndexedAt,
        mode = r.Mode,
    };

    /// <summary>What the models get as rules (see <see cref="RuleBook"/>).</summary>
    public RuleSet Rules(int? maxChars = null) => RuleBook.Build(Db, maxChars);

    // -- images ---------------------------------------------------------------------------------------
    /// <summary>The picture a chunk was made from (figure crop, page render, whole image), if it has one.</summary>
    public (byte[] Data, string Mime)? ChunkImage(long chunkId)
    {
        var c = Db.GetChunk(chunkId);
        if (c is null || c.Image.Length == 0) return null;
        var root = Path.GetFullPath(DerivedPath(c.FileId));
        var path = Path.GetFullPath(Path.Combine(root, c.Image));
        if (!File.Exists(path) || !path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
        return (File.ReadAllBytes(path), path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg");
    }

    /// <summary>Renders a page of a PDF or returns the picture itself for image files.</summary>
    public (byte[] Data, string Mime) PageImage(FileRow row, int page)
    {
        if (row.Ext == ".pdf") return (PdfTools.RenderPage(FilePath(row), page), "image/jpeg");
        if (FileKinds.Images.Contains(row.Ext))
        {
            var original = Path.Combine(DerivedPath(row.Id), "original.jpg");
            if (File.Exists(original)) return (File.ReadAllBytes(original), "image/jpeg");
        }
        throw new KeyNotFoundException("Page images are available for PDF files and pictures only.");
    }

    // -- indexing queue helpers ---------------------------------------------------------------------
    public List<long> FilesNeedingReembed()
    {
        var emb = Embedder();
        return emb is null ? [] : Db.FilesWithoutVectors(emb.ModelId);
    }

    /// <summary>
    /// Files that were indexed by an older revision of the indexer (see <see cref="Indexer.Revision"/>). The database is marked as
    /// current right away, so the files are listed once; a new, empty library is marked without listing anything.
    /// </summary>
    public List<long> FilesNeedingNewRevision()
    {
        if (Db.Revision >= Indexer.Revision) return [];
        var ids = Db.Query("SELECT id FROM files WHERE status='indexed' ORDER BY id", r => r.GetInt64(0));
        Db.Revision = Indexer.Revision;
        return ids;
    }

    public List<long> PendingIds()
    {
        var ids = Db.Query("SELECT id FROM files WHERE status IN ('uploaded','error') ORDER BY id", r => r.GetInt64(0));
        ids.AddRange(FilesNeedingReembed());
        return ids.Distinct().ToList();
    }

    public void Dispose()
    {
        Worker.Dispose();
        Db.Dispose();
    }
}

using System.Text.Json;
using DocShelf.Models;
using DocShelf.Storage;
using DocShelf.Text;

namespace DocShelf.Search;

public sealed class Hit
{
    public long ChunkId { get; init; }
    public long FileId { get; init; }
    public string File { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Text { get; init; } = "";
    public string Heading { get; init; } = "";
    public int? PageFrom { get; init; }
    public int? PageTo { get; init; }
    public string Image { get; init; } = "";
    public double Score { get; init; }
    public List<string> Sources { get; init; } = [];
    public Dictionary<string, string> Meta { get; init; } = [];
}

/// <summary>All vectors of one model as a list; rebuilt when the database changes.</summary>
public sealed class VectorCache(Database db)
{
    public sealed record Snapshot(long[] Ids, long[] Files, string[] Kinds, float[][] Vectors);

    private readonly object _lock = new();
    private (long Version, string Model)? _key;
    private Snapshot _snapshot = new([], [], [], []);

    public Snapshot Get(string model)
    {
        lock (_lock)
        {
            var key = (db.Version, model);
            if (_key != key)
            {
                var rows = db.LoadVectors(model);
                var vectors = rows.Select(r =>
                {
                    var v = new float[r.Vec.Length / sizeof(float)];
                    Buffer.BlockCopy(r.Vec, 0, v, 0, r.Vec.Length);
                    return v;
                }).ToList();
                var dim = vectors.Count > 0 ? vectors[0].Length : 0;
                var keep = Enumerable.Range(0, rows.Count).Where(i => vectors[i].Length == dim).ToList();
                _snapshot = new Snapshot(
                    [.. keep.Select(i => rows[i].ChunkId)], [.. keep.Select(i => rows[i].FileId)],
                    [.. keep.Select(i => rows[i].Kind)], [.. keep.Select(i => vectors[i])]);
                _key = key;
            }
            return _snapshot;
        }
    }
}

/// <summary>Hybrid search: BM25 over stemmed text plus cosine similarity over embeddings, merged with RRF.</summary>
public sealed class SearchEngine(Database db, Func<IEmbedder?> embedder)
{
    private const int RrfK = 60;
    private const int Pool = 60;
    private readonly VectorCache _cache = new(db);

    public async Task<List<Hit>> SearchAsync(string query, int limit = 8, string? file = null, string? kind = null, CancellationToken ct = default)
    {
        query = (query ?? "").Trim();
        if (query.Length == 0) return [];
        long? fileId = null;
        if (!string.IsNullOrEmpty(file))
        {
            var row = db.FindFile(file);
            if (row is null) return [];
            fileId = row.Id;
        }

        var ranked = new Dictionary<long, double>();
        var sources = new Dictionary<long, List<string>>();

        void Add(long id, int rank, string source)
        {
            ranked[id] = ranked.GetValueOrDefault(id) + 1.0 / (RrfK + rank + 1);
            if (!sources.TryGetValue(id, out var list)) sources[id] = list = [];
            list.Add(source);
        }

        var match = TextTools.FtsQuery(query);
        if (match.Length > 0)
        {
            var ids = db.FtsSearch(match, Pool, fileId, kind);
            for (var rank = 0; rank < ids.Count; rank++) Add(ids[rank], rank, "keywords");
        }

        var emb = embedder();
        if (emb is not null)
        {
            var snap = _cache.Get(emb.ModelId);
            if (snap.Ids.Length > 0)
            {
                var qv = await emb.EmbedQueryAsync(query, ct);
                if (qv.Length == snap.Vectors[0].Length)
                {
                    var scored = new List<(int Index, float Sim)>();
                    for (var i = 0; i < snap.Ids.Length; i++)
                    {
                        if (fileId is not null && snap.Files[i] != fileId) continue;
                        if (!string.IsNullOrEmpty(kind) && snap.Kinds[i] != kind) continue;
                        scored.Add((i, Vec.Dot(snap.Vectors[i], qv)));
                    }
                    var order = scored.OrderByDescending(x => x.Sim).Take(Pool).ToList();
                    for (var rank = 0; rank < order.Count; rank++) Add(snap.Ids[order[rank].Index], rank, "meaning");
                }
            }
        }

        var top = ranked.OrderByDescending(kv => kv.Value).Take(Math.Max(1, Math.Min(limit, 50))).ToList();
        var chunks = db.GetChunks(top.Select(t => t.Key)).ToDictionary(c => c.Id);
        var hits = new List<Hit>();
        foreach (var (id, score) in top)
        {
            if (!chunks.TryGetValue(id, out var c)) continue;
            hits.Add(new Hit
            {
                ChunkId = id, FileId = c.FileId, File = c.FileName, Kind = c.Kind, Text = c.Text, Heading = c.Heading,
                PageFrom = c.PageFrom, PageTo = c.PageTo, Image = c.Image, Score = score, Sources = sources.GetValueOrDefault(id) ?? [],
                Meta = JsonSerializer.Deserialize<Dictionary<string, string>>(c.Meta) ?? [],
            });
        }
        return hits;
    }
}

using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace EzRag.Storage;

public sealed record FileRow(
    long Id, string Name, string Ext, long Size, string Sha256, string Status, string Stage, string Error,
    string Warnings, string Parser, int Pages, int ChunkCount, int FigureCount, double AddedAt, double? IndexedAt, string Mode = FileModes.Reference);

public sealed record ChunkRow(
    long Id, long FileId, int Ord, string Kind, string Text, string Heading, int? PageFrom, int? PageTo,
    string Image, string Meta, string FileName);

/// <summary>A chunk ready to be stored (the text searched and shown, plus where it came from).</summary>
public sealed class NewChunk
{
    public string Kind { get; init; } = "text";
    public string Text { get; init; } = "";
    public string Heading { get; init; } = "";
    public int? PageFrom { get; init; }
    public int? PageTo { get; init; }
    public string Image { get; init; } = "";
    public Dictionary<string, string> Meta { get; init; } = [];
}

/// <summary>How a file is used: found by search (reference) or delivered to the model at the start of every session (rule).</summary>
public static class FileModes
{
    public const string Reference = "reference";
    public const string Rule = "rule";

    public static bool IsValid(string? mode) => mode is Reference or Rule;
}

public sealed record FileCounts(int Files, int Indexed, int Pending, int Running, int Failed, int Chunks);

/// <summary>SQLite storage: files, chunks, full-text index, vectors. One shared connection behind a lock.</summary>
public sealed class Database : IDisposable
{
    private const string Schema = """
        PRAGMA journal_mode=WAL;
        PRAGMA foreign_keys=ON;

        CREATE TABLE IF NOT EXISTS files(
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          name TEXT NOT NULL UNIQUE,
          ext TEXT NOT NULL DEFAULT '',
          size INTEGER NOT NULL DEFAULT 0,
          sha256 TEXT NOT NULL DEFAULT '',
          status TEXT NOT NULL DEFAULT 'uploaded',
          stage TEXT NOT NULL DEFAULT '',
          error TEXT NOT NULL DEFAULT '',
          warnings TEXT NOT NULL DEFAULT '[]',
          parser TEXT NOT NULL DEFAULT '',
          pages INTEGER NOT NULL DEFAULT 0,
          chunk_count INTEGER NOT NULL DEFAULT 0,
          figure_count INTEGER NOT NULL DEFAULT 0,
          added_at REAL NOT NULL,
          indexed_at REAL,
          mode TEXT NOT NULL DEFAULT 'reference'
        );
        CREATE TABLE IF NOT EXISTS chunks(
          id INTEGER PRIMARY KEY AUTOINCREMENT,
          file_id INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
          ord INTEGER NOT NULL,
          kind TEXT NOT NULL,
          text TEXT NOT NULL,
          heading TEXT NOT NULL DEFAULT '',
          page_from INTEGER,
          page_to INTEGER,
          image TEXT NOT NULL DEFAULT '',
          meta TEXT NOT NULL DEFAULT '{}'
        );
        CREATE INDEX IF NOT EXISTS chunks_file ON chunks(file_id, ord);
        CREATE VIRTUAL TABLE IF NOT EXISTS chunks_fts USING fts5(
          body, tokenize = "unicode61 remove_diacritics 0 tokenchars '_'"
        );
        CREATE TABLE IF NOT EXISTS vectors(
          chunk_id INTEGER PRIMARY KEY REFERENCES chunks(id) ON DELETE CASCADE,
          model TEXT NOT NULL,
          dim INTEGER NOT NULL,
          vec BLOB NOT NULL
        );
        CREATE TABLE IF NOT EXISTS cache(
          key TEXT PRIMARY KEY,
          value TEXT NOT NULL,
          created REAL NOT NULL
        );
        """;

    private readonly object _lock = new();
    private readonly SqliteConnection _conn;
    private long _version;

    public Database(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _conn.Open();
        Exec(Schema);
        // libraries made before the modes existed: every file is a reference document
        if (!Query("PRAGMA table_info(files)", r => r.GetString(1)).Contains("mode"))
            Exec("ALTER TABLE files ADD COLUMN mode TEXT NOT NULL DEFAULT 'reference'");
    }

    /// <summary>The indexing revision this database was last brought up to (SQLite <c>user_version</c>; 0 for a new or old one).</summary>
    public int Revision
    {
        get => Query("PRAGMA user_version", r => r.GetInt32(0)).FirstOrDefault();
        set => Exec($"PRAGMA user_version = {value}");
    }

    /// <summary>Bumped whenever searchable content changes; caches compare it.</summary>
    public long Version => Interlocked.Read(ref _version);

    public void Dispose()
    {
        lock (_lock) _conn.Dispose();
    }

    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private SqliteCommand Cmd(string sql, params object?[] args)
    {
        var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        for (var i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("$" + i, args[i] ?? DBNull.Value);
        return cmd;
    }

    /// <summary>Statements use $0, $1, ... for the positional arguments.</summary>
    public int Exec(string sql, params object?[] args)
    {
        lock (_lock)
        {
            using var cmd = Cmd(sql, args);
            return cmd.ExecuteNonQuery();
        }
    }

    public List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params object?[] args)
    {
        lock (_lock)
        {
            using var cmd = Cmd(sql, args);
            using var r = cmd.ExecuteReader();
            var list = new List<T>();
            while (r.Read()) list.Add(map(r));
            return list;
        }
    }

    public T? One<T>(string sql, Func<SqliteDataReader, T> map, params object?[] args) where T : class =>
        Query(sql, map, args).FirstOrDefault();

    private void InTransaction(Action<SqliteTransaction> work)
    {
        lock (_lock)
        {
            using var tx = _conn.BeginTransaction();
            try
            {
                work(tx);
                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }
        }
    }

    private static string S(SqliteDataReader r, string col) => r.GetString(r.GetOrdinal(col));
    private static int? NI(SqliteDataReader r, string col) => r.IsDBNull(r.GetOrdinal(col)) ? null : r.GetInt32(r.GetOrdinal(col));

    private static readonly Func<SqliteDataReader, FileRow> FileMap = r => new FileRow(
        r.GetInt64(r.GetOrdinal("id")), S(r, "name"), S(r, "ext"), r.GetInt64(r.GetOrdinal("size")), S(r, "sha256"),
        S(r, "status"), S(r, "stage"), S(r, "error"), S(r, "warnings"), S(r, "parser"), r.GetInt32(r.GetOrdinal("pages")),
        r.GetInt32(r.GetOrdinal("chunk_count")), r.GetInt32(r.GetOrdinal("figure_count")), r.GetDouble(r.GetOrdinal("added_at")),
        r.IsDBNull(r.GetOrdinal("indexed_at")) ? null : r.GetDouble(r.GetOrdinal("indexed_at")), S(r, "mode"));

    private static readonly Func<SqliteDataReader, ChunkRow> ChunkMap = r => new ChunkRow(
        r.GetInt64(r.GetOrdinal("id")), r.GetInt64(r.GetOrdinal("file_id")), r.GetInt32(r.GetOrdinal("ord")), S(r, "kind"),
        S(r, "text"), S(r, "heading"), NI(r, "page_from"), NI(r, "page_to"), S(r, "image"), S(r, "meta"), S(r, "file_name"));

    // -- files --------------------------------------------------------------------------------
    public long AddFile(string name, string ext, long size, string sha256)
    {
        lock (_lock)
        {
            Exec("INSERT INTO files(name, ext, size, sha256, status, added_at) VALUES($0,$1,$2,$3,'uploaded',$4)", name, ext, size, sha256, Now());
            using var cmd = Cmd("SELECT last_insert_rowid()");
            return (long)cmd.ExecuteScalar()!;
        }
    }

    public FileRow? GetFile(long id) => One("SELECT * FROM files WHERE id=$0", FileMap, id);
    public FileRow? GetFileByName(string name) => One("SELECT * FROM files WHERE name=$0", FileMap, name);
    public List<FileRow> ListFiles() => Query("SELECT * FROM files ORDER BY name COLLATE NOCASE", FileMap);

    /// <summary>Sets how the files are used (see <see cref="FileModes"/>); returns how many files changed.</summary>
    public int SetMode(IEnumerable<long> ids, string mode)
    {
        var changed = 0;
        foreach (var id in ids) changed += Exec("UPDATE files SET mode=$0 WHERE id=$1 AND mode<>$0", mode, id);
        return changed;
    }

    public void SetStatus(long id, string status, string stage = "", string error = "") =>
        Exec("UPDATE files SET status=$0, stage=$1, error=$2 WHERE id=$3", status, stage, error, id);

    public void SetStage(long id, string stage) => Exec("UPDATE files SET stage=$0 WHERE id=$1", stage, id);

    /// <summary>The file was replaced by a new upload: new size and hash, back to "uploaded".</summary>
    public void ReplaceFileContent(long id, long size, string sha256) =>
        Exec("UPDATE files SET size=$0, sha256=$1, status='uploaded', stage='', error='', added_at=$2 WHERE id=$3", size, sha256, Now(), id);

    public void DeleteFile(long id)
    {
        InTransaction(tx =>
        {
            DeleteChunks(tx, id);
            using var cmd = Cmd("DELETE FROM files WHERE id=$0", id);
            cmd.Transaction = tx;
            cmd.ExecuteNonQuery();
        });
        Interlocked.Increment(ref _version);
    }

    private void DeleteChunks(SqliteTransaction tx, long fileId)
    {
        foreach (var sql in new[]
        {
            "DELETE FROM chunks_fts WHERE rowid IN (SELECT id FROM chunks WHERE file_id=$0)",
            "DELETE FROM chunks WHERE file_id=$0",
        })
        {
            using var cmd = Cmd(sql, fileId);
            cmd.Transaction = tx;
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Atomically swaps a file's chunks together with their FTS rows and vectors.</summary>
    public void ReplaceChunks(long fileId, IReadOnlyList<NewChunk> chunks, IReadOnlyList<string> ftsBodies, float[][]? vectors, string model)
    {
        InTransaction(tx =>
        {
            DeleteChunks(tx, fileId);
            for (var i = 0; i < chunks.Count; i++)
            {
                var ch = chunks[i];
                using var ins = Cmd(
                    "INSERT INTO chunks(file_id, ord, kind, text, heading, page_from, page_to, image, meta) VALUES($0,$1,$2,$3,$4,$5,$6,$7,$8); SELECT last_insert_rowid()",
                    fileId, i, ch.Kind, ch.Text, ch.Heading, ch.PageFrom, ch.PageTo, ch.Image, JsonSerializer.Serialize(ch.Meta));
                ins.Transaction = tx;
                var id = (long)ins.ExecuteScalar()!;
                using var fts = Cmd("INSERT INTO chunks_fts(rowid, body) VALUES($0,$1)", id, ftsBodies[i]);
                fts.Transaction = tx;
                fts.ExecuteNonQuery();
                if (vectors is not null)
                {
                    var vec = vectors[i];
                    var bytes = new byte[vec.Length * sizeof(float)];
                    Buffer.BlockCopy(vec, 0, bytes, 0, bytes.Length);
                    using var v = Cmd("INSERT INTO vectors(chunk_id, model, dim, vec) VALUES($0,$1,$2,$3)", id, model, vec.Length, bytes);
                    v.Transaction = tx;
                    v.ExecuteNonQuery();
                }
            }
        });
        Interlocked.Increment(ref _version);
    }

    public void FinishFile(long id, string parser, int pages, int chunks, int figures, string warningsJson) =>
        Exec("UPDATE files SET status='indexed', stage='', error='', parser=$0, pages=$1, chunk_count=$2, figure_count=$3, warnings=$4, indexed_at=$5 WHERE id=$6",
            parser, pages, chunks, figures, warningsJson, Now(), id);

    // -- chunks -------------------------------------------------------------------------------
    private const string ChunkSelect = "SELECT c.*, f.name AS file_name FROM chunks c JOIN files f ON f.id=c.file_id ";

    public List<ChunkRow> FileChunks(long fileId) => Query(ChunkSelect + "WHERE c.file_id=$0 ORDER BY c.ord", ChunkMap, fileId);
    public ChunkRow? GetChunk(long id) => One(ChunkSelect + "WHERE c.id=$0", ChunkMap, id);
    public List<ChunkRow> GetChunks(IEnumerable<long> ids) =>
        ids.Chunk(500).SelectMany(part => Query(ChunkSelect + $"WHERE c.id IN ({string.Join(",", part)})", ChunkMap)).ToList();

    public FileCounts Counts()
    {
        var r = Query(
            "SELECT COUNT(*), COALESCE(SUM(status='indexed'),0), COALESCE(SUM(status='uploaded'),0), COALESCE(SUM(status IN ('queued','working')),0)," +
            " COALESCE(SUM(status IN ('error','unsupported')),0), COALESCE(SUM(chunk_count),0) FROM files",
            x => new FileCounts(x.GetInt32(0), x.GetInt32(1), x.GetInt32(2), x.GetInt32(3), x.GetInt32(4), x.GetInt32(5)));
        return r[0];
    }

    // -- search support -----------------------------------------------------------------------
    public List<long> FtsSearch(string match, int limit, long? fileId = null, string? kind = null)
    {
        var sql = "SELECT chunks_fts.rowid FROM chunks_fts JOIN chunks c ON c.id = chunks_fts.rowid WHERE chunks_fts MATCH $0";
        var args = new List<object?> { match };
        if (fileId is not null) { sql += $" AND c.file_id = ${args.Count}"; args.Add(fileId); }
        if (!string.IsNullOrEmpty(kind)) { sql += $" AND c.kind = ${args.Count}"; args.Add(kind); }
        sql += $" ORDER BY bm25(chunks_fts) LIMIT ${args.Count}";
        args.Add(limit);
        return Query(sql, r => r.GetInt64(0), [.. args]);
    }

    /// <summary>Files whose name contains the text (any letter case, Russian included), shortest names first.</summary>
    public List<FileRow> FindFiles(string part, int limit) =>
        ListFiles().Where(f => f.Name.Contains(part, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.Name.Length).ThenBy(f => f.Name, StringComparer.Ordinal).Take(limit).ToList();

    /// <summary>A file by exact name, otherwise the shortest name that contains the given text.</summary>
    public FileRow? FindFile(string nameOrPart) => GetFileByName(nameOrPart) ?? FindFiles(nameOrPart, 1).FirstOrDefault();

    public List<(long ChunkId, long FileId, string Kind, byte[] Vec)> LoadVectors(string model) =>
        Query("SELECT v.chunk_id, c.file_id, c.kind, v.vec FROM vectors v JOIN chunks c ON c.id=v.chunk_id WHERE v.model=$0",
            r => (r.GetInt64(0), r.GetInt64(1), r.GetString(2), (byte[])r.GetValue(3)), model);

    public int CountChunksWithoutVectors(string model) =>
        Query("SELECT COUNT(*) FROM chunks c WHERE NOT EXISTS (SELECT 1 FROM vectors v WHERE v.chunk_id=c.id AND v.model=$0)", r => r.GetInt32(0), model)[0];

    public List<long> FilesWithoutVectors(string model) =>
        Query("SELECT DISTINCT c.file_id FROM chunks c JOIN files f ON f.id=c.file_id WHERE f.status='indexed' AND NOT EXISTS (SELECT 1 FROM vectors v WHERE v.chunk_id=c.id AND v.model=$0)",
            r => r.GetInt64(0), model);

    // -- cache ----------------------------------------------------------------------------------
    public string? CacheGet(string key) => Query("SELECT value FROM cache WHERE key=$0", r => r.GetString(0), key).FirstOrDefault();
    public void CachePut(string key, string value) =>
        Exec("INSERT OR REPLACE INTO cache(key, value, created) VALUES($0,$1,$2)", key, value, Now());
}

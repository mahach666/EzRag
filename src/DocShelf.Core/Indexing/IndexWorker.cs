using System.Threading.Channels;

namespace DocShelf.Indexing;

/// <summary>One background task that indexes queued files, one at a time.</summary>
public sealed class IndexWorker : IDisposable
{
    private readonly DocShelfCore _core;
    private readonly Channel<(long Id, bool Force)> _queue = Channel.CreateUnbounded<(long, bool)>();
    private readonly HashSet<long> _queued = [];
    private readonly object _lock = new();
    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource _cancel = new();
    private long? _current;
    private readonly Task _loop;

    public IndexWorker(DocShelfCore core)
    {
        _core = core;
        // Anything left half-done by a previous run starts over.
        core.Db.Exec("UPDATE files SET status='uploaded', stage='' WHERE status IN ('queued','working')");
        _loop = Task.Run(LoopAsync);
    }

    public int Enqueue(IEnumerable<long> ids, bool forceReread = false)
    {
        var n = 0;
        lock (_lock)
        {
            if (_cancel.IsCancellationRequested) _cancel = new CancellationTokenSource();
            foreach (var id in ids)
            {
                var row = _core.Db.GetFile(id);
                if (row is null || _queued.Contains(id) || _current == id) continue;
                if (row.Status is "uploaded" or "error" or "unsupported" or "indexed")
                {
                    _core.Db.SetStatus(id, "queued", "В очереди");
                    _queued.Add(id);
                    _queue.Writer.TryWrite((id, forceReread));
                    n++;
                }
            }
        }
        return n;
    }

    /// <summary>The file was deleted or replaced while waiting.</summary>
    public void Forget(long id)
    {
        lock (_lock) _queued.Remove(id);
    }

    public void Cancel()
    {
        lock (_lock)
        {
            _cancel.Cancel();
            foreach (var id in _queued) _core.Db.SetStatus(id, "uploaded");
            _queued.Clear();
        }
    }

    public bool Busy
    {
        get { lock (_lock) return _queued.Count > 0 || _current is not null; }
    }

    private async Task LoopAsync()
    {
        var reader = _queue.Reader;
        try
        {
            while (await reader.WaitToReadAsync(_stop.Token))
            {
                while (reader.TryRead(out var item))
                {
                    CancellationToken ct;
                    lock (_lock)
                    {
                        if (!_queued.Remove(item.Id)) continue; // cancelled or deleted while waiting
                        _current = item.Id;
                        ct = _cancel.Token;
                    }
                    try
                    {
                        if (!ct.IsCancellationRequested) await new Indexer(_core).RunAsync(item.Id, item.Force, ct);
                    }
                    catch (Exception e)
                    {
                        Console.Error.WriteLine($"indexing {item.Id} failed: {e}");
                    }
                    finally
                    {
                        lock (_lock) _current = null;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        lock (_lock) _cancel.Cancel();
        try { _loop.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
    }
}

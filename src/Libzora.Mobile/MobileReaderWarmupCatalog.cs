namespace Libzora.Mobile;

/// <summary>Versioned idle preparation plan; metadata only, never retained book text or layouts.</summary>
public sealed class MobileReaderWarmupCatalog(int? maximumBooks = null)
{
    private readonly object _gate = new();
    private readonly int? _maximumBooks = maximumBooks is > 0 ? maximumBooks : null;
    private (Guid Id, string Version)[] _books = [];
    private readonly Dictionary<Guid, string> _attempted = [];

    public void Update(IEnumerable<(Guid Id, string Version)> books)
    {
        lock (_gate)
        {
            var distinct = books.DistinctBy(book => book.Id);
            _books = _maximumBooks is { } cap ? distinct.Take(cap).ToArray() : distinct.ToArray();
            var versions = _books.ToDictionary(book => book.Id, book => book.Version);
            foreach (var id in _attempted.Keys.ToArray())
                if (!versions.TryGetValue(id, out var version) || version != _attempted[id])
                    _attempted.Remove(id);
        }
    }

    public Guid[] PendingBooks
    {
        get
        {
            lock (_gate)
            {
                // Update and Complete keep attempts a subset of current versions.
                // An idle foreground resume should not scan a fully warmed shelf.
                if (_attempted.Count == _books.Length) return [];
                return _books.Where(book => _attempted.GetValueOrDefault(book.Id) != book.Version)
                    .Select(book => book.Id).ToArray();
            }
        }
    }

    public string? Version(Guid id)
    {
        lock (_gate) return _books.FirstOrDefault(book => book.Id == id).Version;
    }

    public bool ShouldWarmChapter(Guid id)
    {
        // The chapter LRU has twelve entries. Reserve it for six likely opens,
        // rather than evicting their resume chapters while preparing the rest.
        lock (_gate) return _books.Take(6).Any(book => book.Id == id);
    }

    public void Complete(Guid id, string? version)
    {
        lock (_gate)
            if (version is not null && _books.Any(book => book.Id == id && book.Version == version))
                _attempted[id] = version;
    }

    public void Clear()
    {
        lock (_gate) _attempted.Clear();
    }
}

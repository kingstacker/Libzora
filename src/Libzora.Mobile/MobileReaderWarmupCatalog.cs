using Libzora.Core;

namespace Libzora.Mobile;

/// <summary>Versioned idle preparation plan; metadata only, never retained book text or layouts.</summary>
public sealed class MobileReaderWarmupCatalog(int? maximumBooks = null)
{
    private readonly object _gate = new();
    private readonly int? _maximumBooks = maximumBooks is > 0 ? maximumBooks : null;
    private (Guid Id, string Version)[] _books = [];
    private readonly Dictionary<Guid, string> _attempted = [];

    // Leave room for a foreground open and keep at most six two-chapter
    // windows. A metadata edit does not turn an old book into a new import.
    public static int WarmupLimit(int maximumBooks) => Math.Clamp(maximumBooks - 1, 0, 6);

    public static (Guid Id, string Version)[] SelectCandidates(
        IReadOnlyList<Book> books, IReadOnlyList<ReadingDashboardBook> reading,
        DateTimeOffset now, int maximumBooks, long maximumBytes, bool indent,
        Func<BookFile, bool> isLocal, CancellationToken token = default)
    {
        var history = reading.GroupBy(item => item.BookId)
            .ToDictionary(group => group.Key, group => group.MaxBy(item => item.UpdatedAt)!);
        var recent = now.AddDays(-30);
        var imported = now.AddDays(-7);
        var candidates = new List<(BookFile File, Guid Id, DateTimeOffset Activity)>();
        foreach (var book in books)
        {
            token.ThrowIfCancellationRequested();
            history.TryGetValue(book.Id, out var last);
            if (book.ReadingStatus == LibraryReadingStatus.Finished || last?.HasFinished == true
                || (book.CreatedAt < imported && (last is null || last.UpdatedAt < recent))) continue;
            var file = book.Files.FirstOrDefault(item => item.Id == last?.BookFileId)
                ?? book.Files.OrderBy(item => FormatPriority(item.Format)).FirstOrDefault();
            if (file is null || FormatPriority(file.Format) is 1 or >= 5 || file.Size > maximumBytes) continue;
            candidates.Add((file, book.Id, last is null || last.UpdatedAt < book.CreatedAt ? book.CreatedAt : last.UpdatedAt));
        }

        // Bound file-system probes as well as actual preparation. Never walk a
        // cloud-only shelf looking for enough local books to fill the quota.
        return candidates.OrderByDescending(item => item.Activity).ThenBy(item => item.Id)
            .DistinctBy(item => item.Id).Take(WarmupLimit(maximumBooks))
            .Where(item =>
            {
                token.ThrowIfCancellationRequested();
                return isLocal(item.File);
            })
            .Select(item => (item.Id, $"{indent}:{item.File.Id}:{item.File.Sha256}:{item.File.RelativePath}:{item.File.Size}"))
            .ToArray();

        static int FormatPriority(string format) => format.Trim().TrimStart('.').ToLowerInvariant() switch
        {
            "epub" => 0, "pdf" => 1, "azw3" => 2, "mobi" => 3, "txt" => 4, _ => 5
        };
    }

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

    public Guid[] PendingBooks => PendingWithin(int.MaxValue);

    public Guid[] PendingWithin(int limit)
    {
        lock (_gate)
        {
            // Limit the eligible set before excluding completed attempts, so a
            // mode change cannot refill from books beyond the new limit.
            if (_attempted.Count == _books.Length) return [];
            return _books.Take(limit).Where(book => _attempted.GetValueOrDefault(book.Id) != book.Version)
                .Select(book => book.Id).ToArray();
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

    public void SuppressCurrentPlan()
    {
        // A manual cache clear must not immediately refill the same books.
        lock (_gate)
            foreach (var book in _books) _attempted[book.Id] = book.Version;
    }

    public void Clear()
    {
        lock (_gate) _attempted.Clear();
    }
}

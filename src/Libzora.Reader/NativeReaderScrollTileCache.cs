using Avalonia.Media.Imaging;

namespace Libzora;

/// <summary>UI-thread-owned, byte-bounded immutable raster tiles. Visible tiles are pinned for a draw.</summary>
internal sealed class NativeReaderScrollTileCache(long maximumBytes = 32L * 1024 * 1024) : IDisposable
{
    private readonly record struct Entry(WriteableBitmap Bitmap, long Bytes, long Used);
    private readonly Dictionary<int, Entry> _entries = [];
    private readonly List<WriteableBitmap> _retiring = [];
    private int _firstVisible, _lastVisible = -1;
    private long _visibleBytes;
    private bool IsVisible(int index) => index >= _firstVisible && index <= _lastVisible;
    private object? _scene;
    private long _clock;
    private long _bytes;
    internal long PaintCount { get; private set; }
    internal long HitCount { get; private set; }
    internal (int Count, long Bytes) Snapshot => (_entries.Count, _bytes);

    internal void BeginDraw(object scene, int first, int last)
    {
        // Bitmaps retired on an earlier frame are no longer referenced by the
        // pending compositor draw operations and can be freed safely.
        foreach (var retiring in _retiring) retiring.Dispose();
        _retiring.Clear();
        if (!Equals(_scene, scene))
        {
            Clear();
            _scene = scene;
        }
        if (first == _firstVisible && last == _lastVisible) return;
        _firstVisible = first;
        _lastVisible = last;
        _visibleBytes = 0;
        for (var index = first; index <= last; index++)
            if (_entries.TryGetValue(index, out var entry)) _visibleBytes += entry.Bytes;
    }

    // A visible tile with an outstanding decode can be drawn once, but not
    // served as a hit when a previously clipped portion enters the viewport.
    internal void RetireAfterDraw(WriteableBitmap bitmap) => _retiring.Add(bitmap);

    internal bool Contains(int index) => _entries.ContainsKey(index);

    internal WriteableBitmap? Get(int index)
    {
        if (!_entries.TryGetValue(index, out var entry)) return null;
        _entries[index] = entry with { Used = ++_clock };
        HitCount++;
        return entry.Bitmap;
    }

    internal bool CanStore(long bytes) => bytes > 0 && bytes <= maximumBytes - _visibleBytes;

    internal bool Store(int index, WriteableBitmap bitmap, long bytes)
    {
        if (!CanStore(bytes)) return false;
        while (_bytes + bytes > maximumBytes)
        {
            var oldest = long.MaxValue;
            var victim = 0;
            foreach (var pair in _entries)
            {
                if (IsVisible(pair.Key) || pair.Value.Used >= oldest) continue;
                oldest = pair.Value.Used;
                victim = pair.Key;
            }
            if (oldest == long.MaxValue) return false;
            Remove(victim);
        }
        Remove(index);
        _entries[index] = new(bitmap, bytes, ++_clock);
        _bytes += bytes;
        if (IsVisible(index)) _visibleBytes += bytes;
        PaintCount++;
        return true;
    }

    private void Remove(int index)
    {
        if (!_entries.Remove(index, out var entry)) return;
        _bytes -= entry.Bytes;
        if (IsVisible(index)) _visibleBytes -= entry.Bytes;
        _retiring.Add(entry.Bitmap);
    }

    internal void Clear()
    {
        // Keep the textures alive until the next BeginDraw: the compositor may
        // still be consuming the frame that referenced them.
        foreach (var entry in _entries.Values) _retiring.Add(entry.Bitmap);
        _entries.Clear();
        _firstVisible = 0;
        _lastVisible = -1;
        _visibleBytes = 0;
        _bytes = 0;
        _scene = null;
    }

    public void Dispose()
    {
        Clear();
        foreach (var bitmap in _retiring) bitmap.Dispose();
        _retiring.Clear();
    }
}

using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

/// Resolve quotes once per text revision. Page turns and reflow only test viewport membership.
public sealed class PageTabVisibility
{
    private string? _body;
    private string? _chapter;
    private IReadOnlyList<LocalPageTab>? _tabs;
    private readonly List<(Guid Id, ReaderContentPosition Position)> _anchors = [];
    private readonly List<Guid> _visible = [];
    private Guid[] _snapshot = [];

    public Guid[] Current(NativeReaderHost host, string chapter, IReadOnlyList<LocalPageTab> tabs)
    {
        if (host.HasLoadedFootnoteFragment || host.BodyText is not { } body || tabs.Count == 0) return [];
        if (!ReferenceEquals(_body, body) || _chapter != chapter || !ReferenceEquals(_tabs, tabs))
        {
            _body = body;
            _chapter = chapter;
            _tabs = tabs;
            _anchors.Clear();
            foreach (var tab in tabs)
                if (tab.ChapterPath == chapter && Resolve(host, tab) is { } offset)
                    _anchors.Add((tab.Id, new ReaderContentPosition { TextOffset = offset }));
        }
        _visible.Clear();
        foreach (var (id, position) in _anchors)
            if (host.IsContentPositionVisible(position)) _visible.Add(id);
        if (!_visible.SequenceEqual(_snapshot)) _snapshot = _visible.ToArray();
        return _snapshot;
    }

    public static int? Resolve(NativeReaderHost host, LocalPageTab tab)
    {
        if (string.IsNullOrWhiteSpace(tab.Quote) || host.BodyText is not { } body
            || !host.TryGetAnnotationRange(tab.Anchor(), out var start, out var end)) return null;
        // The annotation resolver accepts bare offsets as a last resort. Never
        // jump to unrelated text when the original quote has disappeared.
        var range = body.AsSpan(start, end - start);
        if (!range.Trim().Equals(tab.Quote.AsSpan().Trim(), StringComparison.OrdinalIgnoreCase)) return null;
        return start + (range.Length - range.TrimStart().Length);
    }
}

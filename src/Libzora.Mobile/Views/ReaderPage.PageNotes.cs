using Avalonia;
using Libzora.Core;

namespace Libzora.Mobile.Views;

public sealed record NativePageNote(Guid Id, int Page, string Label, string Quote, string Note, string Color);

public partial class ReaderPage
{
    private bool _placingPageNote;
    private ReaderAnnotation? _pageNoteDraft;

    public void NativePlacePageNote(bool enabled)
    {
        if (!_ready || _disposed || !(_isPdf || IsMangaMode)) throw new InvalidOperationException(UiText.Get("操作失败"));
        CancelPendingDelayedTap();
        StopScrollInertia();
        if (_isPdf) PdfSurface.CancelPointerInteraction();
        ClearSelection();
        _pageNoteDraft = null;
        _placingPageNote = enabled;
        SetChromeVisible(false);
    }

    private bool HandleMangaNoteTap(NativeReaderHost host, Point point)
    {
        if (_epubDocument is not { } doc || _turning || host.MangaNoteAt(point) is not { } hit) return _placingPageNote;
        if (!_placingPageNote)
        {
            if (hit.Existing is not { } id) return false;
            ShowAnnotation(id);
            return true;
        }
        var chapter = FindEpubChapter(doc, hit.Chapter);
        if (chapter >= 0) StartPageNote(ChapterPathAt(chapter), hit.Anchor.Encode(), MangaNoteLabel(chapter, hit.Anchor.Image));
        return true;
    }

    private string MangaNoteLabel(int chapter, int image)
    {
        var title = _epubDocument?.ChapterTitles.ElementAtOrDefault(chapter);
        if (string.IsNullOrWhiteSpace(title)) title = UiText.Get("第 {0} 章", chapter + 1);
        return $"{title} · {image + 1}";
    }

    private void StartPageNote(string chapter, string fragment, string label)
    {
        if (_bookFile is null) return;
        _placingPageNote = false;
        _pageNoteDraft = new ReaderAnnotation
        {
            BookId = _book.Id, BookFileId = _bookFile.Id, ChapterPath = chapter,
            Fragment = fragment, SelectedText = label,
            UnderlineStyle = "marker", Color = _shell.Preferences.Current.ReaderHighlightColor
        };
        NotifyNativeState();
        NativeDialogRequested?.Invoke(new NativeReaderDialog("pageNote", UiText.Get("批注"), _pageNoteDraft.SelectedText,
            _pageNoteDraft.Id, string.Empty, _pageNoteDraft.UnderlineStyle, _pageNoteDraft.Color));
    }

    public async Task NativeSavePageNoteAsync(Guid id, string note, string? color)
    {
        if (_pageNoteDraft is not { } draft || draft.Id != id || draft.BookFileId != _bookFile?.Id
            || string.IsNullOrWhiteSpace(note)) throw new InvalidOperationException(UiText.Get("操作失败"));
        draft.Note = note.Trim();
        draft.Color = MobilePreferences.NormalizeReaderHighlightColor(color);
        await SaveAnnotationAsync(draft);
        if (_pageNoteDraft == draft) _pageNoteDraft = null;
    }

    public NativePageNote[] NativePageNotes()
    {
        if (_isPdf) return NativePdfNotes();
        if (!IsMangaMode || _epubDocument is not { } doc) return [];
        var chapters = Enumerable.Range(0, doc.Chapters.Count).ToLookup(ChapterPathAt, StringComparer.Ordinal);
        var notes = new List<(int Chapter, MangaPointAnchor Anchor, NativePageNote Note)>();
        foreach (var note in _annotations)
        {
            if (!MangaPointAnchor.TryParse(note.Fragment, out var anchor) || !chapters.Contains(note.ChapterPath)) continue;
            var chapter = chapters[note.ChapterPath].First();
            notes.Add((chapter, anchor, new(note.Id, anchor.Image + 1, MangaNoteLabel(chapter, anchor.Image),
                string.Empty, note.Note, note.Color)));
        }
        return notes.OrderBy(n => n.Chapter).ThenBy(n => n.Anchor.Image).ThenBy(n => n.Anchor.Y).Select(n => n.Note).ToArray();
    }

    public async Task NativeJumpPageNoteAsync(Guid id)
    {
        if (_isPdf) { await NativeJumpPdfNoteAsync(id); return; }
        if (!_ready || _disposed || _turning || !IsMangaMode || _readerHost is not NativeReaderHost host
            || _epubDocument is not { } doc || _annotations.Find(a => a.Id == id) is not { } note
            || !MangaPointAnchor.TryParse(note.Fragment, out var anchor))
            throw new InvalidOperationException(UiText.Get("批注已不存在。"));
        // Resolve only against this file's spine, never navigate to a path from a synced note.
        var chapter = Enumerable.Range(0, doc.Chapters.Count).FirstOrDefault(i => ChapterPathAt(i) == note.ChapterPath, -1);
        if (chapter < 0) throw new InvalidOperationException(UiText.Get("批注已不存在。"));
        StopScrollInertia();
        MarkNativeNavigation();
        ClearActiveSyncedMarker();
        ClearSelection();
        if (chapter != _chapterIndex && !await NavigateToChapterAsync(host, chapter, new Uri(doc.Chapters[chapter]), allowPartialCompose: false))
            throw new InvalidOperationException(UiText.Get("操作失败"));
        var generation = BeginReaderNavigation();
        await EnsureLayoutCompleteAsync(_lifetime.Token);
        if (!IsReaderNavigationCurrent(generation, host, doc, chapter) || !host.RevealMangaNote(anchor))
            throw new InvalidOperationException(UiText.Get("操作失败"));
        UpdateEpubLabels();
        SetChromeVisible(false);
        _ = SaveProgressSoonAsync(force: true);
    }
}

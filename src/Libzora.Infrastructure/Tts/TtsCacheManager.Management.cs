using System.Security.Cryptography;
using System.Text;
using Libzora.Core;

namespace Libzora.Infrastructure;

public sealed record TtsAudioGroup(string BookId, string VoiceId, string Provider, string Model, string Voice,
    long Bytes, long FragmentBytes);
public sealed record TtsAudioInventory(string Revision, TtsAudioGroup[] Groups);
public sealed record TtsAudioRemoval(string Revision, string Scope, string BookId = "", string VoiceId = "");

public sealed partial class TtsCacheManager
{
    // IDs are selectors only. Never resolve a filename supplied by the UI or by SQLite.
    public static string AudioBookId(string bookKey) => ShortHash(bookKey);
    private sealed record AudioFile(string Path, string Book, string VoiceId, long Bytes, long Modified,
        TtsCacheEntryMetadata? Entry, bool Fragment);
    private sealed record AudioMarker(string Path, string[] Files);
    private sealed record AudioPlan(TtsAudioInventory Inventory, List<AudioFile> Files, List<AudioMarker> Markers);

    public async Task<TtsAudioInventory> InspectAudioAsync(string? bookKey, CancellationToken token)
    {
        await _capacityGate.WaitAsync(token).ConfigureAwait(false);
        try { return (await ScanAudioAsync(bookKey, token).ConfigureAwait(false)).Inventory; }
        finally { _capacityGate.Release(); }
    }

    // Callers also exclude playback, queued synthesis and reader changes for the duration.
    public async Task RemoveAudioAsync(string? bookKey, TtsAudioRemoval request, CancellationToken token)
    {
        await _capacityGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var plan = await ScanAudioAsync(bookKey, token).ConfigureAwait(false);
            if (plan.Inventory.Revision != request.Revision) throw new IOException();
            var files = plan.Files.Where(f => request.Scope switch
            {
                "all" when bookKey is null && request.BookId == "" && request.VoiceId == "" => true,
                "book" when request.VoiceId == "" => f.Book == request.BookId,
                "voice" => f.Book == request.BookId && f.VoiceId == request.VoiceId,
                "allFragments" when bookKey is null && request.BookId == "" && request.VoiceId == "" => f.Fragment,
                "fragments" when request.VoiceId == "" => f.Fragment && f.Book == request.BookId,
                _ => false
            }).Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
            if (files.Count == 0) throw new IOException();
            var markers = plan.Markers.Where(m => m.Files.Any(files.Contains)).ToArray();
            // A partial voice index must not invalidate an offline chapter from another group.
            if (markers.Any(m => !m.Files.All(files.Contains))) throw new IOException();
            token.ThrowIfCancellationRequested();
            lock (_pinGate)
            {
                if (files.Any(IsPinned)) throw new IOException();
                foreach (var marker in markers) File.Delete(marker.Path);
                foreach (var path in files)
                {
                    File.Delete(path);
                    UntrackKnownCachedPath(path);
                    File.Delete(path + ".timing.json");
                }
            }
            await _metadata.DeleteEntriesByRelativePathAsync(files.Select(f => Path.GetRelativePath(CacheRoot, f)),
                CancellationToken.None).ConfigureAwait(false);
        }
        finally { _capacityGate.Release(); }
    }

    private async Task<AudioPlan> ScanAudioAsync(string? bookKey, CancellationToken token)
    {
        var files = new List<AudioFile>();
        var markers = new List<AudioMarker>();
        var only = bookKey is null ? null : AudioBookId(bookKey);
        if (Directory.Exists(CacheRoot))
        {
            RequirePlain(CacheRoot);
            foreach (var sidecar in Directory.EnumerateFileSystemEntries(CacheRoot, "tts-cache.db*")) RequirePlain(sidecar);
            var index = (await _metadata.GetLruEvictionCandidatesAsync(token).ConfigureAwait(false))
                .ToLookup(entry => entry.RelativePath, StringComparer.Ordinal);
            foreach (var book in Directory.EnumerateDirectories(CacheRoot, "book_*"))
            {
                token.ThrowIfCancellationRequested();
                var id = Path.GetFileName(book)[5..];
                if (!IsHash(id, 16) || (only != null && id != only)) continue;
                RequirePlain(book);
                foreach (var chapter in Directory.EnumerateDirectories(book, "chapter_*"))
                {
                    if (!IsHash(Path.GetFileName(chapter)[8..], 16)) continue;
                    RequirePlain(chapter);
                    var audio = new Dictionary<string, FileInfo>(StringComparer.Ordinal);
                    var manifests = new List<FileInfo>();
                    foreach (var path in Directory.EnumerateFiles(chapter))
                    {
                        token.ThrowIfCancellationRequested();
                        RequirePlain(path);
                        var info = new FileInfo(path);
                        if (!IsHash(Path.GetFileNameWithoutExtension(path), 64)) continue;
                        if (info.Extension == ".chapter-ready") manifests.Add(info);
                        else if (CacheAudioExtensions.Contains(info.Extension, StringComparer.Ordinal) && info.Length > 0)
                            audio.Add(info.Name, info);
                    }
                    // Only a complete, valid manifest protects a segment from fragment cleanup.
                    // Union across *all* voices and revisions, including older offline presets.
                    var referenced = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var marker in manifests)
                    {
                        token.ThrowIfCancellationRequested();
                        if (marker.Length is <= 0 or > MaximumPreparedManifestBytes) continue;
                        var names = File.ReadAllLines(marker.FullName);
                        if (names.Length is <= 0 or > MaximumPreparedSegments || !names.All(audio.ContainsKey)) continue;
                        referenced.UnionWith(names);
                        markers.Add(new(marker.FullName, names.Select(n => audio[n].FullName).ToArray()));
                    }
                    foreach (var (name, file) in audio)
                    {
                        var entry = index[Path.GetRelativePath(CacheRoot, file.FullName)].FirstOrDefault(e =>
                            AudioBookId(e.BookKey) == id && ShortHash(e.ChapterKey) == Path.GetFileName(chapter)[8..]
                            && e.CacheKey + "." + e.AudioFormat == name);
                        var voice = entry is null ? "unknown" : ShortHash($"{entry.Provider}\0{entry.Model}\0{entry.Voice}");
                        files.Add(new(file.FullName, id, voice, file.Length, file.LastWriteTimeUtc.Ticks, entry,
                            !referenced.Contains(name)));
                    }
                }
            }
        }
        var groups = files.GroupBy(f => (f.Book, f.VoiceId)).Select(group =>
        {
            var entry = group.First().Entry;
            return new TtsAudioGroup(group.Key.Book, group.Key.VoiceId, entry?.Provider ?? "", entry?.Model ?? "",
                entry?.Voice ?? "", group.Sum(f => f.Bytes), group.Where(f => f.Fragment).Sum(f => f.Bytes));
        }).OrderByDescending(g => g.Bytes).ToArray();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(CacheRoot + "\0" + (only ?? "*") + "\n"));
        foreach (var file in files.OrderBy(f => f.Path, StringComparer.Ordinal))
            hash.AppendData(Encoding.UTF8.GetBytes($"{file.Path}\0{file.VoiceId}:{file.Bytes}:{file.Modified}:{file.Fragment}\n"));
        foreach (var marker in markers.OrderBy(m => m.Path, StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(marker.Path + "\n"));
            foreach (var path in marker.Files) hash.AppendData(Encoding.UTF8.GetBytes(Path.GetFileName(path) + "\n"));
        }
        return new(new(Convert.ToHexString(hash.GetHashAndReset()), groups), files, markers);
    }

    private static void RequirePlain(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException();
    }

    private static bool IsHash(string value, int size) => value.Length == size &&
        value.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0;
}

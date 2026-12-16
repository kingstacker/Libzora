using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Libzora.Infrastructure;

/// <summary>
/// Read-only admission for a migration preview from a sealed, externally fenced
/// export. V1 CloudKit itself has no such authority. No native/store/network
/// adapter is registered and this code cannot write, activate or clean a zone.
/// </summary>
internal static class CloudKitV1ReadOnlyEvidenceVerifier
{
    internal enum Blocker
    {
        None, NoProviderFence, UntrustedProof, CrossScope, StaleOrMovingFence,
        InvalidOrIncompleteInventory, ArtifactMismatch, UnsafeSnapshot
    }

    private const int MaxProof = 2 * 1024 * 1024;
    private const int MaxArtifact = 8 * 1024 * 1024;
    private const long MaxArtifactsTotal = 128 * 1024 * 1024;
    private const int MaxHeads = 1024;
    private const int MaxObjects = 4096;
    private static readonly long MaxWindowMilliseconds = TimeSpan.FromMinutes(15).Ticks / TimeSpan.TicksPerMillisecond;
    private static readonly JsonSerializerOptions Strict = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 25
    };

    internal sealed record Scope(string Container, string AppleEnvironment, string AppleIdentityFingerprint,
        Guid AccountId, string Region)
    {
        internal string Fingerprint()
        {
            // Same Apple/iCloud/Libzora account + environment + region, with
            // guarded components; never confuse Beta and App Store data.
            if (Container is not { Length: > 7 and <= 160 } || !Container.StartsWith("iCloud.", StringComparison.Ordinal) ||
                Container.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-')) ||
                AppleEnvironment is not ("development" or "production") ||
                !Hex(AppleIdentityFingerprint) || AccountId == Guid.Empty ||
                Region is not ("international" or "china"))
                throw new ArgumentException("Invalid sealed export scope.");
            return Digest(Encoding.UTF8.GetBytes(
                $"libzora/cloudkit/v1-frozen-export/v1\n{Container}\n{AppleEnvironment}\n{AppleIdentityFingerprint}\n{AccountId:N}\n{Region}"));
        }

        internal string ObjectKeyFingerprint(string key)
        {
            var prefix = $"regions/{Region}/libzora/objects/encrypted/";
            if (key is null || !key.StartsWith(prefix, StringComparison.Ordinal))
                throw new ArgumentException("Not a scoped V1 encrypted object.");
            var tail = key.AsSpan(prefix.Length);
            if (tail.Length != 129 || tail[64] != '/' || !Hex(tail[..64]) || !Hex(tail[65..]))
                throw new ArgumentException("Not an exact V1 encrypted object ID.");
            return Digest(Encoding.UTF8.GetBytes($"{Fingerprint()}\n{key}"));
        }
    }

    internal sealed record SignedBytes(ReadOnlyMemory<byte> Payload, ReadOnlyMemory<byte> Signature);
    internal sealed record Freeze(string ScopeFingerprint, string Epoch, long StartedAtMs, long SealedAtMs,
        long ExpiresAtMs, long WriterGenerationBefore, long WriterGenerationAfter, bool ProviderEnforced,
        int OutstandingWriters, string InventoryFingerprint);
    internal sealed record ObjectEntry(string Key, string ContentFingerprint);
    internal sealed record Inventory(string ScopeFingerprint, string Epoch, long CapturedAtMs,
        bool AuthoritativeCompleteInventory, CloudKitV1ReadOnlyMigrationPlan.Head[] Heads, ObjectEntry[] Objects);
    internal sealed record SnapshotBody(string Device, CloudKitV1ReadOnlyMigrationPlan.Book[] Active,
        Guid[] Tombstones, bool HasUnmappedHistory);
    internal sealed record Pins(ReadOnlyMemory<byte> IndependentFreezeKey, ReadOnlyMemory<byte> CompleteInventoryKey);

    internal sealed record Review(Blocker Why, CloudKitV1ReadOnlyMigrationPlan.ReadOnlyReview? CopyPreview = null,
        int SharedObjects = 0, int UnreferencedObjects = 0);

    // Always reject the current LIVE V1 code path. Watching indexed snapshots
    // stop changing, checking a local toggle, logging out a device, or supplying
    // a hand-written "frozen" flag cannot prove default-zone Apple writes ceased.
    internal static Review ReviewLiveDefaultZone() => new(Blocker.NoProviderFence);

    // This evaluator is exercised only with synthetic offline evidence. Pins
    // must come from two distinct independently provisioned trust roots, never
    // from the candidate export or UI. No production pins/provider exist today.
    // A positive result permits a copy preview only: not a write, activation,
    // or any claim that legacy records were removed.
    internal static Review ReviewSealedExport(Scope scope, Pins provisionedPins, SignedBytes freezeEnvelope,
        SignedBytes inventoryEnvelope, IReadOnlyDictionary<string, ReadOnlyMemory<byte>> snapshotArtifacts,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> objectArtifacts, DateTimeOffset now)
    {
        // Copy the small proof envelopes once; all equality/hashes and parsing
        // use the signed bytes, not a separately supplied decoded object.
        try
        {
            if (freezeEnvelope.Payload.Length is < 1 or > MaxProof || inventoryEnvelope.Payload.Length is < 1 or > MaxProof)
                return new(Blocker.UntrustedProof);
            var freezeBytes = freezeEnvelope.Payload.ToArray();
            var inventoryBytes = inventoryEnvelope.Payload.ToArray();
            if (provisionedPins.IndependentFreezeKey.Span.SequenceEqual(provisionedPins.CompleteInventoryKey.Span) ||
                !Verified(provisionedPins.IndependentFreezeKey.Span, freezeBytes, freezeEnvelope.Signature.Span) ||
                !Verified(provisionedPins.CompleteInventoryKey.Span, inventoryBytes, inventoryEnvelope.Signature.Span))
                return new(Blocker.UntrustedProof);
            var freeze = JsonSerializer.Deserialize<Freeze>(freezeBytes, Strict);
            var inventory = JsonSerializer.Deserialize<Inventory>(inventoryBytes, Strict);
            if (freeze is null || inventory is null ||
                !freezeBytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(freeze, Strict)) ||
                !inventoryBytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(inventory, Strict)))
                return new(Blocker.InvalidOrIncompleteInventory);
            var scopeFingerprint = scope.Fingerprint();
            if (freeze.ScopeFingerprint != scopeFingerprint || inventory.ScopeFingerprint != scopeFingerprint)
                return new(Blocker.CrossScope);
            if (!freeze.ProviderEnforced || freeze.OutstandingWriters != 0)
                return new(Blocker.NoProviderFence);
            if (!Hex(freeze.Epoch) || inventory.Epoch != freeze.Epoch ||
                freeze.InventoryFingerprint != Digest(inventoryBytes) ||
                freeze.WriterGenerationBefore <= 0 || freeze.WriterGenerationBefore != freeze.WriterGenerationAfter ||
                !CheckTiming(freeze, inventory, now))
                return new(Blocker.StaleOrMovingFence);
            return ReviewInventory(scope, inventory, snapshotArtifacts, objectArtifacts);
        }
        catch (ArgumentException) { return new(Blocker.InvalidOrIncompleteInventory); }
        catch (JsonException) { return new(Blocker.InvalidOrIncompleteInventory); }
        catch (CryptographicException) { return new(Blocker.UntrustedProof); }
    }

    private static bool CheckTiming(Freeze fence, Inventory inventory, DateTimeOffset now)
    {
        var instant = now.ToUnixTimeMilliseconds();
        return fence.StartedAtMs > 0 && fence.StartedAtMs <= inventory.CapturedAtMs &&
            inventory.CapturedAtMs <= fence.SealedAtMs && fence.SealedAtMs <= instant &&
            instant < fence.ExpiresAtMs && fence.ExpiresAtMs - fence.StartedAtMs <= MaxWindowMilliseconds;
    }

    private static Review ReviewInventory(Scope scope, Inventory inventory,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> snapshotArtifacts,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> objectArtifacts)
    {
        if (!inventory.AuthoritativeCompleteInventory || inventory.Heads is not { Length: > 0 and <= MaxHeads } ||
            inventory.Objects is not { Length: <= MaxObjects } ||
            snapshotArtifacts.Count != inventory.Heads.Length || objectArtifacts.Count != inventory.Objects.Length ||
            inventory.Heads.Any(h => h is null || !Hex(h.Device) || !Hex(h.ArtifactFingerprint)) ||
            inventory.Objects.Any(entry => entry is null || !Hex(entry.ContentFingerprint)) ||
            inventory.Heads.Select(h => h.Device).Distinct(StringComparer.Ordinal).Count() != inventory.Heads.Length ||
            inventory.Objects.Select(entry => entry.Key).Distinct(StringComparer.Ordinal).Count() != inventory.Objects.Length ||
            !Bounded(snapshotArtifacts.Values, objectArtifacts.Values))
            return new(Blocker.InvalidOrIncompleteInventory);

        var exact = new HashSet<CloudKitV1ReadOnlyMigrationPlan.Asset>();
        foreach (var entry in inventory.Objects)
        {
            var keyFingerprint = scope.ObjectKeyFingerprint(entry.Key);
            if (!objectArtifacts.TryGetValue(entry.Key, out var raw) || Digest(raw.Span) != entry.ContentFingerprint)
                return new(Blocker.ArtifactMismatch);
            exact.Add(new(keyFingerprint, entry.ContentFingerprint));
        }

        var verified = new List<CloudKitV1ReadOnlyMigrationPlan.VerifiedSnapshot>(inventory.Heads.Length);
        foreach (var head in inventory.Heads)
        {
            if (!snapshotArtifacts.TryGetValue(head.Device, out var raw)) return new(Blocker.ArtifactMismatch);
            var bytes = raw.ToArray();
            if (Digest(bytes) != head.ArtifactFingerprint) return new(Blocker.ArtifactMismatch);
            // This is a signed normalized export projection, not plaintext
            // guessed from an opaque V1 asset. The external, trusted export
            // authority must authenticate/decrypt the original snapshots first.
            var snapshot = JsonSerializer.Deserialize<SnapshotBody>(bytes, Strict);
            if (snapshot is null || snapshot.Device != head.Device || snapshot.Tombstones is null ||
                snapshot.Active is null || snapshot.Active.Any(book =>
                    book is null || book.Assets is null || book.Assets.Any(asset => asset is null)) ||
                snapshot.Active.Select(book => book.Id).Distinct().Count() != snapshot.Active.Length ||
                snapshot.Tombstones.Distinct().Count() != snapshot.Tombstones.Length ||
                !bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(snapshot, Strict)))
                return new(Blocker.InvalidOrIncompleteInventory);
            verified.Add(new(head, snapshot.Active, snapshot.Tombstones, snapshot.HasUnmappedHistory));
        }

        var plan = CloudKitV1ReadOnlyMigrationPlan.Review(true, inventory.Heads, verified, exact);
        if (plan.Why != CloudKitV1ReadOnlyMigrationPlan.Blocker.None)
            return new(Blocker.UnsafeSnapshot, plan);

        var references = plan.Candidates.SelectMany(book => book.Assets).GroupBy(asset => asset).ToArray();
        // Only counts, never a suggested delete list. Unreferenced V1 artifacts
        // stay in the source; the review authorizes no destructive action.
        return new(Blocker.None, plan, references.Count(group => group.Count() > 1), exact.Count - references.Length);
    }

    private static bool Bounded(IEnumerable<ReadOnlyMemory<byte>> snapshots, IEnumerable<ReadOnlyMemory<byte>> objects)
    {
        long total = 0;
        foreach (var data in snapshots.Concat(objects))
        {
            if (data.Length is < 1 or > MaxArtifact || (total += data.Length) > MaxArtifactsTotal) return false;
        }
        return true;
    }

    private static bool Verified(ReadOnlySpan<byte> pin, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> signature)
    {
        if (pin.Length is < 64 or > 160 || signature.Length != 64) return false; // exact P-256 / P1363 signatures
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(pin, out var consumed);
        return consumed == pin.Length && pin.SequenceEqual(key.ExportSubjectPublicKeyInfo()) && key.KeySize == 256 &&
            key.ExportParameters(false).Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value &&
            key.VerifyData(payload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    internal static string Digest(ReadOnlySpan<byte> value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    private static bool Hex(string? value) => value is not null && Hex(value.AsSpan());
    private static bool Hex(ReadOnlySpan<char> value)
    {
        if (value.Length != 64) return false;
        foreach (var c in value)
            if (!char.IsAsciiHexDigitLower(c) && !char.IsAsciiDigit(c)) return false;
        return true;
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Libzora.Infrastructure;
using Xunit;
using Gate = Libzora.Infrastructure.CloudKitV1ReadOnlyEvidenceVerifier;
using Plan = Libzora.Infrastructure.CloudKitV1ReadOnlyMigrationPlan;

namespace Libzora.Tests;

public sealed class CloudKitV1ReadOnlyEvidenceVerifierTests
{
    private static string Hex(char c) => new(c, 64);
    private static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);
    private static string Key(char tail, string region = "international") => $"regions/{region}/libzora/objects/encrypted/{Hex('a')}/{Hex(tail)}";
    private static readonly string Shared = Key('b'), Independent = Key('c'), Orphan = Key('d');
    private static readonly string DeviceA = Hex('1'), DeviceB = Hex('2');
    private static readonly Guid BookA = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid BookB = Guid.Parse("20000000-0000-0000-0000-000000000002");

    private sealed class Fixture : IDisposable
    {
        internal readonly ECDsa FreezeKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        internal readonly ECDsa InventoryKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        internal readonly Gate.Scope Scope = new("iCloud.com.example.libzora.fixture", "development",
            Hex('e'), Guid.Parse("f0000000-0000-0000-0000-000000000000"), "international");
        internal readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeMilliseconds(2_000_000_000_000);
        internal readonly Dictionary<string, ReadOnlyMemory<byte>> Snapshots = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, ReadOnlyMemory<byte>> Objects = new(StringComparer.Ordinal)
        {
            [Shared] = Bytes("same encrypted fixture used by two books"),
            [Independent] = Bytes("independent encrypted fixture"),
            [Orphan] = Bytes("unreferenced fixture, not a deletion target")
        };
        private readonly Gate.Inventory _baseline;

        internal Fixture()
        {
            Set(new(DeviceA, [new(BookA, Hex('a'), [Asset(Shared), Asset(Independent)])], [], false));
            Set(new(DeviceB, [new(BookB, Hex('b'), [Asset(Shared)])], [], false));
            _baseline = Rebuild();
        }

        internal void Set(Gate.SnapshotBody snapshot) =>
            Snapshots[snapshot.Device] = JsonSerializer.SerializeToUtf8Bytes(snapshot);
        internal Plan.Asset Asset(string key) => new(Scope.ObjectKeyFingerprint(key), Gate.Digest(Objects[key].Span));
        internal Gate.Inventory Rebuild() => new(Scope.Fingerprint(), Hex('f'), Now.AddSeconds(-30).ToUnixTimeMilliseconds(),
            true, Snapshots.Select(p => new Plan.Head(p.Key, Gate.Digest(p.Value.Span))).ToArray(),
            Objects.Select(p => new Gate.ObjectEntry(p.Key, Gate.Digest(p.Value.Span))).ToArray());
        internal Gate.Pins Pins() => new(FreezeKey.ExportSubjectPublicKeyInfo(), InventoryKey.ExportSubjectPublicKeyInfo());

        internal (Gate.SignedBytes Freeze, Gate.SignedBytes Inventory) Sign(Gate.Inventory? inventory = null,
            Func<Gate.Freeze, Gate.Freeze>? edit = null)
        {
            var proof = Sign(JsonSerializer.SerializeToUtf8Bytes(inventory ?? _baseline), InventoryKey);
            var barrier = new Gate.Freeze(Scope.Fingerprint(), Hex('f'), Now.AddMinutes(-1).ToUnixTimeMilliseconds(),
                Now.AddSeconds(-5).ToUnixTimeMilliseconds(), Now.AddMinutes(4).ToUnixTimeMilliseconds(),
                41, 41, true, 0, Gate.Digest(proof.Payload.Span));
            return (Sign(JsonSerializer.SerializeToUtf8Bytes(edit?.Invoke(barrier) ?? barrier), FreezeKey), proof);
        }

        internal Gate.Review Review(Gate.Inventory? inventory = null, Func<Gate.Freeze, Gate.Freeze>? edit = null)
        {
            var proof = Sign(inventory, edit);
            return Gate.ReviewSealedExport(Scope, Pins(), proof.Freeze, proof.Inventory, Snapshots, Objects, Now);
        }

        private static Gate.SignedBytes Sign(byte[] raw, ECDsa key) => new(raw,
            key.SignData(raw, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        public void Dispose() { FreezeKey.Dispose(); InventoryKey.Dispose(); }
    }

    [Fact]
    public void ActualV1DefaultZoneNeverReturnsAFreezeOrMigrationCandidate() =>
        Assert.Equal(new Gate.Review(Gate.Blocker.NoProviderFence), Gate.ReviewLiveDefaultZone());

    [Fact]
    public void IndependentSignedFreezeAndExactClosureGivePreviewNotDeletion()
    {
        using var f = new Fixture();
        var review = f.Review();
        Assert.Equal(Gate.Blocker.None, review.Why);
        Assert.Equal(1, review.SharedObjects);
        Assert.Equal(1, review.UnreferencedObjects);
        Assert.Equal(new[] { BookA, BookB }, review.CopyPreview!.Candidates.Select(book => book.Id));
        Assert.Equal(3, f.Objects.Count); // no deletion API available
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void StableLocalViewsOrInflightWritersCannotAuthorizeMigration(int change)
    {
        using var f = new Fixture();
        var review = f.Review(edit: freeze => change switch
        {
            0 => freeze with { ProviderEnforced = false },
            1 => freeze with { OutstandingWriters = 1 },
            2 => freeze with { WriterGenerationAfter = freeze.WriterGenerationBefore + 1 },
            3 => freeze with { ExpiresAtMs = f.Now.ToUnixTimeMilliseconds() },
            4 => freeze with { SealedAtMs = f.Now.AddSeconds(2).ToUnixTimeMilliseconds() },
            _ => freeze with { Epoch = Hex('7') }
        });
        Assert.Equal(new Gate.Review(change < 2 ? Gate.Blocker.NoProviderFence : Gate.Blocker.StaleOrMovingFence), review);
    }

    [Fact]
    public void IncompleteProviderInventoryDuplicateObjectsAndLostDeviceHeadsFailClosed()
    {
        using var f = new Fixture();
        var inv = f.Rebuild();
        Assert.Equal(Gate.Blocker.InvalidOrIncompleteInventory, f.Review(inv with { AuthoritativeCompleteInventory = false }).Why);
        Assert.Equal(Gate.Blocker.InvalidOrIncompleteInventory, f.Review(inv with { Heads = [inv.Heads[0], inv.Heads[0]] }).Why);
        Assert.Equal(Gate.Blocker.InvalidOrIncompleteInventory,
            f.Review(inv with { Objects = [inv.Objects[0], inv.Objects[0], inv.Objects[2]] }).Why);
        f.Snapshots.Remove(DeviceA);
        Assert.Equal(Gate.Blocker.InvalidOrIncompleteInventory, f.Review().Why);
    }

    [Fact]
    public void ForgedOrTamperedAttestationAndCrossEnvironmentReplayReturnNoPreview()
    {
        using var f = new Fixture();
        using var stranger = new Fixture();
        var (freeze, inventory) = f.Sign();
        Gate.Review Verify(Gate.Scope scope, Gate.Pins pins, Gate.SignedBytes proof) =>
            Gate.ReviewSealedExport(scope, pins, freeze, proof, f.Snapshots, f.Objects, f.Now);
        Assert.Equal(Gate.Blocker.UntrustedProof, Verify(f.Scope, stranger.Pins(), inventory).Why);
        Assert.Equal(Gate.Blocker.UntrustedProof,
            Verify(f.Scope, new(f.Pins().IndependentFreezeKey, f.Pins().IndependentFreezeKey), inventory).Why);
        var tampered = inventory.Payload.ToArray();
        tampered[^1] ^= 1;
        Assert.Equal(Gate.Blocker.UntrustedProof, Verify(f.Scope, f.Pins(), inventory with { Payload = tampered }).Why);
        Assert.Equal(Gate.Blocker.CrossScope, Verify(f.Scope with { AppleEnvironment = "production" }, f.Pins(), inventory).Why);
        Assert.Equal(Gate.Blocker.CrossScope, Verify(f.Scope with { AccountId = Guid.NewGuid() }, f.Pins(), inventory).Why);
    }

    [Fact]
    public void ValidFreezeCannotBeReusedForAnotherProperlySignedInventory()
    {
        using var f = new Fixture();
        var (freeze, _) = f.Sign();
        var changed = f.Sign(f.Rebuild() with { CapturedAtMs = f.Now.AddSeconds(-25).ToUnixTimeMilliseconds() });
        Assert.Equal(new Gate.Review(Gate.Blocker.StaleOrMovingFence),
            Gate.ReviewSealedExport(f.Scope, f.Pins(), freeze, changed.Inventory, f.Snapshots, f.Objects, f.Now));
    }

    [Fact]
    public void ChangedObjectBytesChangedHeadAndForeignRegionRemainUnverified()
    {
        using var f = new Fixture();
        var inv = f.Rebuild();
        var goodObject = f.Objects[Shared];
        f.Objects[Shared] = Bytes("wrong encrypted bytes");
        Assert.Equal(Gate.Blocker.ArtifactMismatch, f.Review(inv).Why);
        f.Objects[Shared] = goodObject;
        var goodHead = f.Snapshots[DeviceB];
        f.Snapshots[DeviceB] = Bytes("rewritten snapshot after attestation");
        Assert.Equal(Gate.Blocker.ArtifactMismatch, f.Review(inv).Why);
        f.Snapshots[DeviceB] = goodHead;
        f.Objects.Remove(Shared);
        f.Objects[Key('b', "china")] = goodObject;
        Assert.Equal(Gate.Blocker.InvalidOrIncompleteInventory, f.Review(f.Rebuild()).Why);
    }

    [Fact]
    public void MissingReferencesUnmappedHistoryAndCompetingTombstonesBlockWholePreview()
    {
        using var f = new Fixture();
        var goodBytes = f.Objects[Shared];
        f.Objects.Remove(Shared);
        var missing = f.Review(f.Rebuild());
        Assert.Equal(Gate.Blocker.UnsafeSnapshot, missing.Why);
        Assert.Equal(Plan.Blocker.UnverifiedObject, missing.CopyPreview!.Why);
        Assert.Empty(missing.CopyPreview.Candidates);
        f.Objects[Shared] = goodBytes;
        f.Set(new(DeviceB, [new(BookB, Hex('b'), [f.Asset(Shared)])], [], true));
        Assert.Equal(Plan.Blocker.UnsupportedHistory, f.Review(f.Rebuild()).CopyPreview!.Why);
        f.Set(new(DeviceB, [new(BookB, Hex('b'), [f.Asset(Shared)])], [BookA], false));
        var conflict = f.Review(f.Rebuild());
        Assert.Equal(Plan.Blocker.AmbiguousBook, conflict.CopyPreview!.Why);
        Assert.Empty(conflict.CopyPreview.Candidates);
    }
}

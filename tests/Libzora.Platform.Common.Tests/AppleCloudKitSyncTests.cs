using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Platform.Common;
using Xunit;

namespace Libzora.Platform.Common.Tests;

public sealed class AppleCloudKitSyncTests
{
    private const string DeviceKey = "regions/international/libzora/devices/ea30d902e6d94165a7c19bbfe6ea1f54/snapshot.bin";
    private static S3SyncSettings Profile => new()
    {
        Provider = SyncProvider.ICloud,
        Enabled = true,
        AccountRegion = AccountRegion.International,
        AccountUserId = Guid.Parse("c0513a1c-cc15-4005-ab4a-2166141068a5"),
        AccountServerUrl = "https://example.invalid",
        EncryptionKey = "synthetic fixture key",
        Prefix = "old-custom-prefix",
        ICloudAccountIdentity = "legacy-drive-token"
    };

    [Fact]
    public async Task LegacyAndV1ProfilesRequireExplicitV2EnableAndNeverRebindOnAppleSwitch()
    {
        var identity = new string('a', 64);
        var probes = 0;
        var ensureCalls = 0;
        var factory = new AppleCloudKitSyncProviderFactory((_, a, _, _, _, _, _) =>
        {
            if (a == 7)
            {
                ensureCalls++;
                return (0, null);
            }
            Assert.Equal(0, a);
            probes++;
            return (0, identity);
        });
        Assert.True(factory.Descriptor.Capabilities.ReliableListing);
        Assert.True(factory.Descriptor.Capabilities.ReliableLastModified);
        Assert.False(factory.IsLocallyActivated(Profile));
        Assert.False(factory.IsLocallyActivated(Profile with { ICloudAccountIdentity = "ck1:" + identity }));
        Assert.False(factory.IsLocallyActivated(Profile with { ICloudAccountIdentity = "ck-beta1:" + identity }));
        Assert.Throws<InvalidOperationException>(() => factory.Create(Profile));
        Assert.Equal(0, probes);
        Assert.Equal(SyncProviderReadinessState.Ready,
            (await factory.CheckReadinessAsync(Profile, default)).State);
        var enabled = await factory.BindOnEnableAsync(Profile, default);
        Assert.Equal(1, ensureCalls);
        Assert.True(factory.IsLocallyActivated(enabled));
        var other = (AccountServerEndpoints.IsFullBetaBuild ? "ck2:" : "ck-beta2:") + identity;
        Assert.False(factory.IsLocallyActivated(enabled with { ICloudAccountIdentity = other }));
        Assert.Equal("libzora", enabled.Prefix);
        Assert.Contains("cloudkit-v2|", factory.BuildStorageIdentity(enabled));
        Assert.NotEqual(factory.BuildStorageIdentity(Profile), factory.BuildStorageIdentity(enabled));
        Assert.Equal("old-custom-prefix", Profile.Prefix);
        identity = new string('b', 64);
        Assert.Equal(SyncProviderReadinessState.AccountChanged,
            (await factory.CheckReadinessAsync(enabled, default)).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => factory.BindOnEnableAsync(enabled, default));
    }

    [Fact]
    public async Task AppleSignOutAndUnboundLibzoraAccountCannotEnable()
    {
        var calls = 0;
        var factory = new AppleCloudKitSyncProviderFactory((_, _, _, _, _, _, _) =>
        {
            calls++;
            return (2, null);
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            factory.BindOnEnableAsync(Profile with { AccountUserId = Guid.Empty }, default));
        Assert.Equal(0, calls);
        Assert.Equal(SyncProviderReadinessState.SignedOut,
            (await factory.CheckReadinessAsync(Profile, default)).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => factory.BindOnEnableAsync(Profile, default));
    }

    [Fact]
    public async Task BackendRejectionDoesNotActivateSettingsEvenIfAppleIdentityIsAvailable()
    {
        var factory = new AppleCloudKitSyncProviderFactory((_, action, _, _, _, _, _) =>
            action == 0 ? (0, new string('a', 64)) : (6, null));
        await Assert.ThrowsAsync<IOException>(() => factory.BindOnEnableAsync(Profile, default));
        Assert.False(factory.IsLocallyActivated(Profile));
    }

    [Fact]
    public void ZoneIsAccountRegionAndServerScopedButNotKeyOrDeviceScoped()
    {
        var zone = AppleCloudKitSyncProviderFactory.ZoneName(Profile);
        Assert.Matches("^lz-sync-v2-[0-9a-f]{64}$", zone);
        Assert.Equal(zone, AppleCloudKitSyncProviderFactory.ZoneName(Profile with
        {
            Prefix = "anything", EncryptionKey = "different", ICloudAccountIdentity = "local-fingerprint"
        }));
        Assert.NotEqual(zone, AppleCloudKitSyncProviderFactory.ZoneName(Profile with { AccountUserId = Guid.Empty }));
        Assert.NotEqual(zone, AppleCloudKitSyncProviderFactory.ZoneName(Profile with { AccountRegion = AccountRegion.China }));
        Assert.NotEqual(zone, AppleCloudKitSyncProviderFactory.ZoneName(Profile with { AccountServerUrl = "https://other.invalid" }));
    }

    [Fact]
    public async Task TwoIndependentStoresSaveReadListAndBatchDeleteTheSameOpaqueObjects()
    {
        var apple = new string('a', 64);
        var zoneCreated = false;
        var records = new Dictionary<string, (string Key, byte[] Data, long Modified)>();
        var batchCalls = 0;
        var factory = new AppleCloudKitSyncProviderFactory((zone, action, record, key, path, account, _) =>
        {
            if (action == 0) return (0, apple);
            Assert.Equal(AppleCloudKitSyncProviderFactory.ZoneName(Profile), zone);
            Assert.Equal(apple, account);
            switch (action)
            {
                case 7:
                    zoneCreated = true;
                    return (0, null);
                case 6:
                    Assert.Null(record);
                    return zoneCreated && records.Count > 0 ? (0, null) : (8, null);
                case 1:
                {
                    Assert.Null(record);
                    Assert.NotNull(key);
                    if (!zoneCreated || records.Count == 0) return (8, null);
                    var items = records.Values
                        .Where(item => item.Key.StartsWith(key!, StringComparison.Ordinal))
                        .OrderBy(item => item.Key, StringComparer.Ordinal)
                        .Select(item => new { k = item.Key, m = item.Modified })
                        .ToArray();
                    return (0, JsonSerializer.Serialize(items));
                }
                case 11:
                {
                    using var request = JsonDocument.Parse(key!);
                    Assert.Equal(DeviceKey, request.RootElement.GetProperty("key").GetString());
                    Assert.Equal("", request.RootElement.GetProperty("tag").GetString());
                    Assert.Equal(0, request.RootElement.GetProperty("groups").GetArrayLength());
                    Assert.Equal("obj-" + AppleCloudKitSyncProviderFactory.Hash(zone + "\n" + DeviceKey), record);
                    records[record!] = (DeviceKey, File.ReadAllBytes(path!), 1_734_400_000L);
                    return (0, "created-tag");
                }
                case 8:
                {
                    Assert.Null(record);
                    Assert.NotNull(key);
                    batchCalls++;
                    var keys = JsonSerializer.Deserialize<string[]>(key!)!;
                    Assert.InRange(keys.Length, 1, 32);
                    foreach (var logical in keys)
                        records.Remove("obj-" + AppleCloudKitSyncProviderFactory.Hash(zone + "\n" + logical));
                    return (0, null);
                }
            }
            Assert.NotNull(record);
            Assert.NotNull(key);
            Assert.Equal("obj-" + AppleCloudKitSyncProviderFactory.Hash(zone + "\n" + key), record);
            switch (action)
            {
                case 2: return records.ContainsKey(record) ? (0, null) : (1, null);
                case 3:
                    if (!records.TryGetValue(record, out var item)) return (1, null);
                    Assert.False(File.Exists(path));
                    File.WriteAllBytes(path!, item.Data);
                    return (0, "created-tag");
                case 4:
                    zoneCreated = true;
                    records[record] = (key, File.ReadAllBytes(path!), 1_734_400_000L);
                    return (0, null);
                case 5:
                    records.Remove(record);
                    return (0, null);
                default: throw new InvalidOperationException();
            }
        });
        using var sender = factory.Create(await factory.BindOnEnableAsync(Profile, default));
        using var receiver = factory.Create(await factory.BindOnEnableAsync(Profile with { Prefix = "ignored" }, default));
        await sender.TestWriteAsync("regions/international/libzora/", default);
        Assert.Empty(await receiver.ListKeysAsync("regions/international/libzora/devices/", default));
        using var input = new MemoryStream([0xA1, 0x15]);
        await Assert.ThrowsAsync<SyncConflictException>(() => sender.PutAsync(DeviceKey, input, "application/octet-stream", default));
        await Assert.IsAssignableFrom<ISyncSnapshotReferencesStore>(sender)
            .SetSnapshotReferencesAsync(DeviceKey, [], [], true, default);
        await sender.PutAsync(DeviceKey, input, "application/octet-stream", default);
        Assert.True(input.CanRead);
        var listed = await receiver.ListObjectsAsync("regions/international/libzora/devices/", default);
        var listedItem = Assert.Single(listed);
        Assert.Equal(DeviceKey, listedItem.Key);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_734_400_000L), listedItem.LastModified);
        Assert.True(await receiver.ExistsAsync(DeviceKey, default));
        using (var result = await receiver.OpenReadAsync(DeviceKey, default, rangeStart: 1))
        {
            Assert.False(result.IsPartialResponse);
            Assert.Equal(0xA1, result.ResponseStream.ReadByte());
            Assert.Equal(0x15, result.ResponseStream.ReadByte());
        }
        const string blob = "regions/international/libzora/objects/test/opaque";
        input.Position = 0;
        await sender.PutAsync(blob, input, "application/octet-stream", default);
        Assert.Equal([blob], await receiver.ListKeysAsync("regions/international/libzora/objects/", default));
        await receiver.DeleteAsync(blob, default);
        Assert.False(await sender.ExistsAsync(blob, default));

        var batchStore = Assert.IsAssignableFrom<ISyncBatchDeleteStore>(receiver);
        var manyKeys = Enumerable.Range(0, 40)
            .Select(i => $"regions/international/libzora/objects/enc/item-{i:D2}")
            .ToArray();
        foreach (var k in manyKeys)
        {
            input.Position = 0;
            await sender.PutAsync(k, input, "application/octet-stream", default);
        }
        await batchStore.DeleteBatchAsync(manyKeys, default);
        Assert.Equal(2, batchCalls);
        Assert.Empty(await receiver.ListKeysAsync("regions/international/libzora/objects/", default));
    }

    [Theory]
    [InlineData(6, null)]
    [InlineData(0, "{}")]
    [InlineData(0, "[\"regions/china/libzora/devices/ea30d902e6d94165a7c19bbfe6ea1f54/snapshot.bin\"]")]
    [InlineData(0, "[{\"k\":\"regions/international/libzora/devices/ea30d902e6d94165a7c19bbfe6ea1f54/snapshot.bin\"}]")]
    public async Task ListingFailureCannotAppearAsAnEmptySyncDirectory(int status, string? value)
    {
        var factory = new AppleCloudKitSyncProviderFactory((_, action, _, _, _, _, _) =>
            action == 0 ? (0, new string('a', 64)) : action == 7 ? (0, null) : (status, value));
        using var store = factory.Create(await factory.BindOnEnableAsync(Profile, default));
        await Assert.ThrowsAsync<SyncListingUnavailableException>(() =>
            store.ListKeysAsync("regions/international/libzora/devices/", default));
    }

    [Fact]
    public async Task PlainBlobIsRejectedBeforeSendingAnything()
    {
        var writes = 0;
        var factory = new AppleCloudKitSyncProviderFactory((_, action, _, _, _, _, _) =>
        {
            if (action is not (0 or 6 or 7)) writes++;
            return (0, new string('a', 64));
        });
        using var store = factory.Create(await factory.BindOnEnableAsync(Profile, default));
        using var data = new MemoryStream([1, 2]);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.PutAsync(
            "regions/international/libzora/objects/plain/test", data, "application/octet-stream", default));
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task RevisionPinnedListingAndConditionalDeleteDetectConcurrentChanges()
    {
        var apple = new string('a', 64);
        long rev = 0;
        var records = new Dictionary<string, (string Key, byte[] Data, long Modified)>();
        var condCalls = 0;
        var factory = new AppleCloudKitSyncProviderFactory((zone, action, record, key, path, account, _) =>
        {
            if (action == 0) return (0, apple);
            switch (action)
            {
                case 7: return (0, null);
                case 9:
                {
                    if (records.Count == 0) return (8, null);
                    var items = records.Values
                        .Where(item => item.Key.StartsWith(key!, StringComparison.Ordinal))
                        .OrderBy(item => item.Key, StringComparer.Ordinal)
                        .Select(item => new { k = item.Key, m = item.Modified })
                        .ToArray();
                    return (0, JsonSerializer.Serialize(new { rev, items }));
                }
                case 10:
                {
                    condCalls++;
                    using var doc = JsonDocument.Parse(key!);
                    var expectedRev = doc.RootElement.GetProperty("rev").GetInt64();
                    if (expectedRev != rev) return (9, null);
                    foreach (var entry in doc.RootElement.GetProperty("keys").EnumerateArray())
                        records.Remove("obj-" + AppleCloudKitSyncProviderFactory.Hash(zone + "\n" + entry.GetString()!));
                    rev++;
                    return (0, rev.ToString());
                }
                case 4:
                    records[record!] = (key!, File.ReadAllBytes(path!), 1_734_400_000L);
                    rev++;
                    return (0, null);
                default: throw new InvalidOperationException();
            }
        });
        using var store = factory.Create(await factory.BindOnEnableAsync(Profile, default));
        var revStore = Assert.IsAssignableFrom<ISyncRevisionedCleanupStore>(store);
        var keys = Enumerable.Range(0, 40)
            .Select(i => $"regions/international/libzora/objects/enc/rev-{i:D2}")
            .ToArray();
        using var input = new MemoryStream([1, 2, 3]);
        foreach (var k in keys)
        {
            input.Position = 0;
            await store.PutAsync(k, input, "application/octet-stream", default);
        }
        var listing = await revStore.ListObjectsWithRevisionAsync("regions/international/libzora/", default);
        Assert.Equal("40", listing.Revision);
        Assert.Equal(40, listing.Objects.Count);

        // Stale revision fails immediately with SyncConflictException and leaves all 40 objects intact.
        await Assert.ThrowsAsync<SyncConflictException>(() =>
            revStore.DeleteBatchIfRevisionAsync([keys[0]], "39", default));
        Assert.Equal(40, (await revStore.ListObjectsWithRevisionAsync("regions/international/libzora/", default)).Objects.Count);

        // Matching revision deletes >32 keys across chained sequential revisions (40 -> 41 -> 42).
        var finalRev = await revStore.DeleteBatchIfRevisionAsync(keys, listing.Revision, default);
        Assert.Equal("42", finalRev);
        Assert.Equal(3, condCalls); // 1 conflicted attempt + 2 batched chunks
        Assert.Empty((await revStore.ListObjectsWithRevisionAsync("regions/international/libzora/", default)).Objects);
    }
}

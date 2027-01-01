using Libzora.Core;
using Libzora.iOSHead;
using Xunit;

namespace Libzora.Mobile.Tests;

public sealed class IOSShelfPullSyncTests
{
    [Theory]
    [InlineData(SyncProvider.ICloud)]
    [InlineData(SyncProvider.S3)]
    [InlineData(SyncProvider.WebDav)]
    [InlineData(SyncProvider.OfficialCloud)]
    public void ExplicitPullRequiresConfiguredEnabledProfileOwnedByTheCurrentAccount(SyncProvider provider)
    {
        var user = new AccountUser(Guid.NewGuid(), "fixture");
        var account = new AccountStatus("https://account.example.invalid", user, null, AccountRegion.International);
        var saved = new S3SyncSettings
        {
            Provider = provider,
            Enabled = true,
            AutomaticSyncEnabled = false,
            AccountRegion = account.Region,
            AccountServerUrl = account.ServerUrl,
            AccountUserId = user.Id,
            EncryptionKey = "fixture-sync-key",
            Bucket = "fixture-bucket",
            AccessKey = "fixture-access",
            SecretKey = "fixture-secret",
            WebDavEndpoint = "https://dav.example.invalid/storage"
        };

        Assert.True(IOSNativeRequestPolicy.MayPullSavedSync(saved, account));
        Assert.False(IOSNativeRequestPolicy.MayPullSavedSync(saved with { Enabled = false }, account));
        Assert.False(IOSNativeRequestPolicy.MayPullSavedSync(saved with { EncryptionKey = "" }, account));
        Assert.False(IOSNativeRequestPolicy.MayPullSavedSync(saved with { Provider = SyncProvider.AccountServer }, account));
        Assert.False(IOSNativeRequestPolicy.MayPullSavedSync(saved with { AccountUserId = Guid.Empty }, account));
        Assert.False(IOSNativeRequestPolicy.MayPullSavedSync(saved, account with { User = null }));
        Assert.False(IOSNativeRequestPolicy.MayPullSavedSync(saved, account with { User = user with { Id = Guid.NewGuid() } }));
        Assert.False(IOSNativeRequestPolicy.MayPullSavedSync(saved, account with { RequiresDataRestart = true }));
        Assert.False(IOSNativeRequestPolicy.MayPullSavedSync(saved, account with { Region = AccountRegion.China }));
        Assert.False(IOSNativeRequestPolicy.MayPullSavedSync(saved, account with { ServerUrl = "https://other.example.invalid" }));
    }

    [Fact]
    public void PullDoesNotResumeAutomaticServices()
    {
        Assert.False(IOSNativeRequestPolicy.ResumesAutomaticServices("library.sync",
            new Dictionary<string, object?> { ["resumesAutomaticServices"] = true }));
    }
}

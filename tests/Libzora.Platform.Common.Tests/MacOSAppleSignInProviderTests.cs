using Libzora.Core;
using Libzora.Platform.MacOS;
using Xunit;

namespace Libzora.Platform.Common.Tests;

public sealed class MacOSAppleSignInProviderTests
{
    private const string ServerNonce = "server-issued-challenge-nonce-01";

    [Fact]
    public async Task SuccessfulCallbackHashesServerNonceAndReturnsUserIdentifier()
    {
        var native = new FakeAuthorization
        {
            Result = new(MacOSAppleAuthorizationStatus.Success, "fictional.token", "fictional.code",
                "reader@example.invalid", "Reader", "000123.fictional.user")
        };
        var provider = new MacOSAppleSignInProvider(native);
        var credential = await provider.SignInAsync(ServerNonce);
        Assert.True(provider.IsSupported);
        Assert.NotNull(credential);
        Assert.Equal("000123.fictional.user", credential.UserIdentifier);
        Assert.Equal("fictional.token", credential.IdentityToken);
        Assert.Equal("fictional.code", credential.AuthorizationCode);
        Assert.Equal("reader@example.invalid", credential.Email);
        Assert.Equal("Reader", credential.DisplayName);
        Assert.Equal(ServerNonce, credential.Nonce);
        Assert.Equal(MacOSAppleSignInProvider.HashNonce(ServerNonce), native.HashedNonce);
        Assert.Equal(64, native.HashedNonce!.Length);
        Assert.All(native.HashedNonce, character => Assert.True(char.IsAsciiHexDigitLower(character)));
    }

    [Fact]
    public async Task EmptyServerNonceIsRejectedWithoutStartingAuthorization()
    {
        var native = new FakeAuthorization();
        var provider = new MacOSAppleSignInProvider(native);
        await Assert.ThrowsAsync<ArgumentException>(() => provider.SignInAsync(""));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.SignInAsync("   "));
        Assert.Equal(0, native.Calls);
    }

    [Fact]
    public void HashMatchesIOSLowercaseSHA256Rule() =>
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", MacOSAppleSignInProvider.HashNonce("abc"));

    [Fact]
    public async Task UserCancellationReturnsNullWithoutInventingCredential()
    {
        var provider = new MacOSAppleSignInProvider(new FakeAuthorization { Result = new(MacOSAppleAuthorizationStatus.Canceled) });
        Assert.Null(await provider.SignInAsync(ServerNonce));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(0)]
    public async Task FailedUnavailableAndEmptyTokenCallbacksAreRejected(int status)
    {
        var provider = new MacOSAppleSignInProvider(new FakeAuthorization { Result = new((MacOSAppleAuthorizationStatus)status) });
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.SignInAsync(ServerNonce));
    }

    [Fact]
    public async Task UnsupportedProviderNeverStartsAuthorization()
    {
        var native = new FakeAuthorization { IsSupported = false };
        var provider = new MacOSAppleSignInProvider(native);
        Assert.False(provider.IsSupported);
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.SignInAsync(ServerNonce));
        Assert.Equal(AppleCredentialState.Unavailable, await provider.GetCredentialStateAsync("000123.fictional.user"));
        Assert.Equal(0, native.Calls);
    }

    [Fact]
    public async Task PreCanceledTokenNeverStartsAuthorization()
    {
        var native = new FakeAuthorization();
        var provider = new MacOSAppleSignInProvider(native);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.SignInAsync(ServerNonce, new CancellationToken(true)));
        Assert.Equal(0, native.Calls);
    }

    [Fact]
    public async Task CancellationAndFailureReleaseGateForNextAttempt()
    {
        var native = new FakeAuthorization();
        var provider = new MacOSAppleSignInProvider(native);
        native.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var pending = provider.SignInAsync(ServerNonce, cancellation.Token);
        cancellation.Cancel();
        native.Pending.SetResult(new(MacOSAppleAuthorizationStatus.Success, "discarded.token"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        native.Pending = null;
        native.Result = new(MacOSAppleAuthorizationStatus.Failed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.SignInAsync(ServerNonce));
        native.Result = new(MacOSAppleAuthorizationStatus.Success, "fictional.token");
        Assert.NotNull(await provider.SignInAsync(ServerNonce));
    }

    [Fact]
    public async Task ConcurrentRequestsAreSerialized()
    {
        var native = new FakeAuthorization { Pending = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var provider = new MacOSAppleSignInProvider(native);
        var first = provider.SignInAsync(ServerNonce);
        var second = provider.SignInAsync(ServerNonce);
        Assert.Equal(1, native.Calls);
        native.Pending.SetResult(new(MacOSAppleAuthorizationStatus.Canceled));
        await Task.WhenAll(first, second);
        Assert.Equal(2, native.Calls);
    }

    [Fact]
    public async Task CredentialStateAndRevocationEventForwardNativeResults()
    {
        var native = new FakeAuthorization { CredentialState = AppleCredentialState.Revoked };
        var provider = new MacOSAppleSignInProvider(native);
        var revoked = 0;
        provider.CredentialRevoked += (_, _) => revoked++;
        Assert.Equal(AppleCredentialState.Revoked, await provider.GetCredentialStateAsync("000123.fictional.user"));
        native.RaiseRevoked();
        Assert.Equal(1, revoked);
    }

    private sealed class FakeAuthorization : IMacOSAppleAuthorization
    {
        public bool IsSupported { get; init; } = true;
        public string? HashedNonce { get; private set; }
        public int Calls { get; private set; }
        public MacOSAppleAuthorizationResult Result { get; set; } = new(MacOSAppleAuthorizationStatus.Canceled);
        public AppleCredentialState CredentialState { get; set; } = AppleCredentialState.Authorized;
        public TaskCompletionSource<MacOSAppleAuthorizationResult>? Pending { get; set; }
        public event EventHandler? CredentialRevoked;
        public void RaiseRevoked() => CredentialRevoked?.Invoke(this, EventArgs.Empty);
        public Task<MacOSAppleAuthorizationResult> AuthorizeAsync(string hashedNonce, CancellationToken token)
        {
            Calls++;
            HashedNonce = hashedNonce;
            return Pending?.Task ?? Task.FromResult(Result);
        }
        public Task<AppleCredentialState> GetCredentialStateAsync(string userIdentifier, CancellationToken token) =>
            Task.FromResult(CredentialState);
    }
}

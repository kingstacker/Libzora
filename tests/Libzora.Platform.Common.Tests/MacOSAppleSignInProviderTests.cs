using Libzora.Platform.MacOS;
using Xunit;

namespace Libzora.Platform.Common.Tests;

public sealed class MacOSAppleSignInProviderTests
{
    [Fact]
    public async Task SuccessfulCallbackReturnsRawNonceAndUnchangedNativeCredential()
    {
        var native = new FakeAuthorization { Result = new(MacOSAppleAuthorizationStatus.Success, "fictional.token", "fictional.code", "reader@example.invalid", "Reader") };
        var provider = new MacOSAppleSignInProvider(native);
        var credential = await provider.SignInAsync();
        Assert.True(provider.IsSupported);
        Assert.NotNull(credential);
        Assert.Equal("fictional.token", credential.IdentityToken);
        Assert.Equal("fictional.code", credential.AuthorizationCode);
        Assert.Equal("reader@example.invalid", credential.Email);
        Assert.Equal("Reader", credential.DisplayName);
        Assert.Equal(32, credential.Nonce!.Length);
        Assert.Equal(MacOSAppleSignInProvider.HashNonce(credential.Nonce), native.HashedNonce);
        Assert.Equal(64, native.HashedNonce!.Length);
        Assert.All(native.HashedNonce, character => Assert.True(char.IsAsciiHexDigitLower(character)));
        var second = await provider.SignInAsync();
        Assert.NotEqual(credential.Nonce, second!.Nonce);
    }

    [Fact]
    public void HashMatchesIOSLowercaseSHA256Rule() =>
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", MacOSAppleSignInProvider.HashNonce("abc"));

    [Fact]
    public async Task UserCancellationReturnsNullWithoutInventingCredential()
    {
        var provider = new MacOSAppleSignInProvider(new FakeAuthorization { Result = new(MacOSAppleAuthorizationStatus.Canceled) });
        Assert.Null(await provider.SignInAsync());
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(0)]
    public async Task FailedUnavailableAndEmptyTokenCallbacksAreRejected(int status)
    {
        var provider = new MacOSAppleSignInProvider(new FakeAuthorization { Result = new((MacOSAppleAuthorizationStatus)status) });
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.SignInAsync());
    }

    [Fact]
    public async Task UnsupportedProviderNeverStartsAuthorization()
    {
        var native = new FakeAuthorization { IsSupported = false };
        var provider = new MacOSAppleSignInProvider(native);
        Assert.False(provider.IsSupported);
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.SignInAsync());
        Assert.Equal(0, native.Calls);
    }

    [Fact]
    public async Task PreCanceledTokenNeverStartsAuthorization()
    {
        var native = new FakeAuthorization();
        var provider = new MacOSAppleSignInProvider(native);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.SignInAsync(new CancellationToken(true)));
        Assert.Equal(0, native.Calls);
    }

    [Fact]
    public async Task CancellationAndFailureReleaseGateForNextAttempt()
    {
        var native = new FakeAuthorization();
        var provider = new MacOSAppleSignInProvider(native);
        native.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var pending = provider.SignInAsync(cancellation.Token);
        cancellation.Cancel();
        native.Pending.SetResult(new(MacOSAppleAuthorizationStatus.Success, "discarded.token"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        native.Pending = null;
        native.Result = new(MacOSAppleAuthorizationStatus.Failed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.SignInAsync());
        native.Result = new(MacOSAppleAuthorizationStatus.Success, "fictional.token");
        Assert.NotNull(await provider.SignInAsync());
    }

    [Fact]
    public async Task ConcurrentRequestsAreSerialized()
    {
        var native = new FakeAuthorization { Pending = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var provider = new MacOSAppleSignInProvider(native);
        var first = provider.SignInAsync();
        var second = provider.SignInAsync();
        Assert.Equal(1, native.Calls);
        native.Pending.SetResult(new(MacOSAppleAuthorizationStatus.Canceled));
        await Task.WhenAll(first, second);
        Assert.Equal(2, native.Calls);
    }

    private sealed class FakeAuthorization : IMacOSAppleAuthorization
    {
        public bool IsSupported { get; init; } = true;
        public string? HashedNonce { get; private set; }
        public int Calls { get; private set; }
        public MacOSAppleAuthorizationResult Result { get; set; } = new(MacOSAppleAuthorizationStatus.Canceled);
        public TaskCompletionSource<MacOSAppleAuthorizationResult>? Pending { get; set; }
        public Task<MacOSAppleAuthorizationResult> AuthorizeAsync(string hashedNonce, CancellationToken token)
        {
            Calls++;
            HashedNonce = hashedNonce;
            return Pending?.Task ?? Task.FromResult(Result);
        }
    }
}

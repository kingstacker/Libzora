using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Libzora.Core;

namespace Libzora.Platform.MacOS;

/// <summary>Apple's native authorization sheet; account creation remains server-owned.</summary>
public sealed class MacOSAppleSignInProvider : IAppleSignInProvider, IAppleCredentialRevocationProvider
{
    private readonly IMacOSAppleAuthorization _authorization;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public MacOSAppleSignInProvider() : this(new MacOSAppleAuthorization()) { }
    internal MacOSAppleSignInProvider(IMacOSAppleAuthorization authorization)
    {
        _authorization = authorization;
        _authorization.CredentialRevoked += (_, _) => CredentialRevoked?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? CredentialRevoked;

    public bool IsSupported
    {
        get
        {
            try { return _authorization.IsSupported; }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            { return false; }
        }
    }

    public async Task<AppleSignInCredential?> SignInAsync(string nonce, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(nonce))
            throw new ArgumentException("Apple 验证请求已过期或无效，请重试。", nameof(nonce));
        if (!IsSupported)
            throw new InvalidOperationException(UiText.Get("Apple 登录失败，请重试。"));
        var rawNonce = nonce.Trim();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await _authorization.AuthorizeAsync(HashNonce(rawNonce), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Status == MacOSAppleAuthorizationStatus.Canceled) return null;
            if (result.Status != MacOSAppleAuthorizationStatus.Success)
                throw new InvalidOperationException(UiText.Get("Apple 登录失败，请重试。"));
            if (string.IsNullOrWhiteSpace(result.IdentityToken))
                throw new InvalidOperationException(UiText.Get("未能获取 Apple 登录凭证，请重试。"));
            return new AppleSignInCredential
            {
                UserIdentifier = result.UserIdentifier,
                IdentityToken = result.IdentityToken,
                AuthorizationCode = result.AuthorizationCode,
                Nonce = rawNonce,
                Email = result.Email,
                DisplayName = result.DisplayName
            };
        }
        finally { _gate.Release(); }
    }

    public Task<AppleCredentialState> GetCredentialStateAsync(string userIdentifier, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsSupported || string.IsNullOrWhiteSpace(userIdentifier))
            return Task.FromResult(AppleCredentialState.Unavailable);
        try { return _authorization.GetCredentialStateAsync(userIdentifier.Trim(), cancellationToken); }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { return Task.FromResult(AppleCredentialState.Unavailable); }
    }

    internal static string HashNonce(string nonce) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(nonce)));
}

internal enum MacOSAppleAuthorizationStatus { Success, Canceled, Failed, Unavailable }
internal sealed record MacOSAppleAuthorizationResult(MacOSAppleAuthorizationStatus Status,
    string? IdentityToken = null, string? AuthorizationCode = null, string? Email = null, string? DisplayName = null,
    string? UserIdentifier = null);

internal interface IMacOSAppleAuthorization
{
    bool IsSupported { get; }
    event EventHandler? CredentialRevoked;
    Task<MacOSAppleAuthorizationResult> AuthorizeAsync(string hashedNonce, CancellationToken token);
    Task<AppleCredentialState> GetCredentialStateAsync(string userIdentifier, CancellationToken token);
}

internal sealed class MacOSAppleAuthorization : IMacOSAppleAuthorization
{
    private static long _nextRequest;
    private static readonly Native.RevokedCallback Revocation = OnNativeRevoked;
    private static WeakReference<MacOSAppleAuthorization>? _listener;

    public event EventHandler? CredentialRevoked;

    public MacOSAppleAuthorization()
    {
        if (OperatingSystem.IsMacOSVersionAtLeast(10, 15))
        {
            _listener = new(this);
            try { Native.ObserveRevocation(Revocation); }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }
        }
    }

    private static void OnNativeRevoked()
    {
        try { if (_listener?.TryGetTarget(out var listener) == true) listener.CredentialRevoked?.Invoke(listener, EventArgs.Empty); }
        catch { }
    }

    public bool IsSupported => OperatingSystem.IsMacOSVersionAtLeast(10, 15) && Native.IsSupported() == 1;

    public async Task<MacOSAppleAuthorizationResult> AuthorizeAsync(string hashedNonce, CancellationToken token)
    {
        var id = Interlocked.Increment(ref _nextRequest);
        var completion = new TaskCompletionSource<MacOSAppleAuthorizationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Native calls back exactly once, and never retains the UTF-8 pointers past this call.
        Native.Callback callback = (request, status, user, identity, code, email, name) =>
        {
            try
            {
                if (request != id) return;
                completion.TrySetResult(new((MacOSAppleAuthorizationStatus)status,
                    Marshal.PtrToStringUTF8(identity), Marshal.PtrToStringUTF8(code),
                    Marshal.PtrToStringUTF8(email), Marshal.PtrToStringUTF8(name),
                    Marshal.PtrToStringUTF8(user)));
            }
            catch
            {
                // No managed exception may escape into AuthenticationServices.
                completion.TrySetResult(new(MacOSAppleAuthorizationStatus.Failed));
            }
        };
        Native.Start(id, hashedNonce, callback);
        using var cancellation = token.Register(() => Native.Cancel(id));
        try
        {
            // Wait for native cleanup even on cancellation, keeping the delegate rooted.
            var result = await completion.Task.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result;
        }
        finally { GC.KeepAlive(callback); }
    }

    public async Task<AppleCredentialState> GetCredentialStateAsync(string userIdentifier, CancellationToken token)
    {
        var id = Interlocked.Increment(ref _nextRequest);
        var completion = new TaskCompletionSource<AppleCredentialState>(TaskCreationOptions.RunContinuationsAsynchronously);
        Native.StateCallback callback = (request, state) =>
        {
            try
            {
                if (request != id) return;
                var mapped = Enum.IsDefined(typeof(AppleCredentialState), state)
                    ? (AppleCredentialState)state : AppleCredentialState.Unavailable;
                completion.TrySetResult(mapped);
            }
            catch { completion.TrySetResult(AppleCredentialState.Unavailable); }
        };
        Native.GetCredentialState(id, userIdentifier, callback);
        try
        {
            var result = await completion.Task.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result;
        }
        finally { GC.KeepAlive(callback); }
    }

    private static class Native
    {
        private const string Library = "LibzoraAppleSignIn";
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void Callback(long request, int status, IntPtr user, IntPtr identity, IntPtr code, IntPtr email, IntPtr name);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void StateCallback(long request, int state);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void RevokedCallback();
        [DllImport(Library, EntryPoint = "libzora_apple_signin_supported", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int IsSupported();
        [DllImport(Library, EntryPoint = "libzora_apple_signin_start", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Start(long request, [MarshalAs(UnmanagedType.LPUTF8Str)] string nonce, Callback callback);
        [DllImport(Library, EntryPoint = "libzora_apple_signin_cancel", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Cancel(long request);
        [DllImport(Library, EntryPoint = "libzora_apple_credential_state", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void GetCredentialState(long request, [MarshalAs(UnmanagedType.LPUTF8Str)] string userId, StateCallback callback);
        [DllImport(Library, EntryPoint = "libzora_apple_observe_revocation", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void ObserveRevocation(RevokedCallback? callback);
    }
}

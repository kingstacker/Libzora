using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Libzora.Core;

namespace Libzora.Platform.MacOS;

/// <summary>Apple's native authorization sheet; account creation remains server-owned.</summary>
public sealed class MacOSAppleSignInProvider : IAppleSignInProvider
{
    private readonly IMacOSAppleAuthorization _authorization;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public MacOSAppleSignInProvider() : this(new MacOSAppleAuthorization()) { }
    internal MacOSAppleSignInProvider(IMacOSAppleAuthorization authorization) => _authorization = authorization;

    public bool IsSupported
    {
        get
        {
            try { return _authorization.IsSupported; }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            { return false; }
        }
    }

    public async Task<AppleSignInCredential?> SignInAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsSupported)
            throw new InvalidOperationException(UiText.Get("Apple 登录失败，请重试。"));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var nonce = GenerateNonce();
            var result = await _authorization.AuthorizeAsync(HashNonce(nonce), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Status == MacOSAppleAuthorizationStatus.Canceled) return null;
            if (result.Status != MacOSAppleAuthorizationStatus.Success)
                throw new InvalidOperationException(UiText.Get("Apple 登录失败，请重试。"));
            if (string.IsNullOrWhiteSpace(result.IdentityToken))
                throw new InvalidOperationException(UiText.Get("未能获取 Apple 登录凭证，请重试。"));
            return new AppleSignInCredential
            {
                IdentityToken = result.IdentityToken,
                AuthorizationCode = result.AuthorizationCode,
                Nonce = nonce,
                Email = result.Email,
                DisplayName = result.DisplayName
            };
        }
        finally { _gate.Release(); }
    }

    internal static string GenerateNonce()
    {
        // Same length/alphabet and SHA-256 wire rule as NativeAppleSignIn.swift.
        const string alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVXYZabcdefghijklmnopqrstuvwxyz-._";
        return string.Create(32, alphabet, (characters, charset) =>
        {
            for (var index = 0; index < characters.Length; index++)
                characters[index] = charset[RandomNumberGenerator.GetInt32(charset.Length)];
        });
    }

    internal static string HashNonce(string nonce) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(nonce)));
}

internal enum MacOSAppleAuthorizationStatus { Success, Canceled, Failed, Unavailable }
internal sealed record MacOSAppleAuthorizationResult(MacOSAppleAuthorizationStatus Status,
    string? IdentityToken = null, string? AuthorizationCode = null, string? Email = null, string? DisplayName = null);

internal interface IMacOSAppleAuthorization
{
    bool IsSupported { get; }
    Task<MacOSAppleAuthorizationResult> AuthorizeAsync(string hashedNonce, CancellationToken token);
}

internal sealed class MacOSAppleAuthorization : IMacOSAppleAuthorization
{
    private static long _nextRequest;
    public bool IsSupported => OperatingSystem.IsMacOSVersionAtLeast(10, 15) && Native.IsSupported() == 1;

    public async Task<MacOSAppleAuthorizationResult> AuthorizeAsync(string hashedNonce, CancellationToken token)
    {
        var id = Interlocked.Increment(ref _nextRequest);
        var completion = new TaskCompletionSource<MacOSAppleAuthorizationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Native calls back exactly once, and never retains the UTF-8 pointers past this call.
        Native.Callback callback = (request, status, identity, code, email, name) =>
        {
            try
            {
                if (request != id) return;
                completion.TrySetResult(new((MacOSAppleAuthorizationStatus)status,
                    Marshal.PtrToStringUTF8(identity), Marshal.PtrToStringUTF8(code),
                    Marshal.PtrToStringUTF8(email), Marshal.PtrToStringUTF8(name)));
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

    private static class Native
    {
        private const string Library = "LibzoraAppleSignIn";
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void Callback(long request, int status, IntPtr identity, IntPtr code, IntPtr email, IntPtr name);
        [DllImport(Library, EntryPoint = "libzora_apple_signin_supported", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int IsSupported();
        [DllImport(Library, EntryPoint = "libzora_apple_signin_start", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Start(long request, [MarshalAs(UnmanagedType.LPUTF8Str)] string nonce, Callback callback);
        [DllImport(Library, EntryPoint = "libzora_apple_signin_cancel", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Cancel(long request);
    }
}

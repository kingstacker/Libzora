using Libzora.Core;

namespace Libzora.Infrastructure;

/// <summary>Local system-provider prerequisites, independent of keys, enabled state or cloud contents.</summary>
public enum SyncProviderReadinessState { Ready, Checking, SignedOut, Unavailable, AccountChanged, Unsupported }

public sealed record SyncProviderReadiness(SyncProviderReadinessState State, string? Message = null)
{
    public bool CanSync => State == SyncProviderReadinessState.Ready;
    public bool CanSaveEnabled => State is SyncProviderReadinessState.Ready or SyncProviderReadinessState.AccountChanged;
    public string Title => State switch
    {
        SyncProviderReadinessState.Ready => UiText.Get("iCloud 已就绪"),
        SyncProviderReadinessState.Checking => UiText.Get("正在检查 iCloud…"),
        SyncProviderReadinessState.SignedOut => UiText.Get("未登录 iCloud"),
        SyncProviderReadinessState.AccountChanged => UiText.Get("iCloud 账户已更改"),
        SyncProviderReadinessState.Unsupported => UiText.Get("当前平台不支持此同步方式。"),
        _ => UiText.Get("iCloud 暂不可用")
    };
}

/// <summary>Optional local readiness probe. Must not transfer/list cloud objects or save connection settings.</summary>
public interface ISyncProviderReadiness
{
    Task<SyncProviderReadiness> CheckReadinessAsync(S3SyncSettings settings, CancellationToken cancellationToken);
}

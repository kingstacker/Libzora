using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile;
using Libzora.Mobile.Views;

namespace Libzora.iOSHead;

internal sealed record NativeMaterial(string Id, Guid BookId, string BookTitle, string Kind, string Quote,
    string Note, string LocationText, DateTimeOffset UpdatedAt, ReaderProgressRow Location,
    string? HighlightColor = null, string? UnderlineStyle = null, string? BookCoverPath = null)
{
    /// <summary>Location written to exports. The list shows the shorter <see cref="LocationText"/>.</summary>
    [JsonIgnore] public string ExportLocation { get; init; } = LocationText;
}

internal sealed record NativeBookReflection(
    Guid BookId,
    string Content,
    string PreviewMarkdown,
    string PreviewText,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt,
    bool HasContent);

internal sealed record NativeReflectionCitation(
    Guid Id,
    Guid BookId,
    string BookTitle,
    string ChapterLabel,
    string SelectedText,
    string Note,
    DateTimeOffset UpdatedAt,
    string DisplayText);

internal sealed record NativeBookFile(Guid Id, string Name, string Format, string Size, bool Readable, bool Local);
internal sealed record NativeBookFilesSnapshot(NativeBookFile[] Files, Guid? PreferredFileId);

internal sealed record ReaderFontOption(
    string Key,
    string Name,
    string Detail,
    string Kind,
    bool Installed,
    long Bytes,
    string? License,
    string PreviewName,
    string? Path);

internal sealed record ReaderFontList(string Current, ReaderFontOption[] Fonts, bool CatalogDownloads);

internal sealed record ReaderFontInstall(string Key, string Path, string PreviewName);

internal sealed record NativeAiSource(
    string Id,
    string Label,
    string Content,
    bool IsPdf,
    int ChapterIndex,
    int Offset,
    int PdfPage);

internal sealed record NativeAiResult(
    string Text,
    string Reasoning,
    string Status,
    NativeAiSource[] Sources);

internal sealed record NativeAiInfo(
    bool Configured,
    string Provider,
    string Model);

internal sealed record NativeStorageCategory(
    string Key,
    long Bytes,
    string SizeText,
    int FileCount);

internal sealed record NativeStorageBreakdown(
    long TotalBytes,
    string TotalText,
    long ClearableCacheBytes,
    string ClearableCacheText,
    NativeStorageCategory[] Categories);

/// <summary>
/// The native bridge uses an explicit metadata registry. Device AOT builds do
/// not need reflection to discover anonymous response types or settings fields.
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(Dictionary<string, object?>[]))]
[JsonSerializable(typeof(Dictionary<string, long>))] // Official cloud capacity facts in boxed native bridge responses
[JsonSerializable(typeof(object[]))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(Guid[]))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(CloudHistorySummary))]
[JsonSerializable(typeof(MobilePreferences))]
[JsonSerializable(typeof(LegalDocumentContent))]
[JsonSerializable(typeof(ReaderFontList))]
[JsonSerializable(typeof(ReaderFontInstall))]
[JsonSerializable(typeof(ReaderProgressRow))]
[JsonSerializable(typeof(NativeReaderState))]
[JsonSerializable(typeof(NativeReaderDialog))]
[JsonSerializable(typeof(NativePageTab[]))]
[JsonSerializable(typeof(NativeReaderMedia))]
[JsonSerializable(typeof(NativeReaderFootnote))]
[JsonSerializable(typeof(NativeReaderTocItem[]))]
[JsonSerializable(typeof(NativePageNote[]))]
[JsonSerializable(typeof(NativeSpeechCacheChapter[]))]
[JsonSerializable(typeof(NativeReaderSearchItem[]))]
[JsonSerializable(typeof(NativeReaderSearchBatch))]
[JsonSerializable(typeof(NativeMaterial[]))]
[JsonSerializable(typeof(NativeBookReflection))]
[JsonSerializable(typeof(NativeBookFilesSnapshot))]
[JsonSerializable(typeof(NativeReflectionCitation))]
[JsonSerializable(typeof(NativeReflectionCitation[]))]
[JsonSerializable(typeof(BookCollection))]
[JsonSerializable(typeof(LibraryFilterOptions))]
[JsonSerializable(typeof(ReadingDashboard))]
[JsonSerializable(typeof(ReadingPeriodBucket[]))]
[JsonSerializable(typeof(ReadingMedal[]))]
[JsonSerializable(typeof(AccountStatus))]
[JsonSerializable(typeof(AccountRegistrationPending))]
[JsonSerializable(typeof(AppleChallengeResponse))]
[JsonSerializable(typeof(AccountRemovalText))]
[JsonSerializable(typeof(AccountCaptchaRequest))]
[JsonSerializable(typeof(DeviceFeatureStatus))]
[JsonSerializable(typeof(AccountDevice[]))]
[JsonSerializable(typeof(StoreKitConfiguration))]
[JsonSerializable(typeof(CloudStoreKitConfiguration))]
[JsonSerializable(typeof(AccountMembership))]
[JsonSerializable(typeof(S3SyncSettings))]
[JsonSerializable(typeof(SyncProviderReadiness))]
[JsonSerializable(typeof(AiConnectionSettings))]
[JsonSerializable(typeof(List<AiConversationTurn>))]
[JsonSerializable(typeof(NativeAiSource))]
[JsonSerializable(typeof(NativeAiSource[]))]
[JsonSerializable(typeof(NativeAiResult))]
[JsonSerializable(typeof(NativeAiInfo))]
[JsonSerializable(typeof(NativeStorageCategory))]
[JsonSerializable(typeof(NativeStorageCategory[]))]
[JsonSerializable(typeof(NativeStorageBreakdown))]
[JsonSerializable(typeof(KindleEmailSettings))]
[JsonSerializable(typeof(TtsSettings))]
[JsonSerializable(typeof(TtsVoiceInfo[]))]
[JsonSerializable(typeof(FishAudioModelInfo[]))]
[JsonSerializable(typeof(DictionaryDefinition[]))]
[JsonSerializable(typeof(DictionaryEntry[]))]
[JsonSerializable(typeof(DictionaryHtmlPalette))]
[JsonSerializable(typeof(WikipediaArticle))]
[JsonSerializable(typeof(WikipediaArticle[]))]
[JsonSerializable(typeof(TxtImportRules))]
[JsonSerializable(typeof(TxtChapterPreviewItem[]))]
internal partial class IOSNativeJsonContext : JsonSerializerContext;

// Each feature's v2 disclosure covers both entry and its explicitly requested
// actions. No text, credentials or service addresses belong in these grants.
internal static class IOSReaderPrivacy
{
    internal const string AssistantKey = "libzora.privacy.assistant.v2";
    internal const string SpeechKey = "libzora.privacy.speech.v2";

    internal static async Task<bool> AuthorizeAsync(string key, Func<string, bool> read,
        Action<string> grant, Func<Task<bool>> ask, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (read(key)) return true;
        if (!await ask()) return false;
        token.ThrowIfCancellationRequested();
        grant(key);
        return true;
    }

    // Retrieval can outlive the settings sheet. Recheck immediately before
    // sending, without presenting a second dialog or reviving a revoked grant.
    internal static async IAsyncEnumerable<AiStreamChunk> StreamAssistantAsync(
        Func<string, bool> read, AiChatClient client, AiConnectionSettings settings,
        string instructions, string question, IReadOnlyList<AiConversationTurn> history, string reasoningDepth,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!read(AssistantKey))
            throw new InvalidOperationException(UiText.Get("已取消 AI 授权，未发送任何内容。"));
        await foreach (var chunk in client.StreamAsync(settings, instructions, question, history,
            reasoningDepth, cancellationToken: token))
            yield return chunk;
    }
}

// Request categories that can reach a remote provider. Opening a reader or
// exporting a file can fetch a missing book; listing local books never does.
internal static class IOSNativeRequestPolicy
{
    internal static string InternationalAccountEndpoint =>
#if DEBUG && LIBZORA_OFFICIAL_CLOUD_SANDBOX
        OfficialCloudQaProviderFactory.SandboxEndpoint;
#else
        AccountServerEndpoints.IsFullBetaBuild || AccountServerEndpoints.IsAppleStoreKitSandboxBuild
            ? AccountServerEndpoints.AppleStoreKitSandboxServerUrl
            : AccountServerEndpoints.Resolve(AccountRegion.International, environmentOverride: null);
#endif

    internal static bool MayCheckOfficialCloud(AccountStatus account, AccountRegion dataRegion, DateTimeOffset now) =>
        dataRegion == AccountRegion.International && account.Region == dataRegion && !account.RequiresDataRestart
        && account.IsLoggedIn && account.User is { Id: var id } && id != Guid.Empty && account.ExpiresAt > now
        && AccountAvailability.IsAccountAvailable(dataRegion)
        && string.Equals(account.ServerUrl, InternationalAccountEndpoint, StringComparison.Ordinal);

    // A hidden or newly advertised provider is not an authorization boundary.
    // Only the native managed switch and Run may start official operations.
    internal static bool IsOfficialCloudCommand(string command, string? providerId) =>
        command is ("settings.sync.save" or "settings.sync.run") && providerId == OfficialCloudProviderFactory.ProviderId;

    internal static S3SyncSettings OfficialCloudDraft(S3SyncSettings current, S3SyncSettings draft) =>
        current with
        {
            Provider = SyncProvider.OfficialCloud, CustomProviderId = "",
            Enabled = draft.Enabled, AutomaticSyncEnabled = draft.AutomaticSyncEnabled,
            DownloadBookFilesOnSync = draft.DownloadBookFilesOnSync, Prefix = "libzora"
        };

    // Only hydrate a personal editor when explicitly selected by its owner.
    // Neither the official form nor a different editor receives these values.
    internal static S3SyncSettings PersonalEditor(S3SyncSettings saved, string? id)
    {
        var common = new S3SyncSettings
        {
            Prefix = string.IsNullOrEmpty(saved.PersonalStoragePrefix) ? "libzora" : saved.PersonalStoragePrefix,
            SkipTlsVerify = saved.SkipTlsVerify,
            AutomaticSyncEnabled = saved.AutomaticSyncEnabled, DownloadBookFilesOnSync = saved.DownloadBookFilesOnSync
        };
        return id switch
        {
            "s3" => common with
            {
                Provider = SyncProvider.S3, Endpoint = saved.Endpoint, Bucket = saved.Bucket, Region = saved.Region,
                AccessKey = saved.AccessKey, SecretKey = saved.SecretKey, PathStyle = saved.PathStyle
            },
            "webdav" => common with
            {
                Provider = SyncProvider.WebDav, WebDavEndpoint = saved.WebDavEndpoint,
                WebDavUsername = saved.WebDavUsername, WebDavPassword = saved.WebDavPassword
            },
            _ => throw new InvalidOperationException(UiText.Get("当前平台不支持此同步方式。"))
        };
    }

    // A local backup key does not imply a previous storage choice.
    internal static bool MayPreviewICloud(S3SyncSettings profile) =>
        profile == new S3SyncSettings { EncryptionKey = profile.EncryptionKey, AccountRegion = profile.AccountRegion };

    internal static bool RequiresLibrarySyncConfirmation(string command, bool confirmed, S3SyncSettings draft) =>
        !confirmed && (command == "settings.sync.test" || command == "settings.sync.save" && draft.Enabled);

    internal static bool MayRunSavedSync(S3SyncSettings saved, string? selectedProviderId) =>
        saved.Enabled && !string.IsNullOrEmpty(selectedProviderId)
            && (selectedProviderId != OfficialCloudProviderFactory.ProviderId || saved.Provider == SyncProvider.OfficialCloud)
            && string.Equals(saved.EffectiveProviderId, selectedProviderId, StringComparison.Ordinal);

    // The retired first-run preference may suppress unattended work only.
    // Fresh installs use iOS policy directly. Never infer permission from a
    // legal/feature disclosure, a reachability probe or a network response.
    internal static bool AllowAutomaticServices(string? legacy) => legacy != "offline";

    // Only after a successful user login or explicit save of automatic sync.
    // A shelf refresh, AI request or one-off sync must not revive a prior opt-out.
    internal static bool ResumesAutomaticServices(string command, object? result) =>
        command switch
        {
            "settings.account.login" or "settings.account.apple.login" or "settings.account.register.confirm" =>
                result is AccountStatus { IsLoggedIn: true, RequiresDataRestart: false },
            "settings.sync.save" => result is IReadOnlyDictionary<string, object?> outcome
                && outcome.TryGetValue("resumesAutomaticServices", out var resume) && resume is true,
            _ => false
        };

    internal static bool MayPullSavedSync(S3SyncSettings saved, AccountStatus account) =>
        saved is { Enabled: true, IsConfigured: true }
        && !string.IsNullOrEmpty(saved.EffectiveProviderId)
        && !account.RequiresDataRestart
        && account.User is { Id: var id } && id != Guid.Empty && id == saved.AccountUserId
        && string.Equals(saved.AccountServerUrl, account.ServerUrl, StringComparison.Ordinal)
        && saved.AccountRegion == account.Region;

    internal static bool RequiresNetwork(string command, JsonElement args, bool onlineVoice) => command switch
    {
        // The narrow backup bridge reads only local flags and may disable
        // a connection. Both requests still require onboarding consent.
        "settings.sync.local" or "settings.sync.local.get" or "settings.sync.get" => false,
        "settings.account.avatar.get" => false,
        "reader.open" or "book.export" => false,
        "library.sync" or "backup.betaExport" or "backup.cloudExport" => true,
        "reader.speech" or "reader.selectionSpeech" or "reader.speechCacheStart" => onlineVoice,
        "settings.speech.preview" => args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty("provider", out var provider) && provider.GetString() == FishAudioTtsEngine.ProviderId,
        "reader.translate" or "reader.ai" or "reader.fontDownload" or "book.kindle" or
        "dictionary.wikipedia" or "dictionary.ai" or "settings.ai.test" or "settings.ai.models" => true,
        "settings.account.get" => args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty("validateSession", out var validate) && validate.ValueKind == JsonValueKind.True,
        _ => command.StartsWith("settings.account.", StringComparison.Ordinal)
            || command.StartsWith("settings.membership.", StringComparison.Ordinal)
            || command.StartsWith("settings.sync.", StringComparison.Ordinal)
    };

    internal static bool RequiresConsent(string command, JsonElement args) =>
        command is "settings.sync.local" or "settings.sync.local.get" or "settings.sync.get" or "reader.open" or
            "book.export" or "reader.speech" or "reader.selectionSpeech" or "reader.speechCacheStart" or "settings.speech.preview"
        || RequiresNetwork(command, args, onlineVoice: false);
}

internal static class IOSNativeJson
{
    internal static Dictionary<string, object?> Data(params (string Key, object? Value)[] fields) =>
        fields.ToDictionary(field => field.Key, field => field.Value);

    internal static Dictionary<string, object?> SpeechCacheJob(NativeSpeechCacheJobState job) =>
        Data(("jobId", job.JobId), ("running", job.Running), ("completed", job.Completed),
            ("total", job.Total), ("audioFraction", job.AudioFraction), ("error", job.Error), ("cancelled", job.Cancelled));

    internal static Dictionary<string, object?> SpeechCacheProgress(string configurationId, NativeSpeechCacheJobState job) =>
        Data(("configurationId", configurationId), ("running", job.Running), ("completed", job.Completed),
            ("total", job.Total), ("workingChapterId", job.WorkingChapterId), ("error", job.Error),
            ("audioFraction", job.AudioFraction), ("chapters", job.Chapters));

    internal static Dictionary<string, object?> MembershipSnapshot(DeviceFeatureStatus status, DateTimeOffset now)
    {
        var member = status.Membership;
        // This display hint is never accepted as authorization by the sync engine.
        long? syncUntil = SyncBuyoutSession.IncludesVerifiedSync(status, now)
            ? member.EntitlementExpiresAt?.ToUnixTimeMilliseconds() ?? 0L : null;
        return Data(("membership", member), ("devices", status.Devices), ("currentDeviceId", status.CurrentDeviceId),
            ("isCurrentDeviceActive", status.IsCurrentDeviceActive), ("canUseFeatures", status.CanUseFeatures),
            ("canUseAccountCloudSync", false), ("syncUntil", syncUntil));
    }

    internal static string Serialize(object value) =>
        JsonSerializer.Serialize(value, value.GetType(), IOSNativeJsonContext.Default);

    internal static T Read<T>(JsonElement value, T defaults, JsonTypeInfo<T> metadata) where T : class
    {
        if (value.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a native settings object.");
        // The generated constructor for init-only records supplies zero/null
        // for missing fields. Overlay the form onto the actual service defaults
        // before deserializing, including fields an older frontend doesn't send.
        var baseline = JsonSerializer.SerializeToElement(defaults, metadata);
        var supplied = value.EnumerateObject().Select(property => property.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            foreach (var property in baseline.EnumerateObject())
                if (!supplied.Contains(property.Name)) property.WriteTo(writer);
            foreach (var property in value.EnumerateObject()) property.WriteTo(writer);
            writer.WriteEndObject();
        }
        return JsonSerializer.Deserialize(output.ToArray(), metadata) ?? throw new JsonException("Invalid native settings object.");
    }
}

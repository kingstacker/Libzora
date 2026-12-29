#if LIBZORA_SWIFT_UI
using System.Text.Json;
using Libzora.ApplicationServices.Tts;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.Mobile;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.iOSHead;

internal sealed partial class IOSNativeFrontend
{
    private CancellationTokenSource? _speechPreviewCts;
    private static readonly SemaphoreSlim DictionaryGate = new(1, 1);
    private static readonly WikipediaLookupService WikipediaLookup = new();

    private static AccountChangeScope ExpectedAccountScope(JsonElement args) => new(
        Guid.Parse(Text(args, "expectedAccountId")), (AccountRegion)args.GetProperty("expectedRegion").GetInt32(),
        Text(args, "expectedServerUrl"), args.GetProperty("expectedSessionGeneration").GetInt64());

    private static object AccountLogoutResult(bool revoked) => Data(("success", revoked),
        ("message", revoked ? UiText.Get("已退出登录。") : UiText.Get("已在本机退出；服务器暂时不可用，远端会话将在到期后失效。")));

    private async Task<object> DispatchSettingsAsync(string command, JsonElement args, CancellationToken token)
    {
        if (command == "settings.speech.preview.stop")
        {
            CancelSpeechPreview();
            return Data();
        }
        if (command == "settings.speech.preview")
        {
            await PreviewSpeechAsync(args, token);
            return Data();
        }

        using var operation = BeginOperation();
#if DEBUG
        if (TryRegistrationPreview(command, args, out var preview)) return preview;
        if (NeedsPreviewSyncConfirmation(command, args))
        {
            if (!await ConfirmLibrarySyncAsync(token))
                throw new InvalidOperationException(UiText.Get("已取消，未启用同步。"));
            _previewLibraryConfirmed = true;
        }
        if (TryICloudReadinessPreview(command, args, out var iCloudPreview)) return iCloudPreview;
        if (await TryAccountSecurityPreviewAsync(command, args) is { } securityPreview) return securityPreview;
#endif
        var modules = _shell.Modules;
        if (command is "dictionary.wikipedia" or "dictionary.ai")
            return await DispatchDictionaryAsync(command, args, token);
        if (command.StartsWith("dictionary.", StringComparison.Ordinal))
        {
            await DictionaryGate.WaitAsync(token);
            try { return await DispatchDictionaryAsync(command, args, token); }
            finally { DictionaryGate.Release(); }
        }
        if (command.StartsWith("settings.sync.", StringComparison.Ordinal))
            return await DispatchSyncSettingsAsync(command, args, token, operation);
        switch (command)
        {
            case "settings.account.captcha":
                return await modules.Accounts.Service.GetCaptchaRequestAsync(Text(args, "serverUrl"), Text(args, "action"), token,
                    Guid.TryParse(OptionalText(args, "registrationId"), out var pendingId) ? pendingId : null);
            case "settings.account.companion-name.save":
            {
                var role = Text(args, "role");
                var name = args.GetProperty("name");
                if (name.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    throw new InvalidOperationException(UiText.Get("没有找到匹配项"));
                return await modules.Accounts.Service.UpdateCompanionNameAsync(role,
                    name.GetString(), ExpectedAccountScope(args), token);
            }
            case "settings.account.avatar.get":
            case "settings.account.avatar.save":
                return await DispatchAccountAvatarAsync(command, args, token);
            case "settings.account.get":
                return await modules.Accounts.Service.GetStatusAsync(Flag(args, "validateSession"), token);
            case "settings.account.select":
                return await modules.Accounts.Service.SelectRegionAsync((AccountRegion)args.GetProperty("region").GetInt32(), token);
            case "settings.account.login":
                return await modules.Accounts.Service.SignInAsync(Text(args, "serverUrl"), Text(args, "username"),
                    Text(args, "password"), cancellationToken: token, captcha: OptionalText(args, "turnstileToken"),
                    expectedRegion: (AccountRegion)args.GetProperty("region").GetInt32(), expectedSessionGeneration: args.GetProperty("expectedSessionGeneration").GetInt64());
            case "settings.account.register":
                return await modules.Accounts.Service.BeginRegistrationAsync(Text(args, "serverUrl"), Text(args, "username"),
                    Text(args, "password"), Text(args, "email"), Text(args, "confirmPassword"), token, OptionalText(args, "turnstileToken"),
                    expectedRegion: (AccountRegion)args.GetProperty("region").GetInt32(), expectedSessionGeneration: args.GetProperty("expectedSessionGeneration").GetInt64());
            case "settings.account.register.resume":
                return await modules.Accounts.Service.TryResumeRegistrationAsync(Text(args, "serverUrl"), Text(args, "email"), token,
                    (AccountRegion)args.GetProperty("region").GetInt32(), args.GetProperty("expectedSessionGeneration").GetInt64())
                    ?? throw new InvalidOperationException(UiText.Get("没有找到匹配项"));
            case "settings.account.register.confirm":
                return await modules.Accounts.Service.ConfirmRegistrationAsync(Guid.Parse(Text(args, "registrationId")), Text(args, "code"), token);
            case "settings.account.register.resend":
                return await modules.Accounts.Service.ResendRegistrationAsync(Guid.Parse(Text(args, "registrationId")), token, OptionalText(args, "turnstileToken"));
            case "settings.account.apple.challenge":
            {
                var action = Text(args, "action");
                return await modules.Accounts.Service.RequestAppleChallengeAsync(
                    action,
                    OptionalText(args, "serverUrl"),
                    token,
                    expectedRegion: action == "login" ? (AccountRegion)args.GetProperty("region").GetInt32() : null,
                    expectedSessionGeneration: args.GetProperty("expectedSessionGeneration").GetInt64(),
                    expectedScope: action == "login" ? null : ExpectedAccountScope(args));
            }
            case "settings.account.apple.login":
            {
                token.ThrowIfCancellationRequested();
                var updated = await modules.Accounts.Service.SignInWithAppleAsync(
                    Text(args, "serverUrl"),
                    new AppleSignInCredential
                    {
                        IdentityToken = Text(args, "identityToken"),
                        AuthorizationCode = OptionalText(args, "authorizationCode"),
                        Nonce = OptionalText(args, "nonce"),
                        Email = OptionalText(args, "email"),
                        DisplayName = OptionalText(args, "displayName")
                    },
                    CancellationToken.None,
                    expectedRegion: (AccountRegion)args.GetProperty("region").GetInt32(),
                    expectedSessionGeneration: args.GetProperty("expectedSessionGeneration").GetInt64());
                Publish(Data(("type", "appleCredential"), ("account", updated),
                    ("appleUserIdentifier", Text(args, "appleUserIdentifier"))));
                return updated;
            }
            case "settings.account.apple.bind":
            {
                token.ThrowIfCancellationRequested();
                var updated = await modules.Accounts.Service.BindAppleAsync(
                    new AppleSignInCredential
                    {
                        IdentityToken = Text(args, "identityToken"),
                        AuthorizationCode = OptionalText(args, "authorizationCode"),
                        Nonce = OptionalText(args, "nonce")
                    },
                    Text(args, "currentPassword", ""),
                    CancellationToken.None, ExpectedAccountScope(args));
                Publish(Data(("type", "appleCredential"), ("account", updated),
                    ("appleUserIdentifier", Text(args, "appleUserIdentifier"))));
                return updated;
            }
            case "settings.account.apple.unbind":
                return await modules.Accounts.Service.UnbindAppleAsync(
                    Text(args, "currentPassword", ""), token, ExpectedAccountScope(args));
            case "settings.account.apple.revoked":
                return await modules.Accounts.Service.InvalidateAppleCredentialAsync(
                    Guid.Parse(Text(args, "accountId")), (AccountRegion)args.GetProperty("region").GetInt32(), token,
                    ExpectedAccountScope(args));
            case "settings.account.logout":
                var revoked = await modules.Accounts.Service.SignOutAsync(token, expectedScope: ExpectedAccountScope(args));
                return AccountLogoutResult(revoked);
            case "settings.account.profile":
            {
                AppleSignInCredential? credential = null;
                var identityToken = OptionalText(args, "identityToken");
                if (!string.IsNullOrWhiteSpace(identityToken))
                {
                    credential = new AppleSignInCredential
                    {
                        IdentityToken = identityToken,
                        Nonce = OptionalText(args, "nonce")
                    };
                }
                token.ThrowIfCancellationRequested();
                // Once submitted, security mutations must finish and publish their result even
                // if SwiftUI removes the sheet and cancels its reply continuation.
                var updated = await modules.Accounts.Service.UpdateProfileAsync(
                    Text(args, "username"),
                    Text(args, "currentPassword", ""),
                    CancellationToken.None,
                    credential, ExpectedAccountScope(args));
                return updated;
            }
            case "settings.account.password":
            {
                AppleSignInCredential? credential = null;
                var identityToken = OptionalText(args, "identityToken");
                if (!string.IsNullOrWhiteSpace(identityToken))
                {
                    credential = new AppleSignInCredential
                    {
                        IdentityToken = identityToken,
                        Nonce = OptionalText(args, "nonce")
                    };
                }
                token.ThrowIfCancellationRequested();
                var updated = await modules.Accounts.Service.ChangePasswordAsync(
                    Text(args, "currentPassword", ""),
                    Text(args, "newPassword"),
                    CancellationToken.None, ExpectedAccountScope(args), credential);
                Publish(Data(("type", "accountDevicesChanged")));
                return updated;
            }
            case "settings.account.removal":
            {
                var account = await modules.Accounts.Service.GetStatusAsync(cancellationToken: token);
                var days = 0;
                var policyChecked = false;
                if (account.IsLoggedIn && args.TryGetProperty("expectedAccountId", out _))
                {
                    try
                    {
                        var policy = await modules.Accounts.Service.GetDeletionCapabilityAsync(ExpectedAccountScope(args), token);
                        policyChecked = true;
                        if (policy.Enabled) days = policy.ReviewDays;
                    }
                    catch (InvalidOperationException) { /* Old or offline: never offer deletion by mistake. */ }
                }
                return Data(("text", AccountRemovalText.For(days)), ("reviewDays", days),
                    ("serverDisabled", policyChecked && days == 0),
                    ("hasReceipt", modules.Accounts.Service.HasDeletionReceipt(account)));
            }
            case "settings.account.deletion.status":
            {
                var list = await modules.Accounts.Service.CheckDeletionStatusAsync(
                    (AccountRegion)args.GetProperty("region").GetInt32(), Text(args, "serverUrl"),
                    args.GetProperty("expectedSessionGeneration").GetInt64(), token);
                return Data(("message", string.Join("\n", list.Select(AccountRemovalText.For(0).Describe))),
                    ("status", list is ["deleted"] ? "deleted" : list.Any(x => x != "unknown") ? "accepted" : "unknown"));
            }
            case "settings.account.deletion.submit":
            {
                var days = args.GetProperty("reviewDays").GetInt32();
                var copy = AccountRemovalText.For(days);
                if (Text(args, "confirmation").Trim() != copy.DeleteToken) throw new InvalidOperationException("请求已取消。");
                var deletionStatus = await modules.Accounts.Service.RequestDeletionAsync(ExpectedAccountScope(args), days,
                    "申请删除账号", Text(args, "currentPassword", ""), new AppleSignInCredential
                    {
                        IdentityToken = Text(args, "identityToken", ""), Nonce = OptionalText(args, "nonce"),
                        AuthorizationCode = OptionalText(args, "authorizationCode")
                    }, token);
                return Data(("message", copy.Describe(deletionStatus)), ("status", deletionStatus));
            }
            case "settings.account.close":
            {
                var confirmation = Text(args, "confirmation").Trim();
                if (confirmation != AccountRemovalText.For(0).DisableToken) throw new InvalidOperationException("请求已取消。");
                confirmation = "停用账号";
                AppleSignInCredential? credential = null;
                var identityToken = OptionalText(args, "identityToken");
                if (!string.IsNullOrWhiteSpace(identityToken))
                {
                    credential = new AppleSignInCredential
                    {
                        IdentityToken = identityToken,
                        AuthorizationCode = OptionalText(args, "authorizationCode"),
                        Nonce = OptionalText(args, "nonce")
                    };
                }
                token.ThrowIfCancellationRequested();
                await modules.Accounts.Service.CloseAccountAsync(
                    Text(args, "currentPassword", ""),
                    confirmation,
                    CancellationToken.None,
                    credential, ExpectedAccountScope(args));
                return Data(("message", AccountRemovalText.For(0).Disabled));
            }
            case "settings.account.reset.request":
                var resetRetry = await modules.Accounts.Service.RequestPasswordResetAsync(Text(args, "serverUrl"), Text(args, "username"), token,
                    OptionalText(args, "turnstileToken"), expectedRegion: (AccountRegion)args.GetProperty("region").GetInt32(), expectedSessionGeneration: args.GetProperty("expectedSessionGeneration").GetInt64());
                return Data(("message", UiText.Get("若该账号可以通过邮箱找回密码，我们会发送验证码。请查收邮件并设置新密码，有效期以邮件为准。")), ("retryAfterSeconds", resetRetry));
            case "settings.account.reset.confirm":
                await modules.Accounts.Service.ResetPasswordAsync(Text(args, "serverUrl"), Text(args, "username"),
                    Text(args, "code"), Text(args, "newPassword"), Text(args, "confirmPassword"), token);
                return Data(("message", UiText.Get("密码已重置，请使用新密码登录。")));
            case "settings.account.email.request":
                var verifyRetry = await modules.Accounts.Service.RequestEmailVerificationAsync(token, OptionalText(args, "turnstileToken"),
                    ExpectedAccountScope(args));
                return Data(("message", UiText.Get("验证码已发送至注册邮箱，有效期以邮件为准。")), ("retryAfterSeconds", verifyRetry));
            case "settings.account.email.verify":
                return await modules.Accounts.Service.ConfirmEmailVerificationAsync(Text(args, "code"), token, ExpectedAccountScope(args));
            case "settings.privacy.appleRefundConsumption":
            {
                var scope = ExpectedAccountScope(args);
                var accounts = modules.Accounts.Service;
                var result = args.TryGetProperty("consented", out var decision)
                    ? await accounts.SetAppleRefundConsentAsync(scope, decision.GetBoolean(),
                        args.GetProperty("policyVersion").GetInt32(), token)
                    : await accounts.ReadAppleRefundConsentAsync(scope, token);
                return Data(("available", result.Available), ("consented", result.Consented),
                    ("policyVersion", result.PolicyVersion));
            }
            case "settings.membership.betaAccess":
                return await ReadBetaMembershipAccessAsync(args, token);
            case "settings.membership.officialCloudStatus":
                return await ReadOfficialCloudStorageAsync(args, token);
            case "settings.membership.summary":
                return await modules.Accounts.Membership.ReadSummaryAsync(ExpectedAccountScope(args), token);
            case "settings.membership.get":
                return MembershipSnapshot(await modules.Accounts.Membership.RefreshAsync(token,
                    args.TryGetProperty("expectedAccountId", out _) ? ExpectedAccountScope(args) : null), DateTimeOffset.UtcNow);
#if LIBZORA_IOS_SYNC_BUYOUT
            case "settings.membership.storekit.cloud.configuration":
                return await modules.Accounts.Service.GetCloudStoreKitConfigurationAsync(ExpectedAccountScope(args), token);
            case "settings.membership.storekit.cloud.verify":
            {
                var transactionId = Text(args, "transactionId");
                await modules.Accounts.Service.VerifyCloudStoreKitTransactionAsync(ExpectedAccountScope(args),
                    Text(args, "productId"), transactionId, Text(args, "storeKitEnvironment"), token);
                // The HTTP endpoint verifies the exact scoped request before
                // projecting entitlement. This echo binds the native callback.
                return Data(("verified", true), ("transactionId", transactionId));
            }
            case "settings.membership.storekit.configuration":
                return await modules.Accounts.Service.GetStoreKitConfigurationAsync(ExpectedAccountScope(args), token);
            case "settings.membership.storekit.verify":
                return await modules.Accounts.Service.VerifyStoreKitTransactionAsync(ExpectedAccountScope(args),
                    Text(args, "productId"), Text(args, "transactionId"), token, OptionalText(args, "storeKitEnvironment"));
#endif
            case "settings.membership.trialClaim":
                var trialScope = ExpectedAccountScope(args);
                if (trialScope.Region != AccountRegion.International
                    || !string.Equals(trialScope.ServerUrl,
                        IOSNativeRequestPolicy.InternationalAccountEndpoint, StringComparison.Ordinal))
                    throw new InvalidOperationException(UiText.Get("当前暂未开放试用领取。"));
                // User-confirmed duration is a precondition, never a requested grant.
                var displayedDays = args.GetProperty("trialDays").GetInt32();
                await modules.Accounts.Membership.ClaimTrialAsync(token, trialScope, displayedDays);
                return MembershipSnapshot(await modules.Accounts.Membership.RefreshAsync(token, trialScope), DateTimeOffset.UtcNow);
            case "settings.membership.kick":
                await modules.Accounts.Membership.KickAsync(Guid.Parse(Text(args, "deviceId")), token, expectedScope: ExpectedAccountScope(args));
                return Data(("message", UiText.Get("设备已退出登录。")));
#if DEBUG
            case "settings.developer.toggle":
                _shell.ToggleDeveloperMode();
                break;
#endif
            case "settings.legal.get":
                return LegalDocuments.GetDocument(Text(args, "kind") switch
                {
                    "terms" => LegalDocumentKind.UserAgreement,
                    "privacy" => LegalDocumentKind.PrivacyPolicy,
                    _ => throw new ArgumentException("Unknown legal document."),
                });
            case "settings.feedback.submit":
                // Reject legacy calls before reading content, images or local logs.
                throw new InvalidOperationException(UiText.Get("账号服务不接收反馈、截图或日志，请使用 GitHub Issues。"));
            case "settings.profile":
                await modules.Library.Books.InitializeAsync(token);
                var syncProfile = await modules.Sync.Service.LoadSettingsAsync(token);
                var aiProfile = await modules.Ai.Settings.LoadAsync(token);
                var emailProfile = await modules.Integrations.KindleEmailSettings.LoadAsync(token);
                var profileStorage = await Task.Run(() => ComputeStorageBreakdown(modules.Paths, modules.Reader.TtsCache.CacheRoot), token);
#if DEBUG
                var profileAccount = TryRegistrationPreview("settings.account.get", args, out var registrationStatus)
                    ? registrationStatus : await TryAccountSecurityPreviewAsync("settings.account.get", args)
                        ?? await modules.Accounts.Service.GetStatusAsync(cancellationToken: token);
#else
                var profileAccount = await modules.Accounts.Service.GetStatusAsync(cancellationToken: token);
#endif
                return Data(("version", ApplicationVersion.GetDisplayVersion(typeof(MobileApp).Assembly)),
                    ("sync", syncProfile.Settings is { Enabled: true, IsConfigured: true } ? UiText.Get("{0} · 已配置", syncProfile.Settings.ProviderName) : UiText.Get("未开启")),
                    ("ai", aiProfile.IsConfigured ? aiProfile.ProviderDisplayName : UiText.Get("未设置")),
                    ("kindle", emailProfile.IsConfigured ? UiText.Get("已设置") : UiText.Get("未设置")),
                    ("storage", profileStorage.TotalText),
                    ("account", profileAccount));
            case "settings.storage.get":
                return await Task.Run(() => ComputeStorageBreakdown(modules.Paths, modules.Reader.TtsCache.CacheRoot), token);
            case "settings.storage.clearCache":
                await PauseReaderCacheMaintenanceAsync(discardPending: true);
                try
                {
                    _reader?.NativeCancelSpeechCache();
                    await modules.Reader.TtsCache.ClearAllAsync(token);
                    return await Task.Run(() =>
                    {
                        ClearDirectoryContents(modules.Paths.ReaderCache);
                        ClearDirectoryContents(modules.Paths.Logs);
                        return ComputeStorageBreakdown(modules.Paths, modules.Reader.TtsCache.CacheRoot);
                    }, token);
                }
                finally { await ResumeReaderCacheMaintenanceAsync(); }
            case "settings.ai.get": return await modules.Ai.Settings.LoadAsync(token);
            case "settings.ai.defaults":
                var defaults = AiConnectionSettings.GetDefaults(Text(args, "provider", "deepseek"));
                return Data(("baseUrl", defaults.BaseUrl), ("model", defaults.Model));
            case "settings.ai.save":
            case "settings.ai.test":
            case "settings.ai.models":
                var ai = args.GetProperty("settings").Deserialize(IOSNativeJsonContext.Default.AiConnectionSettings)
                    ?? throw new InvalidDataException(UiText.Get("无效的 AI 设置。"));
                if (!Uri.TryCreate(ai.BaseUrl, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https"))
                    throw new InvalidOperationException(UiText.Get("请输入有效的接口地址。"));
                if (command != "settings.ai.save" && !await AuthorizeAssistantAsync(token))
                    throw new InvalidOperationException(UiText.Get("已取消 AI 授权，未发送任何内容。"));
                if (command == "settings.ai.models")
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    var models = await modules.Ai.ChatClient.ListModelsAsync(ai, timeout.Token);
                    return Data(("models", models.ToArray()));
                }
                if (command == "settings.ai.test")
                {
                    await modules.Ai.ChatClient.TestConnectionAsync(ai, token);
                    return Data(("message", UiText.Get("连接成功")));
                }
                await modules.Ai.Settings.SaveAsync(ai, token);
                break;
            case "settings.kindle.get": return await modules.Integrations.KindleEmailSettings.LoadAsync(token);
            case "settings.kindle.save":
                var email = args.GetProperty("settings").Deserialize(IOSNativeJsonContext.Default.KindleEmailSettings)
                    ?? throw new InvalidDataException(UiText.Get("无效的邮箱设置。"));
                if (email.Validate() is { } emailInvalid) throw new InvalidOperationException(emailInvalid);
                await modules.Integrations.KindleEmailSettings.SaveAsync(KindleEmailSettings.Normalize(email), token);
                break;
            case "settings.speech.get":
                var paidSpeech = IOSMemberPerks.IsUnlocked;
                var detectedLanguage = _reader?.NativeGetSpeechLanguage() ?? "zh";
                var savedSpeech = await modules.Reader.TtsSettings.LoadAsync(token);
                using (var engine = new IOSTtsEngine(Path.Combine(Path.GetTempPath(), "Libzora", "tts")))
                    return Data(("settings", savedSpeech),
                        ("voices", (await engine.GetVoicesAsync(token)).ToArray()),
                        ("detectedLanguage", detectedLanguage),
                        ("provider", IOSFishAudioSettings.EffectiveSelected ? FishAudioTtsEngine.ProviderId : TtsSettings.DefaultProvider),
                        ("fishVoices", FishAudioTtsEngine.PresetVoices.ToArray()),
                        ("fishVoice", IOSFishAudioSettings.FishVoice),
                        ("fishModel", IOSFishAudioSettings.Model),
                        ("fishModels", FishAudioModelCatalog.Models.ToArray()),
                        ("customVoices", paidSpeech ? IOSFishAudioSettings.CustomVoices : Array.Empty<TtsVoiceInfo>()),
                        ("systemVoice", IOSFishAudioSettings.Selected ? IOSFishAudioSettings.SystemVoice : savedSpeech.Voice),
                        ("hasApiKey", paidSpeech && !string.IsNullOrWhiteSpace(IOSFishAudioSettings.ReadKey())));
            case "settings.speech.save":
                _reader?.NativeCancelSpeechCache();
                CancelSpeechPreview();
                var speech = await modules.Reader.TtsSettings.LoadAsync(token);
                var selectFish = Text(args, "provider", IOSFishAudioSettings.EffectiveSelected ? FishAudioTtsEngine.ProviderId : TtsSettings.DefaultProvider)
                    == FishAudioTtsEngine.ProviderId;
                var apiKey = Text(args, "apiKey", "");
                if (selectFish || !string.IsNullOrWhiteSpace(apiKey)) RequireMemberPerks();
                if (!IOSMemberPerks.IsUnlocked)
                {
                    var systemVoice = Text(args, "voice", IOSFishAudioSettings.Selected ? IOSFishAudioSettings.SystemVoice : speech.Voice);
                    speech.Speed = args.GetProperty("speed").GetDouble();
                    speech.AutoAdvance = Flag(args, "autoAdvance", speech.AutoAdvance);
                    IOSFishAudioSettings.SaveSystemVoice(systemVoice);
                    // Keep the member's Fish choice and Keychain configuration.
                    if (!IOSFishAudioSettings.Selected) speech.Voice = systemVoice;
                    await modules.Reader.TtsSettings.SaveAsync(speech, token);
                    if (_reader is { } systemReader) await systemReader.NativeReloadSpeechSettingsAsync();
                    break;
                }
                var fishModel = FishAudioModelCatalog.Normalize(Text(args, "model", IOSFishAudioSettings.Model));
                var recreateEngine = selectFish != IOSFishAudioSettings.Selected || !string.IsNullOrWhiteSpace(apiKey)
                    || fishModel != IOSFishAudioSettings.Model;
                if (recreateEngine && _reader is { } readerBeforeSave)
                    await readerBeforeSave.NativeStopSpeechAsync();
                var previousSystemVoice = IOSFishAudioSettings.Selected ? null : speech.Voice;
                RequireMemberPerks();
                IOSFishAudioSettings.SaveKey(apiKey);
                speech.Model = selectFish ? fishModel : string.Empty;
                speech.Voice = Text(args, "voice", speech.Voice);
                speech.Speed = args.GetProperty("speed").GetDouble();
                speech.AutoAdvance = Flag(args, "autoAdvance", speech.AutoAdvance);
                await modules.Reader.TtsSettings.SaveAsync(speech, token);
                IOSFishAudioSettings.SaveModel(fishModel);
                IOSFishAudioSettings.SaveSelection(selectFish, speech.Voice, previousSystemVoice);
                if (_reader is { } activeReader)
                    await activeReader.NativeReloadSpeechSettingsAsync(recreateEngine);
                break;
            case "settings.speech.model":
                RequireMemberPerks();
                _reader?.NativeCancelSpeechCache();
                CancelSpeechPreview();
                var selectedModel = FishAudioModelCatalog.Normalize(Text(args, "model", IOSFishAudioSettings.Model));
                if (IOSFishAudioSettings.Selected && _reader is { } readerBeforeModel)
                    await readerBeforeModel.NativeStopSpeechAsync();
                var modelSettings = await modules.Reader.TtsSettings.LoadAsync(token);
                if (IOSFishAudioSettings.Selected) modelSettings.Model = selectedModel;
                await modules.Reader.TtsSettings.SaveAsync(modelSettings, token);
                IOSFishAudioSettings.SaveModel(selectedModel);
                if (IOSFishAudioSettings.Selected && _reader is { } readerAfterModel)
                    await readerAfterModel.NativeReloadSpeechSettingsAsync(recreateEngine: true);
                break;
            case "settings.speech.custom.add":
                RequireMemberPerks();
                var customVoices = FishAudioCustomVoiceCatalog.AddOrUpdate(IOSFishAudioSettings.CustomVoices,
                    Text(args, "name", ""), Text(args, "id", ""));
                IOSFishAudioSettings.SaveCustomVoices(customVoices);
                return Data(("customVoices", customVoices));
            case "settings.speech.custom.delete":
                RequireMemberPerks();
                _reader?.NativeCancelSpeechCache();
                var deleteId = Text(args, "id", "");
                var remainingCustomVoices = FishAudioCustomVoiceCatalog.Remove(IOSFishAudioSettings.CustomVoices, deleteId);
                IOSFishAudioSettings.SaveCustomVoices(remainingCustomVoices);
                if (string.Equals(IOSFishAudioSettings.FishVoice, deleteId, StringComparison.OrdinalIgnoreCase))
                {
                    IOSFishAudioSettings.ResetFishVoice();
                    if (IOSFishAudioSettings.Selected)
                    {
                        var afterDelete = await modules.Reader.TtsSettings.LoadAsync(token);
                        afterDelete.Voice = IOSFishAudioSettings.FishVoice;
                        await modules.Reader.TtsSettings.SaveAsync(afterDelete, token);
                        if (_reader is { } readerAfterDelete) await readerAfterDelete.NativeReloadSpeechSettingsAsync();
                    }
                }
                return Data(("customVoices", remainingCustomVoices));
            case "settings.speech.voice":
                _reader?.NativeCancelSpeechCache();
                var speechForVoice = await modules.Reader.TtsSettings.LoadAsync(token);
                if (!IOSMemberPerks.IsUnlocked && IOSFishAudioSettings.Selected)
                {
                    IOSFishAudioSettings.SaveSystemVoice(Text(args, "voice", IOSFishAudioSettings.SystemVoice));
                    if (_reader is { } fallbackReader) await fallbackReader.NativeReloadSpeechSettingsAsync();
                    break;
                }
                speechForVoice.Voice = Text(args, "voice", speechForVoice.Voice);
                await modules.Reader.TtsSettings.SaveAsync(speechForVoice, token);
                if (_reader is { } readerForVoice)
                    await readerForVoice.NativeReloadSpeechSettingsAsync();
                break;
            default: throw new InvalidOperationException(UiText.Get("未知设置操作：{0}", command));
        }
        return Data();
    }

    private void CancelSpeechPreview() => ReplaceSpeechPreviewCts(null);

    private void ReplaceSpeechPreviewCts(CancellationTokenSource? replacement)
    {
        var previous = Interlocked.Exchange(ref _speechPreviewCts, replacement);
        if (previous is null) return;
        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
        previous.Dispose();
    }

    private async Task PreviewSpeechAsync(JsonElement args, CancellationToken token)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        ReplaceSpeechPreviewCts(cts);
        var previewToken = cts.Token;
        string? tempAudioPath = null;
        try
        {
            if (_reader is { } activeReader)
                await activeReader.NativeStopSpeechAsync();

            previewToken.ThrowIfCancellationRequested();
            var provider = Text(args, "provider", TtsSettings.DefaultProvider);
            var selectFish = string.Equals(provider, FishAudioTtsEngine.ProviderId, StringComparison.Ordinal);
            var voice = Text(args, "voice", TtsOptions.DefaultVoice);
            var culture = Text(args, "culture", "");
            var apiKey = Text(args, "apiKey", "");
            var rawSpeed = ReadDouble(args, "speed", 1.0);
            var speed = double.IsFinite(rawSpeed) ? Math.Clamp(rawSpeed, 0.5, 2.0) : 1.0;

            var options = TtsOptions.Normalize(new TtsOptions
            {
                Provider = selectFish ? FishAudioTtsEngine.ProviderId : TtsSettings.DefaultProvider,
                Model = selectFish ? FishAudioModelCatalog.Normalize(Text(args, "model", IOSFishAudioSettings.Model)) : string.Empty,
                Language = culture,
                Voice = voice,
                AudioFormat = selectFish ? "mp3" : "wav",
                RatePercent = (int)Math.Round((speed - 1.0) * 100.0)
            });
            var sample = TtsService.GetPreviewText(voice, culture);
            using var player = new IOSTtsAudioPlayer();
            if (!selectFish)
            {
                await player.SpeakAsync(sample, options, previewToken);
                return;
            }

            RequireMemberPerks();
            var key = !string.IsNullOrWhiteSpace(apiKey) ? apiKey.Trim() : IOSFishAudioSettings.ReadKey();
            using var engine = new FishAudioTtsEngine(() => key, networkEnabled: () => IOSMemberPerks.IsUnlocked);
            var generated = await engine.SynthesizeAsync(sample, options, previewToken);
            tempAudioPath = generated.AudioPath;
            if (!generated.IsSuccess || string.IsNullOrWhiteSpace(generated.AudioPath))
                throw new InvalidOperationException(generated.ErrorMessage ?? UiText.Get("声音试听失败。"));
            await player.PlayAsync(generated.AudioPath, previewToken);
        }
        catch (OperationCanceledException) when (previewToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(tempAudioPath))
            {
                try { File.Delete(tempAudioPath); }
                catch { }
            }
            if (ReferenceEquals(Interlocked.CompareExchange(ref _speechPreviewCts, null, cts), cts))
                cts.Dispose();
        }
    }

    // Keep the three mobile catalog keys visible to the iOS localization checker.
    // Other feature errors retain their existing localization path.
    private async Task ExportSyncProfileAsync(S3SyncSettings settings, CancellationToken token)
    {
        if (!await ConfirmAsync(UiText.Get("导出连接参数"), UiText.Get("参数文件会明文包含当前服务的账号和密码，请只保存或分享给信任的位置。同步加密密钥不会导出。"), UiText.Get("继续导出"))) return;
        var directory = Path.Combine(Path.GetTempPath(), "libzora-native-sync-profile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, $"Libzora-{settings.ProviderName}-{DateTime.Now:yyyyMMdd-HHmmss}"
                + SyncConnectionProfileService.FileExtension(settings.Provider));
            await SyncConnectionProfileService.ExportAsync(path, settings, token);
            if (_shell.Services.FileShare is { } share && await share.ShareFileAsync(path))
                PublishSuccessToast(UiText.Get("参数文件已导出。"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private async Task<object> DispatchDictionaryAsync(string command, JsonElement args, CancellationToken token)
    {
        var dictionary = _shell.Modules.Library.Dictionary;
        switch (command)
        {
            case "dictionary.get": return (await dictionary.ListAsync(token)).ToArray();
            case "dictionary.lookup": return (await dictionary.LookupAsync(Text(args, "term").Trim(), token)).ToArray();
            case "dictionary.lookupRendered":
                var lookupEntries = (await dictionary.LookupAsync(Text(args, "term").Trim(), token)).ToArray();
                DictionaryHtmlPalette? palette = null;
                if (args.TryGetProperty("palette", out var paletteElement) && paletteElement.ValueKind == JsonValueKind.Object)
                    palette = paletteElement.Deserialize(IOSNativeJsonContext.Default.DictionaryHtmlPalette);
                var renderedHtml = lookupEntries.Any(entry => entry.Html is not null)
                    ? DictionaryHtmlRenderer.Render(lookupEntries, palette)
                    : null;
                return Data(
                    ("entries", renderedHtml is null ? lookupEntries : Array.Empty<DictionaryEntry>()),
                    ("renderedHtml", renderedHtml),
                    ("entryCount", lookupEntries.Length));
            case "dictionary.wikipedia":
                var wikipediaArticle = await WikipediaLookup.LookupAsync(
                    Text(args, "term").Trim(),
                    UiText.CurrentLanguage,
                    token);
                return wikipediaArticle is null
                    ? Array.Empty<WikipediaArticle>()
                    : new[] { wikipediaArticle };
            case "dictionary.ai":
            {
                var term = Text(args, "term").Trim();
                if (term.Length == 0) return Data(("text", string.Empty));
                var ai = await _shell.Modules.Ai.Settings.LoadAsync(token);
                if (!ai.IsConfigured) throw new InvalidOperationException(UiText.Get("请先在“我的”中设置 AI 接口。"));
                if (!await AuthorizeAssistantAsync(token))
                    throw new InvalidOperationException(UiText.Get("已取消 AI 授权，未发送任何内容。"));
                var instructions = UiText.CurrentLanguage == "zh-CN"
                    ? "你是简洁准确的词典助手。请用中文解释用户查询的词语或短语：给出音标/词性（如适用）、核心释义与 1–2 个简短例句，直接输出，不要寒暄。"
                    : $"You are a concise dictionary assistant. Explain the queried word or phrase in {UiText.CurrentLanguage}: provide pronunciation/part of speech if applicable, core meanings, and 1-2 brief examples directly without preamble.";
                var answer = await _shell.Modules.Ai.ChatClient.CompleteAsync(
                    ai, instructions, term, Array.Empty<AiConversationTurn>(), token);
                return Data(("text", answer));
            }
            case "dictionary.toggle": await dictionary.SetEnabledAsync(Text(args, "id"), Flag(args, "enabled"), token); break;
            case "dictionary.remove":
                if (await ConfirmAsync(UiText.Get("移除词典"), UiText.Get("移除后可以重新导入。"), UiText.Get("移除"))) await dictionary.RemoveAsync(Text(args, "id"), token);
                break;
            case "dictionary.import":
                var files = await _shell.Services.ImportSource.PickFilesAsync(token);
                try
                {
                    var imported = await ImportDictionaryFilesAsync(dictionary, files, token);
                    return Data(("importedCount", imported.Count), ("names", imported.ToArray()));
                }
                finally { _shell.Services.ImportSource.ReleaseFiles(files); }
            default: throw new InvalidOperationException(UiText.Get("未知词典操作：{0}", command));
        }
        return Data();
    }

    internal static async Task<List<string>> ImportDictionaryFilesAsync(
        DictionaryService dictionary,
        IReadOnlyList<string> files,
        CancellationToken token)
    {
        if (files.Count == 0) return [];
        var cssFiles = files
            .Where(path => Path.GetExtension(path).Equals(".css", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var dictionaryFiles = files
            .Where(path => !Path.GetExtension(path).Equals(".css", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (dictionaryFiles.Length == 0)
            throw new InvalidOperationException(UiText.Get("请选择 MDX、MOBI、AZW、PRC、TXT、TSV 或 CSV 词典文件。"));

        foreach (var cssFile in cssFiles)
        {
            foreach (var mdxDirectory in dictionaryFiles
                .Where(path => Path.GetExtension(path).Equals(".mdx", StringComparison.OrdinalIgnoreCase))
                .Select(Path.GetDirectoryName)
                .Where(dir => !string.IsNullOrWhiteSpace(dir))
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var targetCss = Path.Combine(mdxDirectory!, Path.GetFileName(cssFile));
                if (!string.Equals(Path.GetFullPath(cssFile), Path.GetFullPath(targetCss), StringComparison.OrdinalIgnoreCase)
                    && !File.Exists(targetCss))
                    File.Copy(cssFile, targetCss);
            }
        }

        var imported = new List<string>(dictionaryFiles.Length);
        foreach (var file in dictionaryFiles)
        {
            try
            {
                var definition = await Task.Run(() => dictionary.ImportAsync(file, cancellationToken: token), token);
                imported.Add(definition.Name);
            }
            catch (InvalidOperationException exception)
                when (exception.Message.Contains("Calibre", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(UiText.Get("此 Kindle 词典需要 Calibre 转换，手机版无法导入。"), exception);
            }
        }
        return imported;
    }

    private static NativeStorageBreakdown ComputeStorageBreakdown(AppPaths paths, string? ttsCacheRoot = null)
    {
        var books = MeasureDirectory(paths.Library);
        var dictionaries = MeasureDirectory(paths.Dictionaries);
        var fonts = MeasureDirectory(paths.Fonts);

        var readerCache = MeasureDirectory(paths.ReaderCache);
        var logs = MeasureDirectory(paths.Logs);
        var covers = MeasureDirectory(paths.Covers);
        var materialCovers = MeasureDirectory(Path.Combine(paths.Data, "reading-material-covers"));
        var ttsCache = MeasureTtsAudioCache(ttsCacheRoot);
        var cacheBytes = readerCache.Bytes + logs.Bytes + covers.Bytes + materialCovers.Bytes + ttsCache.AllBytes;
        var cacheFiles = readerCache.Files + logs.Files + covers.Files + materialCovers.Files + ttsCache.AllFiles;
        var clearableCacheBytes = readerCache.Bytes + logs.Bytes + ttsCache.ClearableBytes;

        var backups = MeasureDirectory(paths.Backups);
        var trash = MeasureDirectory(paths.Trash);
        var backupsTrashBytes = backups.Bytes + trash.Bytes;
        var backupsTrashFiles = backups.Files + trash.Files;

        var excludedList = new List<string>
        {
            paths.Library,
            paths.Dictionaries,
            paths.Fonts,
            paths.ReaderCache,
            paths.Logs,
            paths.Covers,
            Path.Combine(paths.Data, "reading-material-covers"),
            paths.Backups,
            paths.Trash,
        };
        if (!string.IsNullOrWhiteSpace(ttsCacheRoot))
            excludedList.Add(Path.GetFullPath(ttsCacheRoot));
        var excludedRoots = excludedList
            .Select(NormalizePrefix)
            .ToArray();

        var other = MeasureOtherFiles(paths.Root, excludedRoots);

        var categories = new[]
        {
            new NativeStorageCategory("books", books.Bytes, MobileFormat.Size(books.Bytes), books.Files),
            new NativeStorageCategory("dictionaries", dictionaries.Bytes, MobileFormat.Size(dictionaries.Bytes), dictionaries.Files),
            new NativeStorageCategory("fonts", fonts.Bytes, MobileFormat.Size(fonts.Bytes), fonts.Files),
            new NativeStorageCategory("cache", cacheBytes, MobileFormat.Size(cacheBytes), cacheFiles),
            new NativeStorageCategory("backupsTrash", backupsTrashBytes, MobileFormat.Size(backupsTrashBytes), backupsTrashFiles),
            new NativeStorageCategory("other", other.Bytes, MobileFormat.Size(other.Bytes), other.Files),
        };

        var totalBytes = categories.Sum(category => category.Bytes);
        return new NativeStorageBreakdown(
            TotalBytes: totalBytes,
            TotalText: MobileFormat.Size(totalBytes),
            ClearableCacheBytes: clearableCacheBytes,
            ClearableCacheText: MobileFormat.Size(clearableCacheBytes),
            Categories: categories);
    }

    private static string NormalizePrefix(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full + Path.DirectorySeparatorChar;
    }

    private static (long Bytes, int Files) MeasureDirectory(string path)
    {
        if (!Directory.Exists(path)) return (0, 0);
        long bytes = 0;
        var files = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    bytes += new FileInfo(file).Length;
                    files++;
                }
                catch { }
            }
        }
        catch { }
        return (bytes, files);
    }

    private static (long Bytes, int Files) MeasureOtherFiles(string root, string[] excludedPrefixes)
    {
        if (!Directory.Exists(root)) return (0, 0);
        long bytes = 0;
        var files = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var full = Path.GetFullPath(file);
                var excluded = false;
                foreach (var prefix in excludedPrefixes)
                {
                    if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        excluded = true;
                        break;
                    }
                }
                if (excluded) continue;
                try
                {
                    bytes += new FileInfo(file).Length;
                    files++;
                }
                catch { }
            }
        }
        catch { }
        return (bytes, files);
    }

    private static (long AllBytes, int AllFiles, long ClearableBytes) MeasureTtsAudioCache(string? ttsCacheRoot)
    {
        if (string.IsNullOrWhiteSpace(ttsCacheRoot) || !Directory.Exists(ttsCacheRoot))
            return (0, 0, 0);
        long allBytes = 0;
        var allFiles = 0;
        long clearableBytes = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(ttsCacheRoot, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var len = new FileInfo(file).Length;
                    allBytes += len;
                    allFiles++;
                    if (!StorageUsageService.IsTtsCacheMetadataFile(file))
                        clearableBytes += len;
                }
                catch { }
            }
        }
        catch { }
        return (allBytes, allFiles, clearableBytes);
    }

    private static void ClearDirectoryContents(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var file in Directory.EnumerateFiles(path))
        {
            try { File.Delete(file); } catch { }
        }
        foreach (var directory in Directory.EnumerateDirectories(path))
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }
}
#endif

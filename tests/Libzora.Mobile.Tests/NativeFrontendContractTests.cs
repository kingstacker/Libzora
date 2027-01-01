using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;
using Libzora.iOSHead;
using Libzora.Mobile.Views;
using Xunit;
using static Libzora.iOSHead.IOSNativeJson;

namespace Libzora.Mobile.Tests;

public sealed class NativeFrontendContractTests
{
    [Fact]
    public void OfficialCloudRequiresCurrentSignedInInternationalSessionAndExactDeployment()
    {
        var now = DateTimeOffset.UtcNow;
        var account = new AccountStatus(IOSNativeRequestPolicy.InternationalAccountEndpoint,
            new AccountUser(Guid.NewGuid(), "sample"), now.AddHours(1));
        bool Allowed(AccountStatus status) => IOSNativeRequestPolicy.MayCheckOfficialCloud(
            status, AccountRegion.International, now);
        Assert.True(Allowed(account));
        Assert.False(Allowed(account with { Region = AccountRegion.China }));
        Assert.False(IOSNativeRequestPolicy.MayCheckOfficialCloud(account, AccountRegion.China, now));
        Assert.False(Allowed(account with { RequiresDataRestart = true }));
        Assert.False(Allowed(account with { ExpiresAt = now }));
        Assert.False(Allowed(account with { User = null }));
        Assert.False(Allowed(account with { ServerUrl = "https://example.invalid" }));
    }

    [Fact]
    public void OfficialSavedProfileRevealsOnlyThePersonalEditorThatWasChosen()
    {
        var profile = new S3SyncSettings
        {
            Provider = SyncProvider.OfficialCloud, Enabled = true, EncryptionKey = "local",
            SecretKey = "localS3", WebDavPassword = "localDAV", PersonalStoragePrefix = "original"
        };
        var s3 = IOSNativeRequestPolicy.PersonalEditor(profile, "s3");
        Assert.Equal("original", s3.Prefix);
        Assert.Equal("localS3", s3.SecretKey);
        Assert.Empty(s3.WebDavPassword);
        Assert.Empty(s3.EncryptionKey);
        Assert.False(s3.Enabled);
        var dav = IOSNativeRequestPolicy.PersonalEditor(profile, "webdav");
        Assert.Equal("original", dav.Prefix);
        Assert.Equal("localDAV", dav.WebDavPassword);
        Assert.Empty(dav.SecretKey);
        Assert.Empty(dav.EncryptionKey);
        Assert.False(dav.Enabled);
        Assert.Throws<InvalidOperationException>(() => IOSNativeRequestPolicy.PersonalEditor(profile, "official-cloud"));
        Assert.False(IOSNativeRequestPolicy.MayRunSavedSync(profile with
            { Provider = SyncProvider.Custom, CustomProviderId = "official-cloud" }, "official-cloud"));
    }

    [Fact]
    public void OfficialCloudOnlyAcceptsSwitchesAndCannotRedirectRunOrExposePersonalCredentials()
    {
        const string payload = """
            {"provider":5,"providerId":"official-cloud","enabled":true,"automaticSyncEnabled":false,
             "prefix":"fake","endpoint":"https://invalid.example","secretKey":"fake","webDavPassword":"fake",
             "accountServerUrl":"https://wrong.example","skipTlsVerify":true,"encryptionKey":"wrong"}
            """;
        using var document = JsonDocument.Parse(payload);
        var current = new S3SyncSettings { AccountRegion = AccountRegion.International, EncryptionKey = "local" };
        var parsed = Read(document.RootElement, current, IOSNativeJsonContext.Default.S3SyncSettings);
        var draft = IOSNativeRequestPolicy.OfficialCloudDraft(current, parsed);
        Assert.Equal(SyncProvider.OfficialCloud, draft.Provider);
        Assert.Equal("official-cloud", draft.EffectiveProviderId);
        Assert.True(draft.Enabled);
        Assert.False(draft.DownloadBookFilesOnSync);
        Assert.False(draft.AutomaticSyncEnabled);
        Assert.Equal("libzora", draft.Prefix);
        Assert.Empty(draft.SecretKey);
        Assert.Empty(draft.WebDavPassword);
        Assert.Empty(draft.AccountServerUrl);
        Assert.Empty(draft.Endpoint);
        Assert.False(draft.SkipTlsVerify);
        Assert.Equal("local", draft.EncryptionKey);
        Assert.True(IOSNativeRequestPolicy.MayRunSavedSync(draft, "official-cloud"));
        Assert.False(IOSNativeRequestPolicy.MayRunSavedSync(draft, "icloud"));
        Assert.True(IOSNativeRequestPolicy.IsOfficialCloudCommand("settings.sync.save", "official-cloud"));
        Assert.True(IOSNativeRequestPolicy.IsOfficialCloudCommand("settings.sync.run", "official-cloud"));
        Assert.False(IOSNativeRequestPolicy.IsOfficialCloudCommand("settings.sync.save", "official-cloud-qa"));
        Assert.False(IOSNativeRequestPolicy.IsOfficialCloudCommand("settings.sync.run", null));
        Assert.False(IOSNativeRequestPolicy.IsOfficialCloudCommand("settings.sync.import", "official-cloud"));
        Assert.False(IOSNativeRequestPolicy.IsOfficialCloudCommand("settings.sync.export", "official-cloud"));
    }

    [Theory]
    [InlineData("settings.account.get", "{}", false)]
    [InlineData("settings.account.get", "{\"validateSession\":false}", false)]
    [InlineData("settings.account.get", "{\"validateSession\":true}", true)]
    [InlineData("settings.account.login", "{}", true)]
    [InlineData("settings.sync.official", "{}", true)]
    [InlineData("settings.membership.get", "{}", true)]
    [InlineData("settings.sync.run", "{}", true)]
    [InlineData("settings.sync.local", "{}", true)]
    [InlineData("settings.sync.local.get", "{}", true)]
    [InlineData("settings.speech.preview", "{}", true)]
    [InlineData("settings.ai.models", "{}", true)]
    [InlineData("dictionary.wikipedia", "{}", true)]
    [InlineData("dictionary.ai", "{}", true)]
    [InlineData("dictionary.lookup", "{}", false)]
    [InlineData("reader.speechCacheStatus", "{}", false)]
    [InlineData("reader.speechCacheJob", "{}", false)]
    [InlineData("reader.speechCacheProgress", "{}", false)]
    [InlineData("reader.speechCacheStart", "{}", true)]
    [InlineData("reader.open", "{}", true)]
    [InlineData("reader.fonts", "{}", false)]
    [InlineData("reader.fontDownload", "{}", true)]
    [InlineData("reader.fontRemove", "{}", false)]
    [InlineData("book.export", "{}", true)]
    [InlineData("book.kindle", "{}", true)]
    [InlineData("library.get", "{}", false)]
    [InlineData("library.sync", "{}", true)]
    [InlineData("backup.betaExport", "{}", true)]
    [InlineData("backup.export", "{}", false)]
    [InlineData("preferences.save", "{}", false)]
    [InlineData("settings.legal.get", "{}", false)]
    public void NativeRequestsKeepLocalWelcomeAndShelfIndependentOfNetwork(string command, string json, bool gated)
    {
        using var args = JsonDocument.Parse(json);
        Assert.Equal(gated, IOSNativeRequestPolicy.RequiresConsent(command, args.RootElement));
    }

    [Fact]
    public async Task AssistantEntryAndRealStreamingShareOneGrantAndRevokeBeforeSending()
    {
        HashSet<string> grants = ["libzora.privacy.assistant.v1", "libzora.ai.consent.scope.v2"];
        var prompts = 0;
        Task<bool> Authorize(bool choice) => IOSReaderPrivacy.AuthorizeAsync(IOSReaderPrivacy.AssistantKey,
            grants.Contains, key => grants.Add(key), () => { prompts++; return Task.FromResult(choice); }, default);
        var handler = new ConsentHandler();
        using var client = new AiChatClient(handler);
        var settings = new AiConnectionSettings
        {
            Provider = "custom", BaseUrl = "http://127.0.0.1:18080/v1", Model = "fixture"
        };
        async Task<string> Send()
        {
            var answer = string.Empty;
            await foreach (var chunk in IOSReaderPrivacy.StreamAssistantAsync(grants.Contains, client, settings,
                "fixture excerpt", "fixture question", [new AiConversationTurn("user", "fixture context")], "auto", default))
                answer += chunk.Text;
            return answer;
        }

        Assert.False(await Authorize(false));
        await Assert.ThrowsAsync<InvalidOperationException>(Send);
        Assert.Equal(0, handler.Requests);
        Assert.True(await Authorize(true)); // Entering the assistant does not send data.
        Assert.Equal(0, handler.Requests);
        Assert.True(await Authorize(false)); // No duplicate prompt on the send path.
        Assert.Equal("ok", await Send());
        settings.BaseUrl = "http://127.0.0.1:18081/v1";
        Assert.True(await Authorize(false));
        Assert.Equal("ok", await Send());
        Assert.Equal(2, prompts);
        Assert.Equal(2, handler.Requests);
        grants.Remove(IOSReaderPrivacy.AssistantKey); // Revoked while retrieving context.
        await Assert.ThrowsAsync<InvalidOperationException>(Send);
        Assert.Equal(2, handler.Requests);
        Assert.False(await Authorize(false));
        Assert.Equal(3, prompts);
    }

    private sealed class ConsentHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Null(request.Headers.Authorization);
            Assert.Equal(18079 + Requests, request.RequestUri?.Port);
            var body = await request.Content!.ReadAsStringAsync(token);
            Assert.Contains("fixture question", body);
            Assert.Contains("fixture context", body);
            Assert.Contains("fixture excerpt", body);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n\ndata: [DONE]\n\n",
                    System.Text.Encoding.UTF8, "text/event-stream")
            };
        }
    }

    [Fact]
    public async Task SystemOnlineAndPreviewShareOneSpeechGrantIndependentOfAiAndNetwork()
    {
        HashSet<string> grants = [IOSReaderPrivacy.AssistantKey, "libzora.privacy.speech.v1",
            "libzora.privacy.fishPreview.v1", "libzora.network.choice.v1"];
        var prompts = 0;
        Task<bool> Speech(bool choice) => IOSReaderPrivacy.AuthorizeAsync(IOSReaderPrivacy.SpeechKey,
            grants.Contains, key => grants.Add(key), () => { prompts++; return Task.FromResult(choice); }, default);
        Assert.False(await Speech(false));
        Assert.DoesNotContain(IOSReaderPrivacy.SpeechKey, grants);
        Assert.True(await Speech(true));
        Assert.True(await Speech(false)); // System networking is independent of this grant.
        Assert.True(await Speech(false)); // Preview does not prompt again.
        Assert.Equal(2, prompts);
        grants.Remove(IOSReaderPrivacy.SpeechKey);
        Assert.False(await Speech(false));
        Assert.Contains(IOSReaderPrivacy.AssistantKey, grants);
        Assert.Equal(3, prompts);
    }

    [Fact]
    public async Task DismissedReaderCannotPersistConsentWhilePromptIsPending()
    {
        using var token = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => IOSReaderPrivacy.AuthorizeAsync(
            IOSReaderPrivacy.SpeechKey, _ => false, _ => throw new InvalidOperationException("Unexpected consent save"),
            () => { token.Cancel(); return Task.FromResult(true); }, token.Token));
    }

    [Theory]
    [InlineData("settings.ai.enter", "{}", false, false)]
    [InlineData("settings.ai.revoke", "{}", false, false)]
    [InlineData("settings.speech.revoke", "{}", false, false)]
    [InlineData("settings.profile", "{}", false, false)]
    [InlineData("settings.account.get", "{}", false, false)]
    [InlineData("settings.account.get", "{\"validateSession\":true}", false, true)]
    [InlineData("settings.account.login", "{}", false, true)]
    [InlineData("settings.membership.storekit.verify", "{}", false, true)]
    [InlineData("settings.sync.local", "{}", false, false)]
    [InlineData("settings.sync.local.get", "{}", false, false)]
    [InlineData("settings.sync.local.run", "{}", false, true)]
    [InlineData("settings.sync.get", "{}", false, false)]
    [InlineData("settings.sync.access", "{}", false, true)]
    [InlineData("settings.sync.save", "{}", false, true)]
    [InlineData("settings.sync.test", "{}", false, true)]
    [InlineData("settings.sync.import", "{}", false, true)]
    [InlineData("settings.sync.export", "{}", false, true)]
    [InlineData("settings.sync.run", "{}", false, true)]
    [InlineData("settings.sync.official", "{}", false, true)]
    [InlineData("library.sync", "{}", false, true)]
    [InlineData("backup.betaExport", "{}", false, true)]
    [InlineData("backup.export", "{}", false, false)]
    [InlineData("settings.sync.readiness", "{}", false, true)]
    [InlineData("reader.open", "{}", false, false)]
    [InlineData("reader.translate", "{}", false, true)]
    [InlineData("reader.ai", "{}", false, true)]
    [InlineData("reader.speechCacheStatus", "{}", true, false)]
    [InlineData("reader.speechCacheJob", "{}", true, false)]
    [InlineData("reader.speechCacheProgress", "{}", true, false)]
    [InlineData("reader.speechCacheDelete", "{}", true, false)]
    [InlineData("reader.speechCacheStart", "{}", true, true)]
    [InlineData("reader.speechCacheStart", "{}", false, false)]
    [InlineData("reader.speech", "{}", true, true)]
    [InlineData("reader.speech", "{}", false, false)]
    [InlineData("reader.selectionSpeech", "{}", true, true)]
    [InlineData("settings.speech.preview", "{\"provider\":\"fish-audio\"}", false, true)]
    [InlineData("settings.speech.preview", "{\"provider\":\"system\"}", false, false)]
    [InlineData("book.export", "{}", false, false)]
    [InlineData("book.kindle", "{}", false, true)]
    [InlineData("dictionary.wikipedia", "{}", false, true)]
    [InlineData("settings.account.avatar.get", "{}", false, false)]
    [InlineData("settings.account.avatar.save", "{}", false, true)]
    [InlineData("library.import", "{}", false, false)]
    public void LocalReaderActionsDoNotRequireRemoteServices(string command, string json, bool remoteVoice, bool expected)
    {
        using var args = JsonDocument.Parse(json);
        Assert.Equal(expected, IOSNativeRequestPolicy.RequiresNetwork(command, args.RootElement, remoteVoice));
    }

    [Fact]
    public void ICloudPreviewOnlyDefaultsAnUntouchedLocalProfile()
    {
        var fresh = new S3SyncSettings { EncryptionKey = "test-key", AccountRegion = AccountRegion.International };
        Assert.True(IOSNativeRequestPolicy.MayPreviewICloud(fresh));
        Assert.False(IOSNativeRequestPolicy.MayPreviewICloud(fresh with { ProviderChosenByUser = true }));
        Assert.False(IOSNativeRequestPolicy.MayPreviewICloud(fresh with { Prefix = "custom" }));
        Assert.False(IOSNativeRequestPolicy.MayPreviewICloud(fresh with { Bucket = "draft" }));
        Assert.False(IOSNativeRequestPolicy.MayPreviewICloud(fresh with { Provider = SyncProvider.WebDav }));
    }

    [Fact]
    public void ManualSyncOnlyRunsTheEnabledSavedProvider()
    {
        var persisted = new S3SyncSettings { Provider = SyncProvider.ICloud, Enabled = false };
        Assert.False(IOSNativeRequestPolicy.MayRunSavedSync(persisted, "icloud"));
        var enabled = persisted with { Enabled = true };
        Assert.True(IOSNativeRequestPolicy.MayRunSavedSync(enabled, "icloud"));
        Assert.False(IOSNativeRequestPolicy.MayRunSavedSync(enabled, "s3"));
        Assert.False(IOSNativeRequestPolicy.MayRunSavedSync(enabled, "webdav"));
        Assert.False(IOSNativeRequestPolicy.MayRunSavedSync(enabled, null));
        Assert.False(IOSNativeRequestPolicy.MayRunSavedSync(enabled, ""));
    }

    [Fact]
    public void SystemNetworkingDoesNotOverrideAnOldOfflineOptOutDuringStartup()
    {
        Assert.True(IOSNativeRequestPolicy.AllowAutomaticServices(null));
        Assert.True(IOSNativeRequestPolicy.AllowAutomaticServices("allowed"));
        Assert.False(IOSNativeRequestPolicy.AllowAutomaticServices("offline"));
        var account = new AccountStatus("https://account.invalid", new AccountUser(Guid.NewGuid(), "sample"), null);
        var saved = new Dictionary<string, object?> { ["resumesAutomaticServices"] = true };
        foreach (var command in new[] { "settings.profile", "settings.account.get", "settings.sync.get",
                     "settings.sync.run", "settings.sync.local", "reader.ai", "reader.speech" })
            Assert.False(IOSNativeRequestPolicy.ResumesAutomaticServices(command, account));
        Assert.False(IOSNativeRequestPolicy.ResumesAutomaticServices("settings.account.login", account with { User = null }));
        Assert.False(IOSNativeRequestPolicy.ResumesAutomaticServices("settings.account.login", account with { RequiresDataRestart = true }));
        Assert.True(IOSNativeRequestPolicy.ResumesAutomaticServices("settings.account.login", account));
        Assert.False(IOSNativeRequestPolicy.ResumesAutomaticServices("settings.sync.save", new Dictionary<string, object?> { ["resumesAutomaticServices"] = false }));
        Assert.False(IOSNativeRequestPolicy.ResumesAutomaticServices("settings.sync.save", null));
        Assert.True(IOSNativeRequestPolicy.ResumesAutomaticServices("settings.sync.save", saved));
    }

    [Fact]
    public void PageTabsSendSessionScopedExcerptsWithoutCoordinatesAndDefaultToAutomatic()
    {
        var tab = new NativePageTab(Guid.NewGuid(), "伏笔", "#FBE6A8", "原文");
        using var document = JsonDocument.Parse(Serialize(Data(("type", "readerPageTabs"),
            ("sessionId", "reading"), ("pageTabs", new[] { tab }))));
        var item = document.RootElement.GetProperty("pageTabs")[0];
        Assert.Equal(tab.Id, item.GetProperty("id").GetGuid());
        Assert.Equal(tab.Title, item.GetProperty("title").GetString());
        Assert.Equal(tab.Color, item.GetProperty("color").GetString());
        Assert.Equal(tab.Quote, item.GetProperty("quote").GetString());
        Assert.Equal(4, item.EnumerateObject().Count());
        Assert.Equal("reading", document.RootElement.GetProperty("sessionId").GetString());
        using var current = JsonDocument.Parse(Serialize(Data(("type", "readerCurrentPageTabs"),
            ("sessionId", "reading"), ("currentPageTabIds", new[] { tab.Id }))));
        Assert.Equal(item.GetProperty("id").GetString(), current.RootElement.GetProperty("currentPageTabIds")[0].GetString());
        Assert.False(current.RootElement.TryGetProperty("pageTabs", out _));
        using var legacy = JsonDocument.Parse("{}");
        Assert.Equal(0, Read(legacy.RootElement, new MobilePreferences(), IOSNativeJsonContext.Default.MobilePreferences).ReaderPageTabMode);
        using var preferences = JsonDocument.Parse(Serialize(new MobilePreferences { ReaderPageTabMode = 3 }));
        Assert.Equal(3, preferences.RootElement.GetProperty("readerPageTabMode").GetInt32());
    }

    [Fact]
    public void CacheJobSummaryCarriesTerminalIdentityWithoutChapterData()
    {
        var job = new NativeSpeechCacheJobState(false, 1, 2, "failed")
        {
            JobId = "batch", Cancelled = true, Chapters = [new(1, "Chapter", true)]
        };
        using var document = JsonDocument.Parse(Serialize(SpeechCacheJob(job)));
        var result = document.RootElement;
        Assert.Equal("batch", result.GetProperty("jobId").GetString());
        Assert.True(result.GetProperty("cancelled").GetBoolean());
        Assert.False(result.GetProperty("running").GetBoolean());
        Assert.Equal(1, result.GetProperty("completed").GetInt32());
        Assert.Equal(2, result.GetProperty("total").GetInt32());
        Assert.Equal("failed", result.GetProperty("error").GetString());
        Assert.False(result.TryGetProperty("chapters", out _));
    }

    [Fact]
    public void ActiveCacheProgressTransmitsOnlyTheBatchWithParagraphCounts()
    {
        var job = new NativeSpeechCacheJobState(true, 0, 2, null, 4)
        {
            AudioFraction = 0.125,
            Chapters = [new(4, "Chapter A", false, "caching", 2, 8), new(7, "Chapter B", false, "queued")]
        };
        using var summary = JsonDocument.Parse(Serialize(SpeechCacheJob(job)));
        Assert.Equal(0.125, summary.RootElement.GetProperty("audioFraction").GetDouble());
        Assert.False(summary.RootElement.TryGetProperty("chapters", out _));
        using var document = JsonDocument.Parse(Serialize(SpeechCacheProgress("fixture", job)));
        Assert.Equal(0.125, document.RootElement.GetProperty("audioFraction").GetDouble());
        var root = document.RootElement;
        Assert.Equal("fixture", root.GetProperty("configurationId").GetString());
        Assert.Equal(4, root.GetProperty("workingChapterId").GetInt32());
        var rows = root.GetProperty("chapters");
        Assert.Equal(2, rows.GetArrayLength());
        Assert.Equal(2, rows[0].GetProperty("completedParagraphs").GetInt32());
        Assert.Equal(8, rows[0].GetProperty("totalParagraphs").GetInt32());
        Assert.False(rows[0].GetProperty("cached").GetBoolean());
        Assert.Equal("queued", rows[1].GetProperty("state").GetString());
        Assert.False(root.TryGetProperty("cachedBytes", out _));
        Assert.False(root.TryGetProperty("settings", out _));
    }

    [Fact]
    public void ReaderEventUsesSwiftFieldNamesAndNumericEnums()
    {
        var state = new NativeReaderState(true, true, false, "测试书", "第一章", "3 / 9", 32.5,
            false, null, TtsPlaybackState.Paused, "已暂停", "所选文字")
        {
            SelectionBounds = new(16, 120, 180, 390, 760, new(16, 130, 0, -16), new(93, 170, 0, 16))
        };
        using var document = JsonDocument.Parse(Serialize(Data(("type", "reader"), ("reader", state))));
        var reader = document.RootElement.GetProperty("reader");
        Assert.Equal("reader", document.RootElement.GetProperty("type").GetString());
        Assert.True(reader.GetProperty("ready").GetBoolean());
        Assert.Equal(3, reader.GetProperty("speechState").GetInt32());
        Assert.Equal(32.5, reader.GetProperty("progress").GetDouble());
        Assert.Equal("所选文字", reader.GetProperty("selectedText").GetString());
        var bounds = reader.GetProperty("selectionBounds");
        Assert.Equal(16, bounds.GetProperty("x").GetDouble());
        Assert.Equal(120, bounds.GetProperty("y").GetDouble());
        Assert.Equal(180, bounds.GetProperty("bottom").GetDouble());
        Assert.Equal(390, bounds.GetProperty("viewportWidth").GetDouble());
        Assert.Equal(760, bounds.GetProperty("viewportHeight").GetDouble());
        Assert.Equal(-16, bounds.GetProperty("start").GetProperty("dy").GetDouble());
        Assert.Equal(93, bounds.GetProperty("end").GetProperty("x").GetDouble());
        Assert.Equal(JsonValueKind.Null, reader.GetProperty("error").ValueKind);

        using var preferences = JsonDocument.Parse(Serialize(new MobilePreferences
            { ReaderTheme = ReaderTheme.Ink, GalleryMode = true, ColorfulMode = true, ShowBookSyncStatus = true, ShowBookRating = true }));
        Assert.Equal(5, preferences.RootElement.GetProperty("readerTheme").GetInt32());
        Assert.Equal(1.35, preferences.RootElement.GetProperty("readerFontScale").GetDouble());
        Assert.Equal("京华老宋体", preferences.RootElement.GetProperty("readerFontFamily").GetString());
        Assert.Equal(0, preferences.RootElement.GetProperty("readerParagraphSpacing").GetDouble());
        Assert.Equal(0, preferences.RootElement.GetProperty("readerProgressDisplay").GetInt32());
        Assert.Equal(1, preferences.RootElement.GetProperty("readerFlowMode").GetInt32());
        Assert.True(preferences.RootElement.GetProperty("readerTwoPageInLandscape").GetBoolean());
        Assert.True(preferences.RootElement.GetProperty("galleryMode").GetBoolean());
        Assert.True(preferences.RootElement.GetProperty("colorfulMode").GetBoolean());
        Assert.True(preferences.RootElement.GetProperty("showBookSyncStatus").GetBoolean());
        Assert.True(preferences.RootElement.GetProperty("showBookRating").GetBoolean());
    }

    [Theory]
    [InlineData(SyncProviderReadinessState.Ready, true, true)]
    [InlineData(SyncProviderReadinessState.Checking, false, false)]
    [InlineData(SyncProviderReadinessState.SignedOut, false, false)]
    [InlineData(SyncProviderReadinessState.Unavailable, false, false)]
    [InlineData(SyncProviderReadinessState.AccountChanged, false, true)]
    public void ICloudReadinessUsesNativeFieldNamesWithoutExposingAccountIdentity(
        SyncProviderReadinessState state, bool canSync, bool canSave)
    {
        using var document = JsonDocument.Parse(Serialize(new SyncProviderReadiness(state, "Fictional status message")));
        var root = document.RootElement;
        Assert.Equal((int)state, root.GetProperty("state").GetInt32());
        Assert.Equal(canSync, root.GetProperty("canSync").GetBoolean());
        Assert.Equal(canSave, root.GetProperty("canSaveEnabled").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("title").GetString()));
        Assert.False(root.TryGetProperty("accountIdentity", out _));
        Assert.False(root.TryGetProperty("directory", out _));
    }

    [Fact]
    public void ReaderMediaEventUsesSwiftFieldNames()
    {
        var media = new NativeReaderMedia(Guid.NewGuid(), "table", "测试书", "/tmp/table.png");
        using var document = JsonDocument.Parse(
            Serialize(Data(("type", "readerMedia"), ("media", media))));
        Assert.Equal("readerMedia", document.RootElement.GetProperty("type").GetString());
        var encoded = document.RootElement.GetProperty("media");
        Assert.Equal(media.Id.ToString(), encoded.GetProperty("id").GetString());
        Assert.Equal("table", encoded.GetProperty("kind").GetString());
        Assert.Equal("测试书", encoded.GetProperty("title").GetString());
        Assert.Equal("/tmp/table.png", encoded.GetProperty("path").GetString());

        var footnote = new NativeReaderFootnote(
            7, true, "图1–1", "file:///book/01.xhtml#__libzora-figref-fig-1-1",
            "▲ 图1–1 动物代谢率", false, true, new(10, 20, 40, 18, 390, 844), null,
            MediaKind: "image", MediaPath: "/tmp/chart.png");
        using var footnoteDoc = JsonDocument.Parse(
            Serialize(Data(("type", "readerFootnote"), ("footnote", footnote))));
        Assert.Equal("readerFootnote", footnoteDoc.RootElement.GetProperty("type").GetString());
        var encodedFootnote = footnoteDoc.RootElement.GetProperty("footnote");
        Assert.Equal("图1–1", encodedFootnote.GetProperty("title").GetString());
        Assert.Equal("image", encodedFootnote.GetProperty("mediaKind").GetString());
        Assert.Equal("/tmp/chart.png", encodedFootnote.GetProperty("mediaPath").GetString());
    }

    [Fact]
    public void MaterialLocationSurvivesTheSwiftJsonRoundTrip()
    {
        var location = new ReaderProgressRow(Guid.NewGuid(), Guid.NewGuid(), "OEBPS/chapter.xhtml", "note-3",
            2, 450, 32.5, 1, DateTimeOffset.UtcNow)
        {
            ContentPosition = new ReaderContentPosition { TextOffset = 719, ImageIndex = 2, PageIndex = 4, SliceFraction = 0.35 }
        };
        var material = new NativeMaterial(Guid.NewGuid().ToString(), location.BookId, "测试书", "bookmark",
            "正文", "", "第一章", location.UpdatedAt, location);
        using var document = JsonDocument.Parse(Serialize(new[] { material }));
        var encoded = document.RootElement[0].GetProperty("location");
        Assert.Equal(location.BookId.ToString(), encoded.GetProperty("bookId").GetString());
        var restored = encoded.Deserialize(IOSNativeJsonContext.Default.ReaderProgressRow);
        Assert.Equal(location, restored);
        Assert.Equal(719, restored!.ContentPosition!.TextOffset);
        // The list shows the short location; only exports use the full one.
        Assert.Equal("第一章", material.ExportLocation);
        var highlight = material with { LocationText = "2026/11/08", ExportLocation = location.ChapterPath };
        using var highlightDocument = JsonDocument.Parse(Serialize(new[] { highlight }));
        Assert.Equal("2026/11/08", highlightDocument.RootElement[0].GetProperty("locationText").GetString());
        Assert.False(highlightDocument.RootElement[0].TryGetProperty("exportLocation", out _));
    }

    [Fact]
    public void NativeSeriesAndImportChoicesSerializeWithOnlyGeneratedMetadata()
    {
        var book = Data(("id", Guid.NewGuid()), ("series", "Library Series"),
            ("seriesIndex", IOSNativeBookLibraryPolicy.FiniteSeriesIndex(double.PositiveInfinity)),
            ("fileTitles", new[] { "Library Series Volume 1", "Library Series Volume 1 PDF" }));
        var prompt = Data(("id", 1L), ("title", "Same title"), ("message", "Choose an import action"),
            ("confirm", "Keep Separate"), ("choices", new[]
            {
                Data(("id", "keepSeparate"), ("title", "Keep Separate"), ("cancel", false)),
                Data(("id", "skip"), ("title", "Skip"), ("cancel", true))
            }));
        using var document = JsonDocument.Parse(Serialize(Data(("books", new[] { book }), ("prompt", prompt))));
        var encoded = document.RootElement.GetProperty("books")[0];
        Assert.Equal(JsonValueKind.Null, encoded.GetProperty("seriesIndex").ValueKind);
        Assert.Equal("Library Series Volume 1", encoded.GetProperty("fileTitles")[0].GetString());
        var choices = document.RootElement.GetProperty("prompt").GetProperty("choices");
        Assert.Equal("keepSeparate", choices[0].GetProperty("id").GetString());
        Assert.True(choices[1].GetProperty("cancel").GetBoolean());
    }

    [Fact]
    public void SwiftSettingsFormsKeepMissingServiceDefaults()
    {
        const string sync = """{"provider":1,"enabled":false,"webDavEndpoint":"https://example.invalid/libzora","webDavUsername":"test","webDavPassword":"","prefix":"test"}""";
        using var syncDocument = JsonDocument.Parse(sync);
        var settings = Read(syncDocument.RootElement, new S3SyncSettings(), IOSNativeJsonContext.Default.S3SyncSettings);
        Assert.Equal(SyncProvider.WebDav, settings.Provider);
        Assert.False(settings.Enabled);
        Assert.Equal(new S3SyncSettings().TimeoutSeconds, settings.TimeoutSeconds);
        Assert.Equal(new S3SyncSettings().ConcurrentRequests, settings.ConcurrentRequests);

        const string preferences = """{"readerTheme":5,"readerFontScale":1.45,"readerParagraphIndent":true,"readerVerticalWriting":true}""";
        using var preferencesDocument = JsonDocument.Parse(preferences);
        var choice = Read(preferencesDocument.RootElement, new MobilePreferences(), IOSNativeJsonContext.Default.MobilePreferences);
        Assert.Equal(ReaderTheme.Ink, choice.ReaderTheme);
        Assert.True(choice.ReaderParagraphIndent);
        Assert.True(choice.ReaderHyphenation);
        Assert.True(choice.ReaderVerticalWriting);
        Assert.Equal(1.45, choice.ReaderFontScale);
        Assert.Equal(ReaderFontDefaults.DefaultFamily, choice.ReaderFontFamily);
        Assert.Equal(24, choice.ReaderBodyPadding);
        Assert.Equal(0, choice.ReaderParagraphSpacing);
        Assert.Equal(MobileReaderProgressDisplay.Pages, choice.ReaderProgressDisplay);
        Assert.False(choice.GalleryMode);
        Assert.False(choice.ColorfulMode);
        Assert.False(choice.ShowBookSyncStatus);
        Assert.False(choice.ShowBookRating);

        using var spacingDocument = JsonDocument.Parse("""{"readerParagraphSpacing":0.5,"galleryMode":true}""");
        var spaced = Read(spacingDocument.RootElement, choice, IOSNativeJsonContext.Default.MobilePreferences);
        Assert.Equal(0.5, spaced.ReaderParagraphSpacing);
        Assert.True(spaced.GalleryMode);
        Assert.Equal(choice.ReaderLineHeight, spaced.ReaderLineHeight);

        using var progressDocument = JsonDocument.Parse("""{"readerProgressDisplay":3}""");
        var timed = Read(progressDocument.RootElement, spaced, IOSNativeJsonContext.Default.MobilePreferences);
        Assert.Equal(MobileReaderProgressDisplay.BookTimeRemaining, timed.ReaderProgressDisplay);
        Assert.Equal(spaced.ReaderParagraphSpacing, timed.ReaderParagraphSpacing);
        Assert.True(timed.GalleryMode);

        using var offDocument = JsonDocument.Parse("""{"readerProgressDisplay":4}""");
        var hidden = Read(offDocument.RootElement, timed, IOSNativeJsonContext.Default.MobilePreferences);
        Assert.Equal(MobileReaderProgressDisplay.Off, hidden.ReaderProgressDisplay);
        Assert.Equal(hidden.ReaderProgressDisplay, MobilePreferences.NormalizeProgressDisplay(hidden.ReaderProgressDisplay));
        Assert.Equal(timed.ReaderParagraphSpacing, hidden.ReaderParagraphSpacing);
        Assert.True(hidden.GalleryMode);
        using var encoded = JsonDocument.Parse(Serialize(hidden));
        Assert.Equal(4, encoded.RootElement.GetProperty("readerProgressDisplay").GetInt32());
    }

    [Theory]
    [InlineData(0, ReaderCacheMode.Smart)]
    [InlineData(1, ReaderCacheMode.Compact)]
    [InlineData(2, ReaderCacheMode.Performance)]
    [InlineData(-1, ReaderCacheMode.Smart)]
    [InlineData(99, ReaderCacheMode.Smart)]
    public void ReaderCacheModeRoundTripsThroughNativeEditsAndLocalStore(int raw, ReaderCacheMode expected)
    {
        var root = Directory.CreateTempSubdirectory("libzora-cache-preferences-");
        try
        {
            var paths = new AppPaths(root.FullName);
            var file = Path.Combine(paths.Root, "mobile-preferences.json");
            File.WriteAllText(file, """{"PrecacheOnImport":false,"ReaderFontScale":1.45}""");
            var store = new MobilePreferencesStore(paths);
            store.Load();
            Assert.Equal(ReaderCacheMode.Smart, store.Current.ReaderCacheMode);

            using var edit = JsonDocument.Parse($$"""{"readerCacheMode":{{raw}}}""");
            store.UpdateAndSave(current => Read(edit.RootElement, current, IOSNativeJsonContext.Default.MobilePreferences));
            using var encoded = JsonDocument.Parse(Serialize(store.Current));
            Assert.Equal((int)expected, encoded.RootElement.GetProperty("readerCacheMode").GetInt32());
            var restored = new MobilePreferencesStore(paths);
            restored.Load();
            Assert.Equal(expected, restored.Current.ReaderCacheMode);
            Assert.False(restored.Current.PrecacheOnImport);
            Assert.Equal(1.45, restored.Current.ReaderFontScale);

            File.WriteAllText(file, $$"""{"ReaderCacheMode":{{raw}},"PrecacheOnImport":false}""");
            restored.Load();
            Assert.Equal(expected, restored.Current.ReaderCacheMode);
            Assert.False(restored.Current.PrecacheOnImport);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void SpacingPresetOnlyUpdatesFollowingMetricsEvenWhenAnOverrideMatchedThePreviousPreset()
    {
        var initial = new MobilePreferences { ReaderParagraphSpacing = 0.5, ReaderAvoidWidowsAndOrphans = true }.ResolveReaderSpacing();
        Assert.Equal(1, initial.ReaderSpacingPreset);
        Assert.False(initial.ReaderAvoidWidowsAndOrphans);
        using var manual = JsonDocument.Parse("""
            {"readerLineHeightManual":true,"readerBodyPaddingManual":true,"readerBodyPadding":36,
             "readerAvoidWidowsAndOrphans":true}
            """);
        var pinned = Read(manual.RootElement, initial, IOSNativeJsonContext.Default.MobilePreferences).ResolveReaderSpacing();
        using var compact = JsonDocument.Parse("""{"readerSpacingPreset":0}""");
        var next = Read(compact.RootElement, pinned, IOSNativeJsonContext.Default.MobilePreferences).ResolveReaderSpacing();
        Assert.Equal((1.75, 0.0, 36.0), (next.ReaderLineHeight, next.ReaderParagraphSpacing, next.ReaderBodyPadding));
        Assert.True(next.ReaderAvoidWidowsAndOrphans);
        var reloaded = JsonSerializer.Deserialize<MobilePreferences>(JsonSerializer.Serialize(next))!.ResolveReaderSpacing();
        Assert.Equal(next, reloaded);
        var loose = (reloaded with { ReaderSpacingPreset = 2, ReaderLineHeightManual = false, ReaderParagraphSpacingManual = true }).ResolveReaderSpacing();
        Assert.Equal((2.1, 0.0, 36.0), (loose.ReaderLineHeight, loose.ReaderParagraphSpacing, loose.ReaderBodyPadding));
        var reset = (loose with { ReaderSpacingPreset = 1, ReaderBodyPaddingManual = false, ReaderParagraphSpacingManual = false }).ResolveReaderSpacing();
        Assert.Equal((1.75, 0.5, 24.0), (reset.ReaderLineHeight, reset.ReaderParagraphSpacing, reset.ReaderBodyPadding));
    }

    [Fact]
    public void LegacyNonPresetSpacingRetainsIndependentManualValues()
    {
        var legacy = new MobilePreferences { ReaderLineHeight = 2.1, ReaderParagraphSpacing = 0.5, ReaderBodyPadding = 24 };
        var value = legacy.ResolveReaderSpacing();
        Assert.Equal(1, value.ReaderSpacingPreset);
        Assert.True(value.ReaderLineHeightManual);
        Assert.False(value.ReaderParagraphSpacingManual);
        Assert.False(value.ReaderBodyPaddingManual);
        Assert.Equal(2.1, (value with { ReaderSpacingPreset = 0 }).ResolveReaderSpacing().ReaderLineHeight);
    }

    [Fact]
    public void AdvancedReadingOptionsSurviveUnrelatedEditsAndReload()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var paths = new AppPaths(root.FullName);
            var store = new MobilePreferencesStore(paths);
            var file = Guid.NewGuid();
            var manga = new MobileMangaBookSettings { Enabled = true, FitMode = 2, Contrast = 125, Zoom = 2 };
            var before = new MobilePreferences().WithMangaSettings(file, manga);
            using var edits = JsonDocument.Parse("""
                {"readerAutomaticDirection":false,"readerAutomaticIndent":false,"readerParagraphIndent":false,
                 "readerTypographyMode":1,"readerLineHeight":1.5,"readerParagraphSpacing":1,"readerBodyPadding":24,
                 "readerTwoPageInLandscape":false,"readerPageAnimation":4,"readerProgressDisplay":4,
                 "readerLatinFontFamily":"system:Georgia","pdfDisplayMode":2,"pdfAutoCrop":true}
                """);
            var changed = Read(edits.RootElement, before, IOSNativeJsonContext.Default.MobilePreferences);
            store.UpdateAndSave(_ => changed);
            store.UpdateAndSave(p => p with { ReaderFontScale = 1.25 });
            var restored = new MobilePreferencesStore(paths);
            restored.Load();
            var value = restored.Current;
            Assert.False(value.ReaderAutomaticDirection);
            Assert.False(value.ReaderAutomaticIndent);
            Assert.False(value.ReaderParagraphIndent);
            Assert.False(value.ReaderTwoPageInLandscape);
            Assert.Equal(ReaderTypographyMode.Original, value.ReaderTypographyMode);
            Assert.Equal((1.5, 1.0, 24.0), (value.ReaderLineHeight, value.ReaderParagraphSpacing, value.ReaderBodyPadding));
            Assert.Equal(MobileReaderProgressDisplay.Off, value.ReaderProgressDisplay);
            Assert.Equal(MobilePageAnimation.Curl, value.ReaderPageAnimation);
            Assert.Equal("system:Georgia", value.ReaderLatinFontFamily);
            Assert.Equal(2, value.PdfDisplayMode);
            Assert.True(value.PdfAutoCrop);
            Assert.True(value.TryGetMangaSettings(file, out var saved));
            Assert.Equal(manga, saved);
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(MobileReaderProgressDisplay.Pages)]
    [InlineData(MobileReaderProgressDisplay.Chapters)]
    [InlineData(MobileReaderProgressDisplay.BookTimeRemaining)]
    [InlineData(MobileReaderProgressDisplay.Off)]
    public void ProgressDisplaySurvivesRestartWithoutChangingOtherPreferences(MobileReaderProgressDisplay display)
    {
        var root = Path.Combine(Path.GetTempPath(), "libzora-progress-preferences", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppPaths(root);
            var store = new MobilePreferencesStore(paths);
            store.Update(value => value with { ReaderProgressDisplay = display, ReaderFontScale = 1.45, ReaderVerticalWriting = true });
            var restored = new MobilePreferencesStore(paths);
            restored.Load();
            Assert.Equal(display, restored.Current.ReaderProgressDisplay);
            Assert.Equal(1.45, restored.Current.ReaderFontScale);
            Assert.True(restored.Current.ReaderVerticalWriting);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(36)]
    public void FooterOffReclaimsTheBottomMarginWithoutChangingOtherLayoutSettings(double padding)
    {
        var preferences = new MobilePreferences { ReaderBodyPadding = padding, ReaderFontScale = 1.45 };
        var build = typeof(ReaderPage).GetMethod("BuildLayout",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        ReaderLayoutSettings Layout(MobilePreferences value) =>
            (ReaderLayoutSettings)build.Invoke(null, [value])!;
        var visible = Layout(preferences);
        var hidden = Layout(preferences with { ReaderProgressDisplay = MobileReaderProgressDisplay.Off });
        Assert.True(visible.NaturalLatinTypography);
        Assert.True(hidden.NaturalLatinTypography);
        Assert.Null(visible.BodyBottomPadding);
        Assert.Equal(8d, hidden.BodyBottomPadding);
        Assert.Equal(padding, hidden.BodyPadding);
        Assert.Equal(visible with { BodyBottomPadding = 8 }, hidden);
        Assert.Equal(visible, Layout(preferences));
    }

    [Fact]
    public void RetiredChapterTimeDisplayUpgradesToWholeBookWithoutResettingSettings()
    {
        var root = Path.Combine(Path.GetTempPath(), "libzora-progress-preferences", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppPaths(root);
            File.WriteAllText(Path.Combine(root, "mobile-preferences.json"),
                """{"ReaderProgressDisplay":2,"ReaderFontScale":1.45,"ReaderVerticalWriting":true}""");
            var store = new MobilePreferencesStore(paths);
            store.Load();
            Assert.Equal(MobileReaderProgressDisplay.BookTimeRemaining, store.Current.ReaderProgressDisplay);
            Assert.Equal(1.45, store.Current.ReaderFontScale);
            Assert.True(store.Current.ReaderVerticalWriting);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void UnknownProgressDisplayFallsBackToPagesWithoutResettingSettings()
    {
        var root = Path.Combine(Path.GetTempPath(), "libzora-progress-preferences", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppPaths(root);
            File.WriteAllText(Path.Combine(root, "mobile-preferences.json"),
                """{"ReaderProgressDisplay":999,"ReaderFontScale":1.45,"ReaderVerticalWriting":true}""");
            var store = new MobilePreferencesStore(paths);
            store.Load();
            Assert.Equal(MobileReaderProgressDisplay.Pages, store.Current.ReaderProgressDisplay);
            Assert.Equal(1.45, store.Current.ReaderFontScale);
            Assert.True(store.Current.ReaderVerticalWriting);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ReadingDashboardReplyPreservesWordCountAndFractionalSpeed()
    {
        var dashboard = new ReadingDashboard(0, 0, 0, 0, 0, 0, [], [])
            { TotalWords = 3_000_123_400L, AverageWordsPerMinute = 312.5 };
        using var reply = JsonDocument.Parse(Serialize(Data(("dashboard", dashboard))));
        var payload = reply.RootElement.GetProperty("dashboard");
        Assert.Equal(dashboard.TotalWords, payload.GetProperty("totalWords").GetInt64());
        Assert.Equal(dashboard.AverageWordsPerMinute, payload.GetProperty("averageWordsPerMinute").GetDouble());
    }

    [Fact]
    public void FeatureRepliesSerializeWithOnlyGeneratedMetadata()
    {
        var now = DateTimeOffset.UtcNow;
        var bookId = Guid.NewGuid();
        var dashboard = new ReadingDashboard(1, 0, 120, 25, 0, 0,
            [new ReadingDashboardBook(bookId, Guid.NewGuid(), 25, 120, now) { Title = "测试书", IsInLibrary = true }],
            [new ReadingDashboardDay(new DateOnly(2026, 11, 7), 120)]);
        object[] replies =
        [
            Data(("books", new object[] { Data(("id", bookId), ("progress", 25.0), ("collectionIds", new Guid[] { Guid.NewGuid() }), ("updatedAt", now)) }),
                ("collections", new[] { Data(("id", Guid.NewGuid()), ("count", 1), ("automatic", false)) }), ("preferences", new MobilePreferences())),
            Data(("dashboard", dashboard), ("medals", ReadingMedalCatalog.Build(dashboard).ToArray()), ("streak", 1)),
            new AccountStatus("http://127.0.0.1:5088", new AccountUser(bookId, "offline_fixture_reader"), now.AddDays(30)),
            Data(("period", 2), ("today", "2026-11-08"), ("buckets", new ReadingPeriodBucket[]
                { new(new(2026, 11, 1), new(2026, 11, 30), 120) })),
            new BookCollection { Id = Guid.NewGuid(), Name = "测试收藏夹" },
            new NativeReaderTocItem[] { new(0, "第一章", 0, true) },
            new NativeReaderSearchItem[] { new(0, "第一章", "匹配的原文") },
            new AiConnectionSettings(), new KindleEmailSettings(),
            Data(("settings", new TtsSettings()), ("voices", new TtsVoiceInfo[] { new("voice", "中文", "zh-CN") })),
            new DictionaryDefinition[] { new("dictionary", "测试词典", "dict.json", 1, now) },
            new DictionaryEntry[] { new("word", "释义", "测试词典") },
            new DictionaryHtmlPalette("#ffffff", "#1c1c1c", "#767676", "#f5f5f5", "#efefef"),
            new WikipediaArticle[] { new("量子纠缠", "量子力学中的一种现象。",
                new Uri("https://zh.wikipedia.org/wiki/%E9%87%8F%E5%AD%90%E7%BA%A0%E7%BC%A0"), "zh") },
            Array.Empty<WikipediaArticle>(),
            Data(("chapterCount", 1), ("detectedEncoding", "Utf8"),
                ("chapters", new TxtChapterPreviewItem[] { new(1, 1, "第一章", false, 20) }), ("hasNextPage", false))
        ];
        foreach (var reply in replies)
        {
            // The context has no reflection fallback. An unregistered runtime
            // type would throw here, as it would when a native control loads it.
            using var document = JsonDocument.Parse(Serialize(Data(("ok", true), ("result", reply))));
            Assert.True(document.RootElement.GetProperty("ok").GetBoolean());
            Assert.NotEqual(JsonValueKind.Null, document.RootElement.GetProperty("result").ValueKind);
        }
    }

    [Fact]
    public void LibraryFilterOptionsAndIdsUseTheGeneratedNativeWireContract()
    {
        var id = Guid.NewGuid();
        var options = new LibraryFilterOptions(["作者甲", "作者乙"], ["文学"], ["EPUB", "PDF"], ["小说"]);
        using var document = JsonDocument.Parse(Serialize(Data(("options", options), ("ids", new[] { id }))));
        var encoded = document.RootElement.GetProperty("options");
        Assert.Equal("作者甲", encoded.GetProperty("authors")[0].GetString());
        Assert.Equal("文学", encoded.GetProperty("tags")[0].GetString());
        Assert.Equal("PDF", encoded.GetProperty("formats")[1].GetString());
        Assert.Equal("小说", encoded.GetProperty("categories")[0].GetString());
        Assert.Equal(id.ToString(), document.RootElement.GetProperty("ids")[0].GetString());
    }

    [Fact]
    public void ReadingMedalWireContractIncludesDesktopArtworkAndProgress()
    {
        var medals = new[] { new ReadingMedal("测试勋章", "测试条件", 1, 4, "M3,5 L12,20") };
        using var document = JsonDocument.Parse(Serialize(medals));
        var medal = document.RootElement[0];
        Assert.Equal("M3,5 L12,20", medal.GetProperty("icon").GetString());
        Assert.Equal(0.25, medal.GetProperty("fraction").GetDouble());
        Assert.False(medal.GetProperty("isUnlocked").GetBoolean());
    }

    [Fact]
    public void MembershipAndDevicesUseTheGeneratedNativeWireContract()
    {
        var user = Guid.NewGuid(); var device = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        var member = new AccountMembership(user, AccountRegion.International, "lifetime", true, null, 6, 1, 1,
            128, 1024, 64, 2048, 1024, 256, 4096, null);
        var status = new DeviceFeatureStatus(member, [new(device, "Fictional native device", "iOS", "active", now, now)], device);
        using var document = JsonDocument.Parse(Serialize(MembershipSnapshot(status, now)));
        Assert.Equal(0L, document.RootElement.GetProperty("syncUntil").GetInt64());
        var end = now.AddDays(MemberEntitlements.TrialDays);
        var trial = status with { Membership = member with { Tier = "trial", TrialClaimed = true,
            TrialClaimedAt = now, TrialExpiresAt = end, EntitlementExpiresAt = end } };
        using var active = JsonDocument.Parse(Serialize(MembershipSnapshot(trial, now)));
        Assert.Equal(end.ToUnixTimeMilliseconds(), active.RootElement.GetProperty("syncUntil").GetInt64());
        Assert.Null(MembershipSnapshot(trial, end)["syncUntil"]);
        Assert.Null(MembershipSnapshot(trial with { Devices = [] }, now)["syncUntil"]);
        Assert.Equal(1, document.RootElement.GetProperty("membership").GetProperty("region").GetInt32());
        Assert.Equal(6, document.RootElement.GetProperty("membership").GetProperty("deviceLimit").GetInt32());
        Assert.True(document.RootElement.GetProperty("isCurrentDeviceActive").GetBoolean());
        Assert.True(document.RootElement.GetProperty("canUseFeatures").GetBoolean());
        var restored = document.RootElement.Deserialize(IOSNativeJsonContext.Default.DeviceFeatureStatus)!;
        Assert.Equal(device, restored.CurrentDeviceId); Assert.Equal(user, restored.Membership.AccountId);
        Assert.Null(typeof(AccountMembership).Assembly.GetType("Libzora.Core.ActivationCodeRedemption"));
        Assert.False(restored.CanUseAccountCloudSync);
    }

    [Fact]
    public void NativeBridgeDoesNotRegisterFeedbackOrPurchaseDtos()
    {
        Assert.Null(typeof(IOSNativeJsonContext).Assembly.GetType("Libzora.iOSHead.NativeFeedbackRequest"));
        Assert.Null(typeof(IOSNativeJsonContext).GetProperty("FeedbackReceipt"));
        Assert.Null(typeof(IOSNativeJsonContext).GetProperty("MembershipProductArray"));
        Assert.Null(typeof(IOSNativeJsonContext).GetProperty("PurchaseOrder"));
        Assert.Null(typeof(IOSNativeJsonContext).GetProperty("PurchaseOrderArray"));
        // Local log validation remains useful for explicit local exports, not uploads.
        Assert.Null(FeedbackValidation.ValidateSoftwareLog("Libzora software log\nERROR reader.open"));
        Assert.NotNull(FeedbackValidation.ValidateSoftwareLog("bad\0log"));
    }

    [Fact]
    public void ReaderFontCatalogUsesStableKeysAndPinnedFiles()
    {
        Assert.Equal(4, ReaderFontCatalog.Entries.Count);
        Assert.Equal(
            ReaderFontCatalog.Entries.Count,
            ReaderFontCatalog.Entries.Select(entry => entry.Id).Distinct().Count());
        var entry = ReaderFontCatalog.Find("lxgw-wenkai-lite");
        Assert.NotNull(entry);
        Assert.Equal("LXGWWenKaiLite-Regular.ttf", entry.FileName);
        Assert.Null(ReaderFontCatalog.Find("../../etc/passwd"));
        Assert.All(ReaderFontCatalog.Entries, font =>
        {
            Assert.Matches("^[a-z0-9-]+$", font.Id);
            Assert.Matches("^[a-f0-9]{64}$", font.Sha256);
            Assert.InRange(font.Bytes, 1, 32 * 1024 * 1024);
            Assert.StartsWith("licenses/", font.LicenseFile);
        });
    }

    [Fact]
    public void ReaderFontRegistryResolvesOnlyExistingFiles()
    {
        var directory = Path.Combine(Path.GetTempPath(), "libzora-reader-font-registry", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "font.ttf");
            File.WriteAllText(path, "not a real font");
            ReaderFontRegistry.Replace([("catalog:test", path)]);
            Assert.True(ReaderFontRegistry.TryResolve("catalog:test", out var resolved));
            Assert.Equal(path, resolved);

            File.Delete(path);
            Assert.False(ReaderFontRegistry.TryResolve("catalog:test", out _));
            ReaderFontRegistry.Replace([]);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void HighlightStyleAndColorPreferencesNormalizeInvalidValues()
    {
        Assert.Equal("solid", MobilePreferences.NormalizeReaderHighlightStyle(null));
        Assert.Equal("marker", MobilePreferences.NormalizeReaderHighlightStyle("  MARKER "));
        Assert.Equal("wavy", MobilePreferences.NormalizeReaderHighlightStyle("wavy"));
        Assert.Equal("solid", MobilePreferences.NormalizeReaderHighlightStyle("unknown"));
        Assert.Equal("#000000", MobilePreferences.NormalizeReaderHighlightColor(null));
        Assert.Equal("#FFD54F", MobilePreferences.NormalizeReaderHighlightColor(" #ffd54f "));
        Assert.Equal("#000000", MobilePreferences.NormalizeReaderHighlightColor("yellow"));

        var preferences = Read(
            JsonDocument.Parse("""{"ReaderHighlightStyle":"marker","ReaderHighlightColor":"#64B5F6"}""").RootElement,
            new MobilePreferences(),
            IOSNativeJsonContext.Default.MobilePreferences);
        Assert.True(new MobilePreferences().StackBookSeries);
        Assert.Equal("marker", preferences.ReaderHighlightStyle);
        Assert.Equal("#64B5F6", preferences.ReaderHighlightColor);
    }

    [Fact]
    public void UiFontPreferenceRoundTripsAndNormalizesInvalidValues()
    {
        Assert.Equal(AppUiFont.KingHwaOldSong, new MobilePreferences().UiFont);

        var serialized = Serialize(new MobilePreferences { UiFont = AppUiFont.SystemDefault });
        using var document = JsonDocument.Parse(serialized);
        Assert.Equal((int)AppUiFont.SystemDefault, document.RootElement.GetProperty("uiFont").GetInt32());

        var restored = Read(
            document.RootElement,
            new MobilePreferences(),
            IOSNativeJsonContext.Default.MobilePreferences);
        Assert.Equal(AppUiFont.SystemDefault, restored.UiFont);

        var root = Path.Combine(Path.GetTempPath(), "libzora-mobile-uifont-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppPaths(root);
            var store = new MobilePreferencesStore(paths);
            store.UpdateAndSave(p => p with { UiFont = AppUiFont.SystemDefault });

            var reloaded = new MobilePreferencesStore(paths);
            reloaded.Load();
            Assert.Equal(AppUiFont.SystemDefault, reloaded.Current.UiFont);

            File.WriteAllText(Path.Combine(root, "mobile-preferences.json"), """{"UiFont":999,"ReaderPageAnimation":2,"ReaderFlowMode":9}""");
            var normalized = new MobilePreferencesStore(paths);
            normalized.Load();
            Assert.Equal(AppUiFont.KingHwaOldSong, normalized.Current.UiFont);
            Assert.Equal(MobilePageAnimation.Push, normalized.Current.ReaderPageAnimation);
            Assert.Equal(1, normalized.Current.ReaderFlowMode);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AiContractsSerializeWithSourceGeneratedContext()
    {
        var sources = new[]
        {
            new Libzora.iOSHead.NativeAiSource("S1", "第一章", "原文内容", false, 2, 120, 0)
        };
        var resultJson = Serialize(new Libzora.iOSHead.NativeAiResult("回答 [S1]", "思考过程", "全书关键词检索 · 1 个原文片段", sources));
        using var resultDoc = JsonDocument.Parse(resultJson);
        Assert.Equal("回答 [S1]", resultDoc.RootElement.GetProperty("text").GetString());
        Assert.Equal("思考过程", resultDoc.RootElement.GetProperty("reasoning").GetString());
        Assert.Equal("S1", resultDoc.RootElement.GetProperty("sources")[0].GetProperty("id").GetString());

        var eventJson = Serialize(Data(
            ("type", "aiText"),
            ("sessionId", "s1"),
            ("text", "partial"),
            ("reasoning", "step"),
            ("status", "retrieving"),
            ("sources", sources)));
        using var eventDoc = JsonDocument.Parse(eventJson);
        Assert.Equal("aiText", eventDoc.RootElement.GetProperty("type").GetString());
        Assert.Equal(2, eventDoc.RootElement.GetProperty("sources")[0].GetProperty("chapterIndex").GetInt32());

        var infoJson = Serialize(new Libzora.iOSHead.NativeAiInfo(true, "deepseek", "deepseek-chat"));
        using var infoDoc = JsonDocument.Parse(infoJson);
        Assert.True(infoDoc.RootElement.GetProperty("configured").GetBoolean());
        Assert.Equal("deepseek", infoDoc.RootElement.GetProperty("provider").GetString());
    }

    [Fact]
    public void BookReflectionContractsSerializeWithSourceGeneratedContext()
    {
        var now = DateTimeOffset.UtcNow;
        var bookId = Guid.NewGuid();
        var reflection = new Libzora.iOSHead.NativeBookReflection(
            bookId,
            "# 感悟\n\n**核心句**",
            "# 感悟\n\n**核心句**",
            "感悟\n\n核心句",
            now.AddMinutes(-10),
            now,
            true);
        using var reflectionDoc = JsonDocument.Parse(Serialize(reflection));
        Assert.Equal(bookId.ToString(), reflectionDoc.RootElement.GetProperty("bookId").GetString());
        Assert.True(reflectionDoc.RootElement.GetProperty("hasContent").GetBoolean());
        Assert.Equal("感悟\n\n核心句", reflectionDoc.RootElement.GetProperty("previewText").GetString());

        var citations = new[]
        {
            new Libzora.iOSHead.NativeReflectionCitation(
                Guid.NewGuid(),
                bookId,
                "测试书",
                "第一章",
                "被选中的句子",
                "我的批注",
                now,
                "被选中的句子")
        };
        using var citationDoc = JsonDocument.Parse(Serialize(citations));
        Assert.Equal("测试书", citationDoc.RootElement[0].GetProperty("bookTitle").GetString());
        Assert.Equal("被选中的句子", citationDoc.RootElement[0].GetProperty("displayText").GetString());

        var material = new Libzora.iOSHead.NativeMaterial(
            $"reflection:{bookId:D}",
            bookId,
            "测试书",
            "reflection",
            string.Empty,
            "# 感悟",
            "2026/11/23",
            now,
            new ReaderProgressRow(bookId, Guid.Empty, string.Empty, null, 0, 0, 0, 1, now))
        {
            ExportLocation = "书籍级"
        };
        using var materialDoc = JsonDocument.Parse(Serialize(new[] { material }));
        Assert.Equal("reflection", materialDoc.RootElement[0].GetProperty("kind").GetString());
        Assert.Equal($"reflection:{bookId:D}", materialDoc.RootElement[0].GetProperty("id").GetString());
    }
}

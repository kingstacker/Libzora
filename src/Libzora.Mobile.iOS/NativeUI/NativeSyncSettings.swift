import SwiftUI
import UIKit

struct NativeSyncSettings: View {
    @ObservedObject var store: NativeStore
    @State private var form = SyncForm()
    @State private var personalProviders: [NativeSyncProviderOption] = []
    @State private var official: NativeOfficialCloudStorageObservation?
    @State private var officialScope: NativeAccountScope?
    @State private var officialLoading = false
    @State private var officialFailed = false
    @State private var officialAccess: NativeSyncAccess?
    @AppStorage("libzora.sync.showLog") private var showSyncLog = false
    private var selectedOfficial: Bool { form.providerKind == .officialCloud }
    private var managed: Bool { form.providerKind?.usesManagedSwitch == true }
    private var currentScope: NativeAccountScope? { selectedOfficial ? officialScope : verifiedScope }

    init(store: NativeStore) {
        self.store = store
        guard let scope = store.account?.scope,
              let cached = store.syncSettingsCache,
              cached.matches(scope: scope, syncAccessRevision: store.syncAccessRevision,
                             accountDevicesRevision: store.accountDevicesRevision),
              !cached.officialFailed else { return }
        let value = cached.snapshot
        let personal = value.providers ?? []
        let access = value.access?.active() == true ? value.access : nil
        let allowed = access != nil && store.account?.requiresDataRestart == false
        var initial = NativeSyncSettingsCache.initialForm(
            from: value, scope: scope, personalProviders: personal,
            requiresDataRestart: store.account?.requiresDataRestart == true,
            accountRegion: store.account?.region,
            internationalAvailable: store.isAccountAvailable(for: scope.region))
        if cached.official?.value.syncOffered != true && initial.providerKind == .officialCloud {
            initial = value.settings
        }
        _form = State(initialValue: initial)
        _personalProviders = State(initialValue: personal)
        _savedForm = State(initialValue: value.settings)
        _formLoaded = State(initialValue: true)
        _hasLocalKey = State(initialValue: value.hasKey)
        _savedEnabled = State(initialValue: value.enabled)
        _suspended = State(initialValue: value.suspended == true)
        _sessionGeneration = State(initialValue: value.sessionGeneration)
        _hasAuthorizedDraft = State(initialValue: allowed)
        _verifiedScope = State(initialValue: allowed ? scope : nil)
        _verifiedAccess = State(initialValue: allowed ? access : nil)
        _draftScope = State(initialValue: scope)
        _accessMessage = State(initialValue: allowed ? "" : value.summary)
        _summary = State(initialValue: value.summary)
        _official = State(initialValue: cached.official)
        _officialScope = State(initialValue: cached.officialAccess?.active() == true ? scope : nil)
        _officialAccess = State(initialValue: cached.officialAccess)
        _officialFailed = State(initialValue: cached.officialFailed)
        _loading = State(initialValue: false)
    }

    private var isInternational: Bool {
        guard let account = store.account else { return false }
        return !account.requiresDataRestart && account.region == NativeOfficialCloudStorage.internationalRegion
            && store.isAccountAvailable(for: account.region) && account.scope != nil && account.scope == draftScope
    }

    private var selectedName: String {
        if !formLoaded { return L("正在加载…") }
        if selectedOfficial && isInternational { return L("官方云同步") }
        return providers.first { $0.id == form.selectedProviderID }?.displayName ?? ""
    }

    private var providers: [NativeSyncProviderOption] {
        guard isInternational, official?.value.syncOffered == true else { return personalProviders }
        return [NativeSyncProviderOption(provider: NativeSyncProviderKind.officialCloud.rawValue,
            displayName: L("官方云同步"), providerId: NativeSyncProviderKind.officialCloud.bridgeID)] + personalProviders
    }
    @State private var pickingProvider = false
    @State private var returningFromProviderPicker = false
    @State private var savedForm: SyncForm?
    @State private var connectionDrafts: [String: ConnectionDraft] = [:]

    private struct ConnectionDraft {
        let prefix: String
        let skipTlsVerify: Bool
        let enabled: Bool
        let downloadBookFiles: Bool
    }
    @State private var formLoaded = false
    @State private var hasLocalKey = false
    @State private var showingBackup = false
    private struct SaveOutcome: Decodable { let requiresKeySetup: Bool? }
    @State private var savedEnabled = false
    @State private var suspended = false
    @State private var sessionGeneration: Int64?
    @State private var hasAuthorizedDraft = false
    @State private var verifiedScope: NativeAccountScope?
    @State private var verifiedAccess: NativeSyncAccess?
    @State private var draftScope: NativeAccountScope?
    @State private var accessMessage = ""
    @State private var accessRevision = 0
    @State private var summary = ""
    @State private var status = ""
    @State private var busy = false
    @State private var loading = true
    @State private var advanced = false
    @State private var actionTask: Task<Void, Never>?
    @State private var pendingAccessRefresh = false
    @State private var iCloudReadiness = NativeSyncReadiness()
    @State private var iCloudCheckedScope: NativeAccountScope?
    @State private var iCloudChecking = false
    @State private var readinessTask: Task<Void, Never>?
    @State private var readinessRevision = 0

    private var currentRun: NativeSyncRun? {
        guard let run = store.syncRun, run.scope == store.account?.scope,
              run.running || run.paused || !run.message.isEmpty,
              !formLoaded || run.providerID == form.selectedProviderID
                  || (accountBlocked && run.providerID == savedForm?.selectedProviderID) else { return nil }
        return run
    }

    var body: some View {
        NativeForm {
            Section {
                NavigationLink(isActive: $pickingProvider) {
                    NativeSyncProviderOptionPage(
                        providers: providers,
                        selectedID: Binding(
                            get: { form.selectedProviderID },
                            set: { id in selectEditor(id) }
                        )
                    )
                } label: {
                    NativeSettingsRow(
                        title: L("同步方式"),
                        value: selectedName,
                        chevron: false, verticalPadding: 2, preservesFullValue: true
                    )
                }
                .disabled(providers.isEmpty)
                .accessibilityLabel(L("同步方式"))
                .accessibilityValue(selectedName)
                .accessibilityIdentifier("sync.provider")
            }

            if isInternational && officialFailed {
                Section {
                    Button { reloadAccess(checkCloud: true) } label: {
                        NativeSettingsRow(title: L("重新检查官方云同步"), chevron: false, verticalPadding: 2)
                    }.accessibilityIdentifier("sync.official.retry")
                }
            }
            if loading || (selectedOfficial && officialLoading && officialAccess?.active() != true) {
                Section {
                    ProgressView(L("正在检查同步状态…"))
                        .accessibilityIdentifier("sync.checking")
                }
            }
            if accountBlocked && !loading && !(selectedOfficial && officialLoading) {
                Section {
                    if !selectedOfficial || !isInternational {
                        Text(accessMessage.isEmpty ? L("需要试用会员或永久会员。") : accessMessage)
                            .accessibilityIdentifier("sync.access")
                    } else if official?.value.syncOffered == false && official?.value.state == .available {
                        Text(L("官方云同步暂不可用，请稍后重试。"))
                    } else if official?.value.state == .available && !officialLoading {
                        Button { reloadAccess(checkCloud: true) } label: {
                            NativeSettingsRow(title: L("重新验证同步权限"), chevron: false, verticalPadding: 2)
                        }.accessibilityIdentifier("sync.official.verify")
                    }
                    if store.account?.isLoggedIn != true {
                        NavigationLink { NativeAccountPage(store: store) } label: {
                            NativeSettingsRow(title: L("登录"), chevron: false, verticalPadding: 2)
                        }.accessibilityIdentifier("sync.login")
                    }
                    // A failed/unavailable grant check must not rewrite the
                    // displayed saved switch to off. It stays read-only until
                    // authorization succeeds, without implying a transfer grant.
                    Toggle(L("启用同步"), isOn: .constant(savedEnabled && savedForm?.selectedProviderID == form.selectedProviderID))
                        .disabled(true).accessibilityIdentifier("sync.enable")
                    if savedEnabled {
                        Button(L("关闭同步")) { perform("disable") }.accessibilityIdentifier("sync.disable")
                    }
                }
            }
            if !accountBlocked && form.providerKind == nil {
                Section {
                    Text(L("当前平台不支持此同步方式。"))
                    Toggle(L("启用同步"), isOn: .constant(false)).disabled(true)
                        .accessibilityIdentifier("sync.enable")
                    if savedEnabled {
                        Button(L("关闭同步")) { perform("disable") }.accessibilityIdentifier("sync.disable")
                    }
                }
            }
            if !accountBlocked && form.providerKind != nil {
                if !selectedOfficial && !managed { personalConnectionSections }
                Section {
                    Toggle(suspended && savedForm?.selectedProviderID == form.selectedProviderID ? L("恢复同步") : L("启用同步"), isOn: Binding(
                        get: { !accountBlocked && form.enabled },
                        set: { next in
                            if managed {
                                if next { saveManaged(\.enabled, true) }
                                else { perform("disable") }
                            } else if next { verifyEnable() }
                            else { form.enabled = false }
                        }
                    )).tint(NativeTheme.systemSwitchTint)
                        .accessibilityIdentifier("sync.enable")
                        .disabled(!form.enabled && transferBlocked)
                    if !managed || form.enabled {
                        Toggle(L("自动同步"), isOn: preference(\.automaticSyncEnabled))
                            .tint(NativeTheme.systemSwitchTint)
                            .disabled(!hasLocalKey || (form.providerKind == .iCloud && !iCloudReadiness.canSync))
                        Toggle(L("同步时下载书籍文件"), isOn: preference(\.downloadBookFilesOnSync))
                            .tint(NativeTheme.systemSwitchTint)
                            .disabled(form.providerKind == .iCloud && transferBlocked)
                            .accessibilityIdentifier("sync.downloadFiles")
                        Toggle(L("显示同步日志"), isOn: $showSyncLog)
                            .tint(NativeTheme.systemSwitchTint)
                            .accessibilityIdentifier("sync.showLog")
                    }
                    if savedEnabled && savedForm?.selectedProviderID != form.selectedProviderID {
                        Button(L("关闭同步")) { perform("disable") }.accessibilityIdentifier("sync.disable")
                    }
                    if !hasLocalKey {
                        Button { showingBackup = true } label: {
                            NativeSettingsRow(title: L("备份与恢复"), verticalPadding: 2)
                        }.accessibilityIdentifier("sync.backup")
                    }
                } footer: {
                    if !hasLocalKey {
                        Text(L("请先在「备份与恢复」设置同步密钥。"))
                            .accessibilityIdentifier("sync.keyRequired")
                    }
                }
                if !selectedOfficial && form.providerKind == .iCloud {
                    iCloudReadinessSection
                }
                let showSummary = !summary.isEmpty && (savedEnabled || suspended)
                    && savedForm?.selectedProviderID == form.selectedProviderID
                    && (!selectedOfficial || officialScope != nil)
                let showActionSection = form.providerKind?.allowsConnectionFile == true
                    || canRun || !managed || busy || showSummary || !status.isEmpty || currentRun != nil
                if showActionSection {
                    Section {
                        if form.providerKind?.allowsConnectionFile == true {
                            Button(L("测试连接")) { perform("test") }
                                .disabled(transferBlocked).accessibilityIdentifier("sync.test")
                            Menu {
                                Button(L("导入连接参数")) { perform("import") }
                                Button(L("导出连接参数")) { perform("export") }
                            } label: {
                                NativeSettingsRow(title: L("连接参数"), verticalPadding: 2)
                            }.accessibilityIdentifier("sync.connectionFile")
                        }
                        if canRun {
                            Button { perform("run") } label: {
                                NativeSettingsRow(title: currentRun?.paused == true ? L("继续同步") : L("立即同步"),
                                    chevron: false, verticalPadding: 2)
                            }.disabled(transferBlocked).accessibilityIdentifier("sync.run")
                        }
                        if selectedOfficial && savedEnabled {
                            NavigationLink { NativeCloudHistory(store: store) } label: {
                                NativeSettingsRow(title: L("历史快照"), chevron: false, verticalPadding: 2)
                            }.disabled(transferBlocked).accessibilityIdentifier("sync.history")
                        }
                        if !managed {
                            Button { perform("save") } label: {
                                HStack {
                                    Spacer()
                                    Text(L("保存")).font(NativeTheme.font().weight(.semibold))
                                        .foregroundStyle(busy || loading || saveBlocked ? NativeTheme.muted : Color(uiColor: .systemBlue))
                                    Spacer()
                                }.frame(minHeight: 26).contentShape(Rectangle())
                            }.disabled(saveBlocked)
                                .accessibilityIdentifier("sync.save")
                        }
                    } footer: {
                        VStack(alignment: .leading, spacing: 6) {
                            if busy { ProgressView().controlSize(.small) }
                            if let run = currentRun, status.isEmpty {
                                syncRunDetails(run)
                            } else if showSummary {
                                footerCaption(summary)
                            }
                            if !status.isEmpty {
                                Text(status)
                                    .font(NativeTheme.font(12, relativeTo: .caption))
                                    .foregroundStyle(store.isColorfulModeActive ? NativeTheme.secondaryOnColorful : NativeTheme.secondary)
                                    .textSelection(.enabled)
                                    .accessibilityIdentifier("sync.status")
                            }
                        }
                    }
                }
                if showSyncLog {
                    NativeSyncHistorySection(entries: currentSyncHistory)
                }
            }
            if let run = currentRun, accountBlocked || form.providerKind == nil {
                Section {
                    syncRunDetails(run)
                }
            }
        }.disabled(busy || loading)
            .background {
                // Keep the route alive when leaving this page invalidates
                // cloud presentation state and hides the member controls.
                NavigationLink(isActive: $showingBackup) {
                    NativeBackupPage(store: store)
                } label: { EmptyView() }.hidden()
            }
            .nativePageBar(title: L("同步"))
            .task(id: store.account?.scope) { await load() }
            .task(id: verifiedAccess) {
                guard let access = verifiedAccess, await access.reachedDeadline(),
                      !Task.isCancelled, verifiedAccess == access else { return }
                verifiedScope = nil
                readinessTask?.cancel()
                reloadAccessOrDefer()
            }
            .task(id: officialAccess) {
                guard let access = officialAccess, await access.reachedDeadline(),
                      !Task.isCancelled, officialAccess == access else { return }
                // Expire locally; never poll a server just for an open form.
                officialScope = nil
                officialAccess = nil
            }
            .onAppear {
                if returningFromProviderPicker {
                    returningFromProviderPicker = false
                    return
                }
                if formLoaded && verifiedScope == nil && officialScope == nil { reloadAccess() }
            }
            .onChange(of: showingBackup) { showing in
                if !showing && formLoaded { reloadAccess() }
            }
            .onChange(of: store.accountDevicesRevision) { _ in
                store.syncSettingsCache = nil
                reloadAccess(checkCloud: true)
            }
            .onChange(of: store.syncAccessRevision) { _ in
                store.syncSettingsCache = nil
                officialScope = nil
                verifiedScope = nil
                reloadAccessOrDefer(checkCloud: true)
            }
            .onChange(of: busy) { isBusy in
                if !isBusy && pendingAccessRefresh {
                    pendingAccessRefresh = false
                    reloadAccess(checkCloud: store.syncSettingsCache == nil)
                }
            }
            .onChange(of: store.syncRun?.running) { running in
                if running == false { reloadAccessOrDefer() }
            }
            .onChange(of: form.selectedProviderID) { _ in refreshICloudReadiness() }
            .onReceive(NotificationCenter.default.publisher(for: UIApplication.didBecomeActiveNotification)) { _ in
                if !busy && verifiedScope == nil && officialScope == nil { reloadAccess() }
            }
            .onDisappear {
                if pickingProvider {
                    returningFromProviderPicker = true
                    return
                }
                if formLoaded, let scope = draftScope, scope == store.account?.scope,
                   !form.selectedProviderID.isEmpty {
                    NativeSyncDraftStore.saveSelection(from: form, for: scope)
                }
                returningFromProviderPicker = false
                actionTask?.cancel(); readinessTask?.cancel(); readinessRevision += 1
                iCloudChecking = false; iCloudCheckedScope = nil
                accessRevision += 1
            }
    }

    private var currentSyncHistory: [NativeSyncHistoryEntry] {
        guard let scope = store.account?.scope else { return [] }
        return store.syncHistory.filter { $0.scope == scope }
    }

    private func syncRunDetails(_ run: NativeSyncRun) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            if run.running {
                if let total = run.totalFiles, total > 0 {
                    let progressValue = min(Double(total), Double(run.completedFiles) + run.currentFileProgress)
                    ProgressView(value: progressValue, total: Double(total))
                        .accessibilityLabel(L("同步进度"))
                    let countText = String(format: L("已处理 %lld / %lld 个文件"),
                                           Int64(run.completedFiles), Int64(total))
                    if let speedText = formattedUploadSpeed(run.uploadBytesPerSecond) {
                        footerCaption("\(countText) · \(speedText)")
                            .monospacedDigit()
                            .accessibilityIdentifier("sync.progress")
                    } else {
                        footerCaption(countText)
                    }
                } else {
                    ProgressView().controlSize(.small)
                        .accessibilityLabel(L("同步进度"))
                    if let speedText = formattedUploadSpeed(run.uploadBytesPerSecond) {
                        footerCaption(speedText)
                            .monospacedDigit()
                            .accessibilityIdentifier("sync.progress")
                    }
                }
            }
            if !run.message.isEmpty {
                footerCaption(run.message)
                    .textSelection(.enabled)
                    .accessibilityIdentifier("sync.status")
            }
            if !run.running, !run.missingBookIDs.isEmpty {
                let missing = run.missingBooks(in: store.library)
                if !missing.isEmpty {
                    DisclosureGroup(L("查看缺失文件的书籍（{0}）", missing.count)) {
                        ForEach(missing) { book in
                            Text(verbatim: book.title).font(NativeTheme.font(13)).textSelection(.enabled)
                                .frame(maxWidth: .infinity, alignment: .leading)
                        }
                    }
                    .font(NativeTheme.font(13))
                    .accessibilityIdentifier("sync.missingBooks")
                }
            }
        }
    }

    private func formattedUploadSpeed(_ bytesPerSecond: Int64?) -> String? {
        guard let bytesPerSecond, bytesPerSecond >= 0 else { return nil }
        return NativeOfficialCloudStorage.formatBytes(bytesPerSecond, locale: NativeLocalization.locale) + "/s"
    }

    @ViewBuilder private var personalConnectionSections: some View {
        Section {
            if form.providerKind == .webDAV {
                field(L("服务地址"), text: $form.webDavEndpoint, id: "sync.webdav.endpoint")
                field(L("用户名"), text: $form.webDavUsername, id: "sync.webdav.username")
                secret(L("密码"), text: $form.webDavPassword, id: "sync.webdav.password")
            } else if form.providerKind == .s3 {
                field(L("Endpoint（AWS 可留空）"), text: $form.endpoint, id: "sync.s3.endpoint")
                field("Bucket", text: $form.bucket, id: "sync.s3.bucket")
                field("Region", text: $form.region, id: "sync.s3.region")
                field("Access Key", text: $form.accessKey, id: "sync.s3.accessKey")
                secret("Secret Key", text: $form.secretKey, id: "sync.s3.secretKey")
            }
            NativeInlineTextField(title: L("目录前缀"), text: $form.prefix, identifier: "sync.prefix")
                .textInputAutocapitalization(.never).disableAutocorrection(true)
        } header: {
            Text(L("连接信息"))
        }
        if form.providerKind?.allowsConnectionFile == true {
            Section {
                DisclosureGroup(L("高级选项"), isExpanded: $advanced) {
                    if form.providerKind == .s3 {
                        Toggle(L("使用 Path-style 地址（多数 S3 兼容服务需要）"), isOn: $form.pathStyle)
                            .tint(NativeTheme.systemSwitchTint).accessibilityIdentifier("sync.s3.pathStyle")
                    }
                    Toggle(L("跳过 TLS 验证"), isOn: $form.skipTlsVerify)
                        .tint(NativeTheme.systemSwitchTint).accessibilityIdentifier("sync.tls")
                }.accessibilityIdentifier("sync.advanced")
            }
        }
    }

    @ViewBuilder private var iCloudReadinessSection: some View {
        Section {
            VStack(alignment: .leading, spacing: 8) {
                Label(iCloudReadiness.title, systemImage: iCloudReadiness.canSync ? "checkmark.icloud" : "icloud")
                    .font(NativeTheme.font()).accessibilityIdentifier("sync.icloud.info")
                if let message = iCloudReadiness.message, !iCloudReadiness.canSync {
                    footerCaption(message)
                }
                if !iCloudReadiness.canSync && iCloudReadiness.state != 1 {
                    Button(L("重新检查")) { refreshICloudReadiness(recheck: true) }
                        .font(NativeTheme.font(13)).accessibilityIdentifier("sync.icloud.recheck")
                }
            }
        } footer: {
            VStack(alignment: .leading, spacing: 4) {
                footerCaption(L("请在各设备上使用相同的 Apple 账户、Libzora 账号、区域和同步密钥。开启后会立即同步。"))
                footerCaption(L("数据占用你的 iCloud 存储空间，其他设备可能需要稍等片刻才能收到更新。"))
            }
        }
    }

    private func footerCaption(_ text: String) -> some View {
        Text(text)
            .font(NativeTheme.font(12, relativeTo: .caption))
            .foregroundStyle(store.isColorfulModeActive ? NativeTheme.secondaryOnColorful : NativeTheme.secondary)
    }
    private func field(_ title: String, text: Binding<String>, id: String) -> some View {
        NativeInlineTextField(title: title, text: text, identifier: id).textInputAutocapitalization(.never).disableAutocorrection(true)
    }
    private func secret(_ title: String, text: Binding<String>, id: String) -> some View {
        NativeInlineTextField(title: title, text: text, secure: true, identifier: id).textInputAutocapitalization(.never).disableAutocorrection(true)
    }
    // A saved connection may always be switched off, even if the account is gone.
    // A running transfer must still verify its own device and provider grant.
    private var accountBlocked: Bool {
        guard let account = store.account, let scope = currentScope, scope == account.scope,
              !account.requiresDataRestart, store.isAccountAvailable(for: account.region) else { return true }
        if selectedOfficial { return !isInternational || officialAccess?.active() != true }
        return verifiedAccess?.active() != true
    }

    private var saveBlocked: Bool {
        accountBlocked || (form.enabled && transferBlocked)
    }

    private var transferBlocked: Bool {
        accountBlocked || !hasLocalKey || store.syncRun?.running == true
            || (form.providerKind == .iCloud && !iCloudReadiness.canSync)
    }

    private var canRun: Bool {
        NativeSyncProviderKind.canRun(savedEnabled: savedEnabled, draftEnabled: form.enabled, draftMatchesSaved: form == savedForm)
    }

    private func selectEditor(_ id: String) {
        guard !busy, id != form.selectedProviderID else { return }
        if savedForm?.providerKind == .officialCloud, let saved = savedForm,
           id == saved.selectedProviderID {
            chooseProvider(id)
            form = saved
            return
        }
        guard savedForm?.providerKind == .officialCloud, let scope = verifiedScope, scope == store.account?.scope,
              verifiedAccess?.active() == true, id == "s3" || id == "webdav" else { chooseProvider(id); return }
        // Dormant provider secrets are never included in the official page
        // payload. Request only this editor's data, locally, after selection.
        busy = true
        actionTask = Task { @MainActor in
            defer { busy = false }
            do {
                let args = scope.bridgeArguments.merging(["personalEditor": id]) { _, value in value }
                let draft: SyncForm = try await store.request("settings.sync.get", args)
                guard !Task.isCancelled, scope == verifiedScope, scope == store.account?.scope,
                      draft.selectedProviderID == id, draft.providerKind?.allowsConnectionFile == true else { return }
                chooseProvider(id)
                form = draft
            } catch {
                if !Task.isCancelled, scope == store.account?.scope { status = error.localizedDescription }
            }
        }
    }

    private func chooseProvider(_ id: String) {
        guard form.selectedProviderID != id, let choice = providers.first(where: { $0.id == id }) else { return }
        connectionDrafts[form.selectedProviderID] = ConnectionDraft(prefix: form.prefix, skipTlsVerify: form.skipTlsVerify,
            enabled: form.enabled, downloadBookFiles: form.downloadBookFilesOnSync)
        form.provider = choice.provider
        form.providerId = id
        let selected = connectionDrafts[id]
        form.prefix = selected?.prefix ?? "libzora"
        form.skipTlsVerify = selected?.skipTlsVerify ?? false
        if selectedOfficial || selected != nil {
            form.downloadBookFilesOnSync = selected?.downloadBookFiles ?? false
        }
        // A different provider never inherits an enabled saved connection.
        if managed {
            if form.providerKind == .iCloud && iCloudCheckedScope != verifiedScope {
                iCloudReadiness = NativeSyncReadiness()
            }
            form.enabled = savedEnabled && savedForm?.selectedProviderID == id && savedForm?.enabled == true
        } else {
            form.enabled = selected?.enabled ?? false
        }
        advanced = false
        status = ""
        if let scope = draftScope ?? store.account?.scope, scope == store.account?.scope {
            NativeSyncDraftStore.saveSelection(from: form, for: scope)
        }
    }

    private func refreshICloudReadiness(recheck: Bool = false) {
        guard formLoaded, !accountBlocked, let scope = verifiedScope, form.providerKind == .iCloud else { return }
        if !recheck && (iCloudCheckedScope == scope || iCloudChecking) { return }
        readinessTask?.cancel()
        readinessRevision += 1
        let revision = readinessRevision
        let snapshot = form
        iCloudChecking = true
        if recheck || iCloudCheckedScope != scope {
            iCloudReadiness = NativeSyncReadiness()
        }
        readinessTask = Task { @MainActor in
            defer { if readinessRevision == revision { iCloudChecking = false } }
            do {
                let checked: NativeSyncReadiness = try await store.request("settings.sync.readiness",
                    scope.bridgeArguments.merging(["settings": try snapshot.connectionArguments(), "recheck": recheck]) { _, next in next })
                guard !Task.isCancelled, readinessRevision == revision, form.providerKind == .iCloud else { return }
                iCloudReadiness = checked
                iCloudCheckedScope = scope
            } catch {
                guard !Task.isCancelled, readinessRevision == revision, form.providerKind == .iCloud else { return }
                iCloudReadiness = NativeSyncReadiness(state: 3, title: L("iCloud 暂不可用"),
                    message: error.localizedDescription)
                iCloudCheckedScope = scope
            }
        }
    }

    private func reloadAccessOrDefer(checkCloud: Bool = false) {
        if busy { pendingAccessRefresh = true }
        else { reloadAccess(checkCloud: checkCloud) }
    }

    private func reloadAccess(checkCloud: Bool = false) {
        guard !busy else { return }
        if checkCloud { store.syncSettingsCache = nil }
        actionTask?.cancel()
        actionTask = Task { await load(checkCloud: checkCloud) }
    }

    private func load(checkCloud: Bool = false, refreshForm: Bool = false) async {
        accessRevision += 1
        let revision = accessRevision
        let incomingScope = store.account?.scope
        let cached = !checkCloud ? store.syncSettingsCache.flatMap {
            $0.matches(scope: incomingScope, syncAccessRevision: store.syncAccessRevision,
                       accountDevicesRevision: store.accountDevicesRevision) && !$0.officialFailed ? $0 : nil
        } : nil
        let sameScopeRefresh = formLoaded && incomingScope != nil && incomingScope == draftScope
        let hasValidCachedOfficial = cached != nil && (cached?.snapshot.officialCandidate != true || cached?.official != nil)
        // No checked grant is not the same as a disabled connection. Retain
        // the saved draft and show a neutral loading state until the check ends.
        if !hasValidCachedOfficial && (!sameScopeRefresh || (selectedOfficial && officialAccess?.active() != true)) { loading = true }
        if !sameScopeRefresh && cached == nil {
            official = nil
            officialScope = nil
            officialAccess = nil
            officialLoading = false
            officialFailed = false
            verifiedScope = nil
            verifiedAccess = nil
            iCloudCheckedScope = nil
            iCloudChecking = false
            accessMessage = ""
            loading = true
        }
        defer { if accessRevision == revision { loading = false } }
        do {
            if cached == nil { try await store.reloadAccount() }
            let scope = store.account?.scope
            let value: SyncFormSnapshot = try await store.request("settings.sync.get")
            guard !Task.isCancelled, accessRevision == revision, store.account?.scope == scope,
                  store.account?.sessionGeneration == value.sessionGeneration else { return }
            summary = value.summary
            sessionGeneration = value.sessionGeneration
            hasLocalKey = value.hasKey
            if savedEnabled && !value.enabled { form.enabled = false }
            savedEnabled = value.enabled
            suspended = value.suspended == true
            personalProviders = value.providers ?? []
            savedForm = value.settings
            let access = value.access?.active() == true ? value.access : nil
            let allowed = scope != nil && access != nil && store.account?.requiresDataRestart == false
            let keepLiveForm = NativeSyncProviderKind.shouldKeepLiveForm(
                refreshForm: refreshForm,
                sameScopeRefresh: sameScopeRefresh,
                allowed: allowed,
                hasAuthorizedDraft: hasAuthorizedDraft,
                selectedOfficial: selectedOfficial,
                officialActive: officialAccess?.active() == true)
            if !keepLiveForm {
                connectionDrafts.removeAll()
                form = NativeSyncSettingsCache.initialForm(
                    from: value, scope: scope, personalProviders: personalProviders,
                    requiresDataRestart: store.account?.requiresDataRestart == true,
                    accountRegion: store.account?.region,
                    internationalAvailable: scope.map { store.isAccountAvailable(for: $0.region) } == true)
            }
            formLoaded = true
            hasAuthorizedDraft = allowed
            draftScope = scope
            if allowed {
                verifiedAccess = access
                verifiedScope = scope
                accessMessage = ""
                refreshICloudReadiness()
            } else {
                verifiedAccess = nil
                verifiedScope = nil
                accessMessage = value.summary
            }
            guard let scope, isInternational, value.officialCandidate == true else {
                official = nil
                officialScope = nil
                officialAccess = nil
                officialFailed = false
                if form.providerKind == .officialCloud {
                    form = value.settings
                    if allowed { refreshICloudReadiness() }
                }
                if let scope {
                    store.syncSettingsCache = NativeSyncSettingsCache(
                        scope: scope, syncAccessRevision: store.syncAccessRevision,
                        accountDevicesRevision: store.accountDevicesRevision,
                        snapshot: value, official: nil, officialAccess: nil, officialFailed: false)
                }
                return
            }
            if let cached, cached.scope == scope, let cachedOfficial = cached.official, !checkCloud {
                official = cachedOfficial
                officialFailed = cached.officialFailed
                officialAccess = cached.officialAccess
                officialScope = cached.officialAccess?.active() == true ? scope : nil
                if cachedOfficial.value.syncOffered != true && form.providerKind == .officialCloud {
                    form = value.settings
                    if allowed { refreshICloudReadiness() }
                }
                store.syncSettingsCache = NativeSyncSettingsCache(
                    scope: scope, syncAccessRevision: store.syncAccessRevision,
                    accountDevicesRevision: store.accountDevicesRevision,
                    snapshot: value, official: cachedOfficial, officialAccess: cached.officialAccess,
                    officialFailed: cached.officialFailed)
                return
            }
            guard checkCloud || store.canRefreshAutomatically else { officialFailed = true; return }
            officialLoading = true
            defer { if accessRevision == revision { officialLoading = false } }
            do {
                let snapshot: NativeOfficialCloudStorage = try await store.request("settings.sync.official", scope.bridgeArguments)
                guard !Task.isCancelled, accessRevision == revision, scope == store.account?.scope, isInternational else { return }
                let now = Date()
                let observation = NativeOfficialCloudStorageObservation(value: snapshot, receivedAt: now)
                official = observation
                officialFailed = snapshot.state == .unavailable
                if snapshot.syncOffered != true && form.providerKind == .officialCloud {
                    form = value.settings
                    if allowed { refreshICloudReadiness() }
                }
                let nextOfficialAccess = NativeSyncSettingsCache.sessionOfficialDeadline(for: snapshot, at: now).map { NativeSyncAccess(syncUntil: $0) }
                if let nextOfficialAccess {
                    officialAccess = nextOfficialAccess
                    officialScope = scope
                } else {
                    officialAccess = nil
                    officialScope = nil
                }
                if snapshot.syncOffered == true && !value.enabled && !value.settings.providerChosenByUser
                    && !value.settings.hasSavedPersonalConfiguration
                    && NativeSyncDraftStore.preferredProviderID(for: scope) == nil
                    && form == value.settings && !busy {
                    form.provider = NativeSyncProviderKind.officialCloud.rawValue
                    form.providerId = NativeSyncProviderKind.officialCloud.bridgeID
                    form.enabled = false
                }
                store.syncSettingsCache = NativeSyncSettingsCache(
                    scope: scope, syncAccessRevision: store.syncAccessRevision,
                    accountDevicesRevision: store.accountDevicesRevision,
                    snapshot: value, official: observation, officialAccess: nextOfficialAccess,
                    officialFailed: officialFailed)
            } catch {
                if !Task.isCancelled && accessRevision == revision { officialFailed = true }
            }
        } catch {
            if !Task.isCancelled && accessRevision == revision { accessMessage = error.localizedDescription }
        }
    }

    private func preference(_ key: WritableKeyPath<SyncForm, Bool>) -> Binding<Bool> {
        Binding(get: { form[keyPath: key] }, set: { value in
            if managed { saveManaged(key, value) }
            else { form[keyPath: key] = value }
        })
    }

    private func saveManaged(_ key: WritableKeyPath<SyncForm, Bool>, _ value: Bool) {
        guard managed, !transferBlocked, !busy else { return }
        // Do not mark the switch as on until the bridge validates the account,
        // reuses the local key and returns a persisted, enabled profile.
        var draft = form
        draft[keyPath: key] = value
        guard draft.enabled else { return }
        perform("save", managedDraft: draft)
    }

    private func verifyEnable() {
        guard !accountBlocked, hasLocalKey, let scope = verifiedScope else { return }
        busy = true
        actionTask = Task {
            defer { busy = false }
            do {
                let args = scope.bridgeArguments.merging(["settings": try form.connectionArguments()]) { _, next in next }
                let access: NativeSyncAccess = try await store.request("settings.sync.access", args)
                guard !Task.isCancelled, verifiedScope == scope, !accountBlocked else { return }
                form.enabled = access.active()
            } catch {
                if !Task.isCancelled && scope == verifiedScope {
                    verifiedScope = nil
                    accessMessage = error.localizedDescription
                }
            }
        }
    }
    private func perform(_ operation: String, managedDraft: SyncForm? = nil) {
        guard !busy else { return }
        let localDisable = operation == "disable"
        guard localDisable || !accountBlocked else { return }
        guard localDisable || form.providerKind != nil else { return }
        guard (operation != "run" && operation != "test") || !transferBlocked else { return }
        guard operation != "run" || canRun else { return }
        guard operation != "save" || !saveBlocked else { return }
        let scope = currentScope
        if operation == "run" {
            guard let scope else { return }
            status = ""
            store.startSync(providerID: form.selectedProviderID, scope: scope)
            return
        }
        let generation = sessionGeneration
        let runAfterSave = managedDraft?.enabled == true && !form.enabled
        busy = true
        status = operation == "test" ? L("正在测试连接…") : ""
        actionTask = Task {
            defer { busy = false }
            do {
                if localDisable {
                    guard savedEnabled, let generation, generation == store.account?.sessionGeneration else { return }
                    try await store.command("settings.sync.local", ["expectedSessionGeneration": generation])
                    guard !Task.isCancelled else { return }
                    let refreshCurrentForm = savedForm?.selectedProviderID == form.selectedProviderID
                    form.enabled = false
                    status = ""
                    await load(refreshForm: refreshCurrentForm)
                    store.showToast(L("已保存"), success: true)
                    return
                }
                guard let scope, scope == store.account?.scope, !Task.isCancelled else { return }
                let body = try (managedDraft ?? form).connectionArguments()
                let args = scope.bridgeArguments.merging(["settings": body]) { _, next in next }
                if operation == "import" {
                    let imported: SyncForm = try await store.request("settings.sync.import", args)
                    guard !Task.isCancelled, scope == store.account?.scope, !accountBlocked else { return }
                    if imported.selectedProviderID != form.selectedProviderID { chooseProvider(imported.selectedProviderID) }
                    form = imported
                    status = L("参数已导入，请检查后点击保存。同步加密密钥保持本机原值。")
                } else if operation == "test" {
                    let result: MessageResult = try await store.request("settings.sync.test", args)
                    guard !Task.isCancelled, scope == store.account?.scope else { return }
                    status = result.message + (result.warning.map { " " + $0 } ?? "")
                } else {
                    var requiresKeySetup = false
                    if operation == "save" {
                        let outcome: SaveOutcome = try await store.request("settings.sync.save", args)
                        requiresKeySetup = outcome.requiresKeySetup == true
                    } else { try await store.command("settings.sync.\(operation)", args) }
                    guard !Task.isCancelled, scope == store.account?.scope else { return }
                    if operation == "save" {
                        NativeSyncDraftStore.saveCommittedProvider((managedDraft ?? form).selectedProviderID, for: scope)
                        status = ""
                        hasAuthorizedDraft = false
                        let needsCloudCheck = managedDraft?.providerKind == .officialCloud && officialAccess?.active() != true
                        await load(checkCloud: needsCloudCheck, refreshForm: true)
                        if requiresKeySetup {
                            status = ""
                            showingBackup = true
                            return
                        }
                        if runAfterSave {
                            guard !Task.isCancelled, scope == currentScope, !accountBlocked,
                                  managed, managedDraft?.selectedProviderID == form.selectedProviderID, canRun else { return }
                            status = ""
                            store.startSync(providerID: form.selectedProviderID, scope: scope)
                        } else {
                            store.showToast(L("已保存"), success: true)
                            if store.preferences.showBookSyncStatus { try await store.refreshLibrary() }
                        }
                    }
                }
            } catch {
                guard !Task.isCancelled, localDisable || scope == store.account?.scope else { return }
                status = error.localizedDescription
                if managedDraft != nil { hasAuthorizedDraft = false }
                await load()
            }
        }
    }
}

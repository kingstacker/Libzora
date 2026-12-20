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
    private var selectedOfficial: Bool { form.providerKind == .officialCloud }
    private var managed: Bool { form.providerKind?.usesManagedSwitch == true }
    private var currentScope: NativeAccountScope? { selectedOfficial ? officialScope : verifiedScope }

    private var isInternational: Bool {
        guard let account = store.account else { return false }
        return !account.requiresDataRestart && account.region == NativeOfficialCloudStorage.internationalRegion
            && store.isAccountAvailable(for: account.region) && account.scope != nil && account.scope == draftScope
    }

    private var selectedName: String {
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
                    Button(L("重新检查官方云同步")) { reloadAccess(checkCloud: true) }
                        .accessibilityIdentifier("sync.official.retry")
                }
            }
            if accountBlocked && !loading {
                Section {
                    if !selectedOfficial || !isInternational {
                        Text(accessMessage.isEmpty ? L("需要试用会员或永久会员。") : accessMessage)
                            .accessibilityIdentifier("sync.access")
                    } else if official?.value.syncOffered == false && official?.value.state == .available {
                        Text(L("官方云同步暂不可用，请稍后重试。"))
                    } else if official?.value.state == .available && !officialLoading {
                        Button(L("重新验证同步权限")) { reloadAccess(checkCloud: true) }
                            .accessibilityIdentifier("sync.official.verify")
                    }
                    if store.account?.isLoggedIn != true {
                        NavigationLink { NativeAccountPage(store: store) } label: {
                            NativeSettingsRow(title: L("登录"), chevron: false, verticalPadding: 2)
                        }.accessibilityIdentifier("sync.login")
                    }
                    Toggle(L("启用同步"), isOn: .constant(false))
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
                    && (!selectedOfficial || verifiedScope != nil)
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
                            Button(currentRun?.paused == true ? L("继续同步") : L("立即同步")) { perform("run") }
                                .disabled(transferBlocked).accessibilityIdentifier("sync.run")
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
                if formLoaded && verifiedScope == nil { reloadAccess() }
            }
            .onChange(of: showingBackup) { showing in
                if !showing && formLoaded { reloadAccess() }
            }
            .onChange(of: store.accountDevicesRevision) { _ in reloadAccess() }
            .onChange(of: store.syncAccessRevision) { _ in
                officialScope = nil
                verifiedScope = nil
                reloadAccessOrDefer()
            }
            .onChange(of: busy) { isBusy in
                if !isBusy && pendingAccessRefresh {
                    pendingAccessRefresh = false
                    reloadAccess()
                }
            }
            .onChange(of: currentRun?.running) { running in
                if running == false { reloadAccessOrDefer() }
            }
            .onChange(of: form.selectedProviderID) { _ in refreshICloudReadiness() }
            .onReceive(NotificationCenter.default.publisher(for: UIApplication.didBecomeActiveNotification)) { _ in
                if !busy && verifiedScope == nil { reloadAccess() }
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
                accessRevision += 1; verifiedScope = nil; officialScope = nil; official = nil; officialAccess = nil
            }
    }

    private func syncRunDetails(_ run: NativeSyncRun) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            if run.running {
                if let total = run.totalFiles, total > 0 {
                    ProgressView(value: Double(run.completedFiles), total: Double(total))
                        .accessibilityLabel(L("同步进度"))
                    footerCaption(String(format: L("已处理 %lld / %lld 个文件"),
                                         Int64(run.completedFiles), Int64(total)))
                } else {
                    ProgressView().controlSize(.small)
                        .accessibilityLabel(L("同步进度"))
                }
            }
            if !run.message.isEmpty {
                footerCaption(run.message)
                    .textSelection(.enabled)
                    .accessibilityIdentifier("sync.status")
            }
        }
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

    private func reloadAccessOrDefer() {
        if busy { pendingAccessRefresh = true }
        else { reloadAccess() }
    }

    private func reloadAccess(checkCloud: Bool = false) {
        guard !busy else { return }
        actionTask?.cancel()
        actionTask = Task { await load(checkCloud: checkCloud) }
    }

    private func load(checkCloud: Bool = false) async {
        accessRevision += 1
        let revision = accessRevision
        let incomingScope = store.account?.scope
        let sameScopeRefresh = formLoaded && incomingScope != nil && incomingScope == draftScope
        if !sameScopeRefresh {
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
            try await store.reloadAccount()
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
            let keepLiveForm = sameScopeRefresh && ((allowed && hasAuthorizedDraft) || (selectedOfficial && officialAccess?.active() == true))
            if !keepLiveForm {
                var initial = value.settings
                connectionDrafts.removeAll()
                if let scope {
                    let preferred = NativeSyncDraftStore.preferredProviderID(for: scope)
                    let cachedDraft = NativeSyncDraftStore.draft(for: scope)
                    let canPreferOfficial = preferred == NativeSyncProviderKind.officialCloud.bridgeID
                        && value.officialCandidate == true
                        && store.account?.requiresDataRestart == false
                        && store.account?.region == NativeOfficialCloudStorage.internationalRegion
                        && store.isAccountAvailable(for: scope.region)
                    if canPreferOfficial {
                        initial.provider = NativeSyncProviderKind.officialCloud.rawValue
                        initial.providerId = NativeSyncProviderKind.officialCloud.bridgeID
                        initial.enabled = value.enabled && value.settings.selectedProviderID == NativeSyncProviderKind.officialCloud.bridgeID
                    } else if let preferred, preferred != initial.selectedProviderID,
                              let choice = personalProviders.first(where: { $0.id == preferred }) {
                        initial.provider = choice.provider
                        initial.providerId = choice.id
                        initial.enabled = value.enabled && value.settings.selectedProviderID == choice.id
                    }
                    if let cachedDraft, !initial.enabled {
                        NativeSyncDraftStore.apply(cachedDraft, to: &initial)
                    }
                }
                form = initial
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
            loading = false
            guard let scope, isInternational, value.officialCandidate == true else {
                official = nil
                officialScope = nil
                officialAccess = nil
                officialFailed = false
                if form.providerKind == .officialCloud {
                    form = value.settings
                    if allowed { refreshICloudReadiness() }
                }
                return
            }
            guard checkCloud || store.canRefreshAutomatically else { officialFailed = true; return }
            officialLoading = true
            defer { if accessRevision == revision { officialLoading = false } }
            do {
                let snapshot: NativeOfficialCloudStorage = try await store.request("settings.sync.official", scope.bridgeArguments)
                guard !Task.isCancelled, accessRevision == revision, scope == store.account?.scope, isInternational else { return }
                let now = Date()
                official = .init(value: snapshot, receivedAt: now)
                officialFailed = snapshot.state == .unavailable
                if snapshot.syncOffered != true && form.providerKind == .officialCloud {
                    form = value.settings
                    if allowed { refreshICloudReadiness() }
                }
                if let deadline = snapshot.syncDeadline(at: now, checkedAt: now) {
                    officialAccess = NativeSyncAccess(syncUntil: deadline)
                    officialScope = scope
                    // A cloud-only account cannot use the default iCloud editor.
                    // Preview its eligible option without enabling or saving it.
                    if !allowed && !value.enabled && !value.settings.providerChosenByUser
                        && form == value.settings && !busy {
                        chooseProvider(NativeSyncProviderKind.officialCloud.bridgeID)
                    }
                } else {
                    officialAccess = nil
                    officialScope = nil
                }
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
                    form.enabled = false
                    await load()
                    status = L("已保存")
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
                    try await store.command("settings.sync.\(operation)", args)
                    guard !Task.isCancelled, scope == store.account?.scope else { return }
                    if operation == "save" {
                        NativeSyncDraftStore.saveCommittedProvider((managedDraft ?? form).selectedProviderID, for: scope)
                        status = L("已保存")
                        hasAuthorizedDraft = false
                        await load(checkCloud: managedDraft?.providerKind == .officialCloud)
                        if runAfterSave {
                            guard !Task.isCancelled, scope == currentScope, !accountBlocked,
                                  managed, managedDraft?.selectedProviderID == form.selectedProviderID, canRun else { return }
                            status = ""
                            store.startSync(providerID: form.selectedProviderID, scope: scope)
                        } else if store.preferences.showBookSyncStatus { try await store.refreshLibrary() }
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

/// The offline backup form never receives a connection or a stored key.
struct NativeOfflineBackupKey: View {
    private struct Snapshot: Decodable {
        let hasKey: Bool
        let enabled: Bool
        let generation: Int64
    }

    @ObservedObject var store: NativeStore
    @State private var snapshot: Snapshot?
    @State private var key = ""
    @State private var confirmation = ""
    @State private var confirming = false
    @State private var busy = false
    @State private var status = ""

    var body: some View {
        Section {
            if let snapshot {
                if snapshot.enabled {
                    Button(L("关闭同步")) { update(snapshot.generation, key: nil) }
                        .accessibilityIdentifier("backup.local.disable")
                } else {
                    NativeInlineTextField(title: L("同步密钥（云同步与备份必填）"), text: $key, secure: true,
                                          identifier: "backup.local.key")
                        .textContentType(.oneTimeCode).textInputAutocapitalization(.never).disableAutocorrection(true)
                    NativeInlineTextField(title: L("再次输入同步密钥"), text: $confirmation, secure: true,
                                          identifier: "backup.local.confirm")
                        .textContentType(.oneTimeCode).textInputAutocapitalization(.never).disableAutocorrection(true)
                    Button(L("保存")) { confirming = true }
                        .disabled(!NativeSyncKeyConfirmation.matches(key: key, confirmation: confirmation))
                        .accessibilityIdentifier("backup.local.save")
                        .alert(L("确认同步密钥"), isPresented: $confirming) {
                            Button(L("取消"), role: .cancel) { }
                            Button(L("使用此密钥")) { update(snapshot.generation, key: key) }
                        } message: {
                            Text(L("同步密钥用于加密备份和云同步数据。请确认两次输入一致，并已妥善保存。密钥遗忘后无法找回，已有加密数据也无法恢复。"))
                        }
                }
            }
        } header: {
            Text(L("同步密钥（云同步与备份必填）"))
        } footer: {
            VStack(alignment: .leading, spacing: 4) {
                if let snapshot {
                    Text(snapshot.hasKey ? L("同步密钥已设置。") : L("未设置")).accessibilityIdentifier("backup.local.state")
                    if snapshot.enabled { Text(L("更改密钥前请先关闭同步。")) }
                }
                if !status.isEmpty { Text(status) }
            }
        }
        .disabled(busy)
        .task { await load() }
        .onDisappear { key = ""; confirmation = "" }
    }

    private func load() async {
        do { snapshot = try await store.request("settings.sync.local.get") }
        catch { snapshot = nil; status = error.localizedDescription }
    }

    private func update(_ generation: Int64, key: String?) {
        busy = true
        Task { @MainActor in
            defer { busy = false }
            do {
                var args: [String: Any] = ["expectedSessionGeneration": generation]
                if let key {
                    args["encryptionKey"] = key
                    args["encryptionKeyConfirmed"] = true
                }
                try await store.command("settings.sync.local", args)
                self.key = ""; confirmation = ""; status = L("已保存")
                await load()
            } catch { status = error.localizedDescription }
        }
    }
}

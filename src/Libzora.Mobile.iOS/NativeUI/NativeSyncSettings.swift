import SwiftUI
import UIKit

struct NativeSyncSettings: View {
    @ObservedObject var store: NativeStore
    @State private var form = SyncForm()
    @State private var providers: [NativeSyncProviderOption] = []
    @State private var savedForm: SyncForm?
    @State private var connectionDrafts: [String: ConnectionDraft] = [:]

    private struct ConnectionDraft {
        let prefix: String
        let skipTlsVerify: Bool
        let enabled: Bool
    }
    @State private var formLoaded = false
    @State private var hasLocalKey = false
    @State private var showingBackup = false
    @State private var savedEnabled = false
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
    @State private var readinessTask: Task<Void, Never>?
    @State private var readinessRevision = 0

    var body: some View {
        NativeForm {
            Section {
                Menu {
                    Picker(L("同步方式"), selection: Binding(
                        get: { form.selectedProviderID },
                        set: { id in chooseProvider(id) }
                    )) {
                        ForEach(providers) { provider in
                            Text(verbatim: provider.displayName).tag(provider.id)
                        }
                    }.pickerStyle(.inline).labelsHidden()
                } label: {
                    HStack(spacing: 8) {
                        NativeSettingsRow(
                            title: L("同步方式"),
                            value: providers.first { $0.id == form.selectedProviderID }?.displayName ?? "",
                            chevron: false, verticalPadding: 2, preservesFullValue: true
                        )
                        Image(systemName: "chevron.up.chevron.down")
                            .font(.system(size: 11, weight: .semibold))
                            .foregroundStyle(NativeTheme.muted)
                    }.contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .disabled(providers.isEmpty)
                .accessibilityLabel(L("同步方式"))
                .accessibilityValue(providers.first { $0.id == form.selectedProviderID }?.displayName ?? "")
                .accessibilityIdentifier("sync.provider")
            }

            if accountBlocked && !loading {
                Section {
                    Text(accessMessage.isEmpty ? L("需要 7 天试用会员或永久会员。") : accessMessage)
                        .accessibilityIdentifier("sync.access")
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
                providerSections
                Section {
                    Toggle(L("启用同步"), isOn: Binding(
                        get: { !accountBlocked && form.enabled },
                        set: { next in
                            if form.providerKind == .iCloud {
                                if next { saveICloud(\.enabled, true) }
                                else { perform("disable") }
                            } else if next { verifyEnable() }
                            else { form.enabled = false }
                        }
                    )).tint(NativeTheme.systemSwitchTint)
                        .accessibilityIdentifier("sync.enable")
                        .disabled(!form.enabled && transferBlocked)
                    if form.providerKind != .iCloud || form.enabled {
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
                        Button(L("立即同步")) { perform("run") }
                            .disabled(transferBlocked).accessibilityIdentifier("sync.run")
                    }
                    if form.providerKind != .iCloud {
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
                        if !summary.isEmpty && savedForm?.selectedProviderID == form.selectedProviderID { footerCaption(summary) }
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
        }.disabled(busy || loading)
            .background {
                // Keep the route alive when leaving this page invalidates
                // cloud presentation state and hides the member controls.
                NavigationLink(isActive: $showingBackup) {
                    NativeBackupPage(store: store)
                } label: { EmptyView() }.hidden()
            }
            .navigationTitle(L("同步")).navigationBarTitleDisplayMode(.inline).navigationBarHidden(false)
            .nativeBackButton()
            .task(id: store.account?.scope) { await load() }
            .task(id: verifiedAccess) {
                guard let access = verifiedAccess, await access.reachedDeadline(),
                      !Task.isCancelled, verifiedAccess == access else { return }
                verifiedScope = nil
                readinessTask?.cancel()
                reloadAccessOrDefer()
            }
            .onAppear { if formLoaded { reloadAccess() } }
            .onChange(of: store.accountDevicesRevision) { _ in reloadAccess() }
            .onChange(of: store.syncAccessRevision) { _ in
                verifiedScope = nil
                reloadAccessOrDefer()
            }
            .onChange(of: busy) { isBusy in
                if !isBusy && pendingAccessRefresh {
                    pendingAccessRefresh = false
                    reloadAccess()
                }
            }
            .onChange(of: store.syncStatus) { status = $0 }
            .onChange(of: form.selectedProviderID) { _ in refreshICloudReadiness() }
            .onReceive(NotificationCenter.default.publisher(for: UIApplication.didBecomeActiveNotification)) { _ in
                if !busy { reloadAccess() }
            }
            .onDisappear {
                actionTask?.cancel(); readinessTask?.cancel(); readinessRevision += 1
                accessRevision += 1; verifiedScope = nil
            }
    }

    @ViewBuilder private var providerSections: some View {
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
            } else if form.providerKind == .iCloud {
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
            }
            if form.providerKind != .iCloud {
                NativeInlineTextField(title: L("目录前缀"), text: $form.prefix, identifier: "sync.prefix")
                    .textInputAutocapitalization(.never).disableAutocorrection(true)
            }
        } header: {
            if form.providerKind != .iCloud { Text(L("连接信息")) }
        } footer: {
            if form.providerKind == .iCloud {
                VStack(alignment: .leading, spacing: 4) {
                    footerCaption(L("请在各设备上使用相同的 Apple 账户、Libzora 账号、区域和同步密钥。开启后会立即同步。"))
                    footerCaption(L("数据占用你的 iCloud 存储空间，其他设备可能需要稍等片刻才能收到更新。"))
                }
            }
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
        guard let account = store.account, let verifiedScope, verifiedAccess?.active() == true else { return true }
        return verifiedScope != account.scope || account.requiresDataRestart || !store.isAccountAvailable(for: account.region)
    }

    private var saveBlocked: Bool {
        accountBlocked || (form.enabled && transferBlocked)
    }

    private var transferBlocked: Bool {
        accountBlocked || !hasLocalKey || (form.providerKind == .iCloud && !iCloudReadiness.canSync)
    }

    private var canRun: Bool {
        NativeSyncProviderKind.canRun(savedEnabled: savedEnabled, draftEnabled: form.enabled, draftMatchesSaved: form == savedForm)
    }

    private func chooseProvider(_ id: String) {
        guard form.selectedProviderID != id, let choice = providers.first(where: { $0.id == id }) else { return }
        connectionDrafts[form.selectedProviderID] = ConnectionDraft(prefix: form.prefix, skipTlsVerify: form.skipTlsVerify, enabled: form.enabled)
        form.provider = choice.provider
        form.providerId = id
        let selected = connectionDrafts[id]
        form.prefix = selected?.prefix ?? "libzora"
        form.skipTlsVerify = selected?.skipTlsVerify ?? false
        // A different provider never inherits an enabled saved connection.
        if choice.provider == NativeSyncProviderKind.iCloud.rawValue {
            iCloudReadiness = NativeSyncReadiness()
            form.enabled = savedEnabled && savedForm?.providerKind == .iCloud && savedForm?.enabled == true
        } else {
            form.enabled = selected?.enabled ?? false
        }
        advanced = false
        status = ""
    }

    private func refreshICloudReadiness(recheck: Bool = false) {
        readinessTask?.cancel()
        readinessRevision += 1
        guard formLoaded, !accountBlocked, let scope = verifiedScope, form.providerKind == .iCloud else { return }
        let revision = readinessRevision
        let snapshot = form
        iCloudReadiness = NativeSyncReadiness()
        readinessTask = Task { @MainActor in
            do {
                let checked: NativeSyncReadiness = try await store.request("settings.sync.readiness",
                    scope.bridgeArguments.merging(["settings": try snapshot.connectionArguments(), "recheck": recheck]) { _, next in next })
                guard !Task.isCancelled, readinessRevision == revision, form.providerKind == .iCloud else { return }
                iCloudReadiness = checked
            } catch {
                guard !Task.isCancelled, readinessRevision == revision, form.providerKind == .iCloud else { return }
                iCloudReadiness = NativeSyncReadiness(state: 3, title: L("iCloud 暂不可用"),
                    message: error.localizedDescription)
            }
        }
    }

    private func reloadAccessOrDefer() {
        if busy { pendingAccessRefresh = true }
        else { reloadAccess() }
    }

    private func reloadAccess() {
        guard !busy else { return }
        actionTask?.cancel()
        actionTask = Task { await load() }
    }

    private func load() async {
        accessRevision += 1
        let revision = accessRevision
        verifiedScope = nil
        verifiedAccess = nil
        accessMessage = ""
        loading = true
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
            if let available = value.providers { providers = available }
            savedForm = value.settings
            let access = value.access?.active() == true ? value.access : nil
            let allowed = scope != nil && access != nil && store.account?.requiresDataRestart == false
            if !formLoaded || scope != draftScope || !allowed || !hasAuthorizedDraft {
                form = value.settings
                connectionDrafts.removeAll()
            }
            formLoaded = true
            hasAuthorizedDraft = allowed
            draftScope = scope
            guard allowed, let scope else { accessMessage = value.summary; return }
            verifiedAccess = access
            verifiedScope = scope
            refreshICloudReadiness()
        } catch {
            if !Task.isCancelled && accessRevision == revision { accessMessage = error.localizedDescription }
        }
    }

    private func preference(_ key: WritableKeyPath<SyncForm, Bool>) -> Binding<Bool> {
        Binding(get: { form[keyPath: key] }, set: { value in
            if form.providerKind == .iCloud { saveICloud(key, value) }
            else { form[keyPath: key] = value }
        })
    }

    private func saveICloud(_ key: WritableKeyPath<SyncForm, Bool>, _ value: Bool) {
        guard form.providerKind == .iCloud, !transferBlocked, !busy else { return }
        // Do not mark the switch as on until the bridge validates the account,
        // reuses the local key and returns a persisted, enabled profile.
        var draft = form
        draft[keyPath: key] = value
        guard draft.enabled else { return }
        perform("save", iCloudDraft: draft)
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
    private func perform(_ operation: String, iCloudDraft: SyncForm? = nil) {
        guard !busy else { return }
        let localDisable = operation == "disable"
        guard localDisable || !accountBlocked else { return }
        guard localDisable || form.providerKind != nil else { return }
        guard (operation != "run" && operation != "test") || !transferBlocked else { return }
        guard operation != "run" || canRun else { return }
        guard operation != "save" || !saveBlocked else { return }
        let scope = verifiedScope
        let generation = sessionGeneration
        let runAfterSave = iCloudDraft?.enabled == true && !form.enabled
        busy = true
        status = operation == "run" ? L("正在同步…") : operation == "test" ? L("正在测试连接…") : ""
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
                let body: [String: Any] = operation == "run"
                    ? ["providerId": form.selectedProviderID]
                    : ["settings": try (iCloudDraft ?? form).connectionArguments()]
                let args = scope.bridgeArguments.merging(body) { _, next in next }
                if operation == "import" {
                    let imported: SyncForm = try await store.request("settings.sync.import", args)
                    guard !Task.isCancelled, scope == store.account?.scope, !accountBlocked else { return }
                    if imported.selectedProviderID != form.selectedProviderID { chooseProvider(imported.selectedProviderID) }
                    form = imported
                    status = L("参数已导入，请检查后点击保存。同步加密密钥保持本机原值。")
                } else if operation == "test" || operation == "run" {
                    let result: MessageResult = try await store.request("settings.sync.\(operation)", args)
                    guard !Task.isCancelled, scope == store.account?.scope else { return }
                    status = result.message + (result.warning.map { " " + $0 } ?? "")
                    if operation == "run" {
                        await load()
                        try await store.refreshLibrary()
                    }
                } else {
                    try await store.command("settings.sync.\(operation)", args)
                    guard !Task.isCancelled, scope == store.account?.scope else { return }
                    if operation == "save" {
                        status = L("已保存")
                        hasAuthorizedDraft = false
                        await load()
                        if runAfterSave {
                            guard !Task.isCancelled, scope == verifiedScope, !accountBlocked,
                                  form.providerKind == .iCloud, canRun else { return }
                            status = L("正在同步…")
                            let runArgs = scope.bridgeArguments.merging(["providerId": form.selectedProviderID]) { _, next in next }
                            let result: MessageResult = try await store.request("settings.sync.run", runArgs)
                            guard !Task.isCancelled, scope == store.account?.scope else { return }
                            status = result.message + (result.warning.map { " " + $0 } ?? "")
                            await load()
                            try await store.refreshLibrary()
                        } else if store.preferences.showBookSyncStatus { try await store.refreshLibrary() }
                    }
                }
            } catch {
                guard !Task.isCancelled, localDisable || scope == store.account?.scope else { return }
                status = error.localizedDescription
                if iCloudDraft != nil { hasAuthorizedDraft = false }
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
                            Text(L("同步密钥用于加密备份和自备存储中的同步数据。请确认两次输入一致，并已妥善保存。密钥遗忘后无法找回，已有加密数据也无法恢复。"))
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

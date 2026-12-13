import SwiftUI
import UIKit

struct NativeSyncSettings: View {
    @ObservedObject var store: NativeStore
    @State private var form = SyncForm()
    @State private var providers = [NativeSyncProviderOption(provider: 0, displayName: "S3"),
                                    NativeSyncProviderOption(provider: 1, displayName: "WebDAV")]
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
                Picker(L("同步方式"), selection: $form.provider) {
                    ForEach(providers) { provider in Text(provider.displayName).tag(provider.provider) }
                }.pickerStyle(.segmented).accessibilityIdentifier("sync.provider")
            }
            .listRowInsets(EdgeInsets(top: 4, leading: 0, bottom: 2, trailing: 0))
            .listRowBackground(Color.clear)
            .disabled(accountBlocked)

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
            if !accountBlocked {
                Section {
                    Toggle(L("启用同步"), isOn: Binding(
                        get: { !accountBlocked && form.enabled },
                        set: { next in
                            if next { verifyEnable() }
                            else { form.enabled = false }
                        }
                    )).tint(NativeTheme.systemSwitchTint)
                        .accessibilityIdentifier("sync.enable")
                        .disabled(!form.enabled && (!hasLocalKey || (form.provider == 3 && !iCloudReadiness.canSaveEnabled)))
                    Toggle(L("自动同步"), isOn: Binding(get: { !accountBlocked && form.automaticSyncEnabled },
                                                   set: { form.automaticSyncEnabled = $0 }))
                        .tint(NativeTheme.systemSwitchTint)
                        .disabled(!hasLocalKey || (form.provider == 3 && !form.automaticSyncEnabled && !iCloudReadiness.canSaveEnabled))
                    if !hasLocalKey {
                        Button { showingBackup = true } label: {
                            NativeSettingsRow(title: L("备份与恢复"), verticalPadding: 2)
                        }.accessibilityIdentifier("sync.backup")
                    }
                } footer: {
                    if hasLocalKey {
                        footerCaption(L("可使用 iCloud 云盘或自备 S3 / WebDAV 同步书籍、阅读进度和批注。"))
                    } else {
                        Text(L("请先在「备份与恢复」设置同步密钥。"))
                            .accessibilityIdentifier("sync.keyRequired")
                    }
                }
                customStorageSections
                Section {
                    Button { run("test") } label: {
                        HStack {
                            Text(L("测试连接")).foregroundStyle(busy || loading || transferBlocked ? NativeTheme.muted : Color(uiColor: .systemBlue))
                            Spacer()
                        }.frame(minHeight: 26).contentShape(Rectangle())
                    }.disabled(transferBlocked).accessibilityIdentifier("sync.test")
                    Button { run("save") } label: {
                        HStack {
                            Spacer()
                            Text(L("保存")).font(NativeTheme.font().weight(.semibold))
                                .foregroundStyle(busy || loading || saveBlocked ? NativeTheme.muted : Color(uiColor: .systemBlue))
                            Spacer()
                        }.frame(minHeight: 26).contentShape(Rectangle())
                    }.disabled(saveBlocked)
                        .accessibilityIdentifier("sync.save")
                } footer: {
                    VStack(alignment: .leading, spacing: 6) {
                        if busy { ProgressView().controlSize(.small) }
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
            .onChange(of: form.provider) { _ in refreshICloudReadiness() }
            .onReceive(NotificationCenter.default.publisher(for: UIApplication.didBecomeActiveNotification)) { _ in
                if !busy { reloadAccess() }
            }
            .onDisappear {
                actionTask?.cancel(); readinessTask?.cancel(); readinessRevision += 1
                accessRevision += 1; verifiedScope = nil
            }
    }

    @ViewBuilder private var customStorageSections: some View {
        providerSections
        if form.provider != 3 {
            Section {
                Button { run("import") } label: {
                    HStack { Text(L("导入连接参数")).foregroundStyle(Color(uiColor: .systemBlue)); Spacer() }
                        .frame(minHeight: 26).contentShape(Rectangle())
                }
                Button { run("export") } label: {
                    HStack { Text(L("导出连接参数")).foregroundStyle(Color(uiColor: .systemBlue)); Spacer() }
                        .frame(minHeight: 26).contentShape(Rectangle())
                }
            }
        }
        Section {
            Button { run("run") } label: {
                HStack {
                    Spacer()
                    Text(L("立即同步")).font(NativeTheme.font().weight(.semibold))
                        .foregroundStyle(transferBlocked ? NativeTheme.muted : Color(uiColor: .systemBlue))
                    Spacer()
                }.frame(minHeight: 26).contentShape(Rectangle())
            }.disabled(transferBlocked).accessibilityIdentifier("sync.run")
        } footer: {
            if !accountBlocked && !summary.isEmpty { footerCaption(summary) }
        }
    }

    @ViewBuilder private var providerSections: some View {
        Section {
            if form.provider == 1 {
                field(L("服务地址"), text: $form.webDavEndpoint)
                field(L("用户名"), text: $form.webDavUsername)
                secret(L("密码"), text: $form.webDavPassword)
            } else if form.provider == 0 {
                field(L("Endpoint（AWS 可留空）"), text: $form.endpoint)
                field("Bucket", text: $form.bucket)
                field("Region", text: $form.region)
                field("Access Key", text: $form.accessKey)
                secret("Secret Key", text: $form.secretKey)
            } else if form.provider == 3 {
                VStack(alignment: .leading, spacing: 8) {
                    Label(iCloudReadiness.title, systemImage: iCloudReadiness.canSync ? "checkmark.icloud" : "icloud")
                        .font(NativeTheme.font()).accessibilityIdentifier("sync.icloud.info")
                    if let message = iCloudReadiness.message, !iCloudReadiness.canSync {
                        footerCaption(message)
                    }
                    Button(L("重新检查")) { refreshICloudReadiness(recheck: true) }
                        .font(NativeTheme.font(13)).accessibilityIdentifier("sync.icloud.recheck")
                }
            }
            NativeInlineTextField(title: L("目录前缀"), text: $form.prefix, identifier: "sync.prefix")
                .textInputAutocapitalization(.never).disableAutocorrection(true)
        } header: {
            Text(L("连接信息"))
        } footer: {
            if form.provider == 3 {
                VStack(alignment: .leading, spacing: 4) {
                    footerCaption(L("在系统设置中开启 iCloud 云盘。iPhone、iPad 和 Mac 使用同一 Apple 账户、相同区域和目录前缀即可同步，无需填写服务器或密码。"))
                    footerCaption(L("数据占用你的 iCloud 存储空间，其他设备可能需要稍等片刻才能收到更新。"))
                }
            }
        }
        Section {
            DisclosureGroup(L("高级选项"), isExpanded: $advanced) {
                if form.provider == 0 { Toggle(L("使用 Path-style 地址（多数 S3 兼容服务需要）"), isOn: $form.pathStyle).tint(NativeTheme.systemSwitchTint) }
                Toggle(L("同步时下载书籍文件"), isOn: $form.downloadBookFilesOnSync).tint(NativeTheme.systemSwitchTint)
                if form.provider != 3 { Toggle(L("跳过 TLS 验证"), isOn: $form.skipTlsVerify).tint(NativeTheme.systemSwitchTint) }
            }
        }
    }

    private func footerCaption(_ text: String) -> some View {
        Text(text)
            .font(NativeTheme.font(12, relativeTo: .caption))
            .foregroundStyle(store.isColorfulModeActive ? NativeTheme.secondaryOnColorful : NativeTheme.secondary)
    }
    private func field(_ title: String, text: Binding<String>) -> some View {
        NativeInlineTextField(title: title, text: text).textInputAutocapitalization(.never).disableAutocorrection(true)
    }
    private func secret(_ title: String, text: Binding<String>) -> some View {
        NativeInlineTextField(title: title, text: text, secure: true).textInputAutocapitalization(.never).disableAutocorrection(true)
    }
    // A saved connection may always be switched off, even if the account is gone.
    // A running transfer must still verify its own device and provider grant.
    private var accountBlocked: Bool {
        guard let account = store.account, let verifiedScope, verifiedAccess?.active() == true else { return true }
        return verifiedScope != account.scope || account.requiresDataRestart || !store.isAccountAvailable(for: account.region)
    }

    private var saveBlocked: Bool {
        accountBlocked || (form.enabled && (!hasLocalKey || (form.provider == 3 && !iCloudReadiness.canSaveEnabled)))
    }

    private var transferBlocked: Bool {
        accountBlocked || !hasLocalKey || (form.provider == 3 && !iCloudReadiness.canSync)
    }

    private func refreshICloudReadiness(recheck: Bool = false) {
        readinessTask?.cancel()
        readinessRevision += 1
        guard formLoaded, !accountBlocked, let scope = verifiedScope, form.provider == 3 else { return }
        let revision = readinessRevision
        let snapshot = form
        iCloudReadiness = NativeSyncReadiness()
        readinessTask = Task { @MainActor in
            do {
                let checked: NativeSyncReadiness = try await store.request("settings.sync.readiness",
                    scope.bridgeArguments.merging(["settings": try requestObject(snapshot), "recheck": recheck]) { _, next in next })
                guard !Task.isCancelled, readinessRevision == revision, form.provider == 3 else { return }
                iCloudReadiness = checked
            } catch {
                guard !Task.isCancelled, readinessRevision == revision, form.provider == 3 else { return }
                iCloudReadiness = NativeSyncReadiness(state: 3, title: L("iCloud 暂不可用"),
                    message: L("当前应用无法访问 iCloud 云盘，请检查 iCloud 设置和应用权限。"))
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
            let access = value.access?.active() == true ? value.access : nil
            let allowed = scope != nil && access != nil && store.account?.requiresDataRestart == false
            if !formLoaded || scope != draftScope || !allowed || !hasAuthorizedDraft {
                form = value.settings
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

    private func verifyEnable() {
        guard !accountBlocked, hasLocalKey, let scope = verifiedScope else { return }
        busy = true
        actionTask = Task {
            defer { busy = false }
            do {
                let args = scope.bridgeArguments.merging(["settings": try requestObject(form)]) { _, next in next }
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
    private func run(_ operation: String) { perform(operation) }

    private func perform(_ operation: String) {
        guard !busy else { return }
        let localDisable = operation == "disable"
        guard localDisable || !accountBlocked else { return }
        guard (operation != "run" && operation != "test") || !transferBlocked else { return }
        guard operation != "save" || !saveBlocked else { return }
        let scope = verifiedScope
        let generation = sessionGeneration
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
                let args = scope.bridgeArguments.merging(["settings": try requestObject(form)]) { _, next in next }
                if operation == "import" {
                    let imported: SyncForm = try await store.request("settings.sync.import", args)
                    guard !Task.isCancelled, scope == store.account?.scope, !accountBlocked else { return }
                    form = imported
                    status = L("参数已导入，请检查后点击保存。同步加密密钥保持本机原值。")
                } else if operation == "test" || operation == "run" {
                    let result: MessageResult = try await store.request("settings.sync.\(operation)", args)
                    guard !Task.isCancelled, scope == store.account?.scope else { return }
                    status = result.message + (result.warning.map { " " + $0 } ?? "")
                    if operation == "run" {
                        form.enabled = true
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
                        if store.preferences.showBookSyncStatus { try await store.refreshLibrary() }
                    }
                }
            } catch {
                guard !Task.isCancelled, localDisable || scope == store.account?.scope else { return }
                status = error.localizedDescription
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

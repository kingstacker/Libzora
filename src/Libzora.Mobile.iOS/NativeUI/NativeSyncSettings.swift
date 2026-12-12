import SwiftUI
import UIKit

struct NativeSyncSettings: View {
    @ObservedObject var store: NativeStore
    @State private var form = SyncForm()
    @State private var providers = [NativeSyncProviderOption(provider: 0, displayName: "S3"),
                                    NativeSyncProviderOption(provider: 1, displayName: "WebDAV")]
    @State private var formLoaded = false
    @State private var suspended = false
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
    @State private var iCloudReadiness = NativeSyncReadiness()
    @State private var readinessTask: Task<Void, Never>?
    @State private var readinessRevision = 0
    @State private var confirmEncryptionKey = ""
    @State private var savedEncryptionKey = ""
    @State private var showEncryptionKeyConfirmation = false
    @State private var encryptionKeyOperation = "save"
    @State private var showMissingEncryptionKeyPrompt = false
    @State private var missingEncryptionKeyMessage = ""
    @State private var pendingEncryptionKeyFocus: SyncKeyFieldFocus = .key
    @FocusState private var focusedKeyField: SyncKeyFieldFocus?

    private enum SyncKeyFieldFocus: Hashable {
        case key
        case confirm
    }

    var body: some View {
        ScrollViewReader { proxy in
        NativeForm {
            Section {
                Picker(L("同步方式"), selection: $form.provider) {
                    ForEach(providers) { provider in Text(provider.displayName).tag(provider.provider) }
                }.pickerStyle(.segmented).accessibilityIdentifier("sync.provider")
            }
            .listRowInsets(EdgeInsets(top: 4, leading: 0, bottom: 2, trailing: 0))
            .listRowBackground(Color.clear)
            .disabled(accountBlocked)

#if LIBZORA_ENABLE_ACCOUNT_UI
            if let account = store.account,
               !account.requiresDataRestart, store.isAccountAvailable(for: account.region) {
                Section {
                    NavigationLink { NativeAccountPage(store: store) } label: {
                        Label(account.isLoggedIn ? L("用户账号") : L("登录 / 注册"),
                              systemImage: "person.crop.circle")
                    }.accessibilityIdentifier("sync.account")
                }
            }
#endif
            if accountBlocked && !loading {
                Section {
                    Text(accessMessage.isEmpty ? L("本地阅读和备份免费。7 天试用期内与永久买断享有相同的多端同步功能。") : accessMessage)
                        .accessibilityIdentifier("sync.access")
                    if store.account?.isLoggedIn == true {
                        Button(L("重新检查")) { reloadAccess() }.accessibilityIdentifier("sync.retry")
                    }
                }
            }
            Section {
                Toggle(L("启用同步"), isOn: Binding(
                    get: { !accountBlocked && form.enabled },
                    set: { next in
                        if !next {
                            form.enabled = false
                            return
                        }
                        switch NativeSyncKeyConfirmation.canEnableSync(
                            key: form.encryptionKey,
                            savedKey: savedEncryptionKey,
                            confirmation: confirmEncryptionKey) {
                        case .allow:
                            verifyEnable()
                        case .missingKey:
                            form.enabled = false
                            pendingEncryptionKeyFocus = .key
                            missingEncryptionKeyMessage = L("开启同步前，请先在下方设置同步密钥。")
                            showMissingEncryptionKeyPrompt = true
                        case .unconfirmedKey:
                            form.enabled = false
                            pendingEncryptionKeyFocus = .confirm
                            missingEncryptionKeyMessage = L("请先再次输入并确认一致的同步密钥，再开启同步。")
                            showMissingEncryptionKeyPrompt = true
                        }
                    }
                )).tint(NativeTheme.systemSwitchTint)
                    .disabled(accountBlocked || (!form.enabled && form.provider == 3 && !iCloudReadiness.canSaveEnabled))
                Toggle(L("自动同步"), isOn: Binding(get: { !accountBlocked && form.automaticSyncEnabled },
                                               set: { form.automaticSyncEnabled = $0 }))
                    .tint(NativeTheme.systemSwitchTint)
                    .disabled(accountBlocked || (form.provider == 3 && !form.automaticSyncEnabled && !iCloudReadiness.canSaveEnabled))
                if accountBlocked && (form.enabled || suspended) {
                    Button(L("关闭同步")) { perform("disable") }.accessibilityIdentifier("sync.disable")
                }
            } footer: {
                footerCaption(L("可使用 iCloud 云盘或自备 S3 / WebDAV 同步书籍、阅读进度和批注。"))
            }
            .alert(Text(L("需要设置同步密钥")), isPresented: $showMissingEncryptionKeyPrompt) {
                Button(L("取消"), role: .cancel) { }
                Button(L("去设置")) {
                    let targetId = pendingEncryptionKeyFocus == .confirm
                        ? "sync.encryptionKeyConfirm"
                        : "sync.encryptionKey"
                    withAnimation { proxy.scrollTo(targetId, anchor: .center) }
                    focusedKeyField = pendingEncryptionKeyFocus
                }
            } message: {
                Text(missingEncryptionKeyMessage)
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
                            .foregroundStyle(store.preferences.colorfulMode ? NativeTheme.secondaryOnColorful : NativeTheme.secondary)
                            .textSelection(.enabled)
                            .accessibilityIdentifier("sync.status")
                    }
                }
            }
        }.disabled(busy || loading)
            .navigationTitle(L("同步")).navigationBarTitleDisplayMode(.inline).navigationBarHidden(false)
            .nativeBackButton()
            .modifier(NativeKeyboardDone())
            .task(id: store.account?.scope) { await load() }
            .task(id: verifiedAccess) {
                guard let access = verifiedAccess, await access.reachedDeadline(),
                      !Task.isCancelled, verifiedAccess == access else { return }
                verifiedScope = nil
                accessMessage = L("试用订阅已到期")
                readinessTask?.cancel()
            }
            .onChange(of: store.accountDevicesRevision) { _ in reloadAccess() }
            .onChange(of: store.syncStatus) { status = $0 }
            .onChange(of: form.provider) { _ in refreshICloudReadiness() }
            .onReceive(NotificationCenter.default.publisher(for: UIApplication.didBecomeActiveNotification)) { _ in
                if !busy { reloadAccess() }
            }
            .onDisappear {
                actionTask?.cancel(); readinessTask?.cancel(); readinessRevision += 1
                accessRevision += 1; verifiedScope = nil
            }
            .alert(Text(form.encryptionKey.isEmpty ? L("清除同步密钥") : L("确认同步密钥")),
                   isPresented: $showEncryptionKeyConfirmation) {
                Button(L("取消"), role: .cancel) { }
                Button(form.encryptionKey.isEmpty ? L("清除密钥") : L("使用此密钥")) {
                    perform(encryptionKeyOperation, encryptionKeyConfirmed: true)
                }
            } message: {
                Text(form.encryptionKey.isEmpty
                     ? L("清除本机保存的同步密钥后，将无法再解密已有加密备份或云端同步数据。确定清除吗？")
                     : L("同步密钥用于加密备份和自备存储中的同步数据。请确认两次输入一致，并已妥善保存。密钥遗忘后无法找回，已有加密数据也无法恢复。"))
            }
        }
    }

    @ViewBuilder private var customStorageSections: some View {
        if !accountBlocked { providerSections }
        Section {
            syncKey
        } footer: {
            footerCaption(L("设置或更改密钥时需要输入两次，并在弹窗中确认。密钥由你自行牢记，不会上传或写入备份。遗忘后无法解密已有数据，设置新密钥也无法恢复旧数据。"))
        }
        if !accountBlocked && form.provider != 3 {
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

    @ViewBuilder private var syncKey: some View {
        // This user-owned key must not be offered to password AutoFill.
        NativeInlineTextField(title: L("同步密钥（云同步与备份必填）"), text: $form.encryptionKey, secure: true,
                              identifier: "sync.encryptionKey")
            .textContentType(.oneTimeCode).textInputAutocapitalization(.never).disableAutocorrection(true)
            .focused($focusedKeyField, equals: .key)
            .id("sync.encryptionKey")
        NativeInlineTextField(title: L("再次输入同步密钥"), text: $confirmEncryptionKey, secure: true,
                              identifier: "sync.encryptionKeyConfirm")
            .textContentType(.oneTimeCode).textInputAutocapitalization(.never).disableAutocorrection(true)
            .focused($focusedKeyField, equals: .confirm)
            .id("sync.encryptionKeyConfirm")
    }

    private func footerCaption(_ text: String) -> some View {
        Text(text)
            .font(NativeTheme.font(12, relativeTo: .caption))
            .foregroundStyle(store.preferences.colorfulMode ? NativeTheme.secondaryOnColorful : NativeTheme.secondary)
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
        if accountBlocked { return !formLoaded || form.enabled || suspended || form.encryptionKey == savedEncryptionKey }
        return form.enabled && form.provider == 3 && !iCloudReadiness.canSaveEnabled
    }

    private var transferBlocked: Bool { accountBlocked || (form.provider == 3 && !iCloudReadiness.canSync) }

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

    private func loadSnapshot() async throws -> SyncForm {
        let value: SyncFormSnapshot = try await store.request("settings.sync.get")
        suspended = value.suspended == true
        summary = value.summary
        if let available = value.providers { providers = available }
        return value.settings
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
            let saved = try await loadSnapshot()
            guard !Task.isCancelled, accessRevision == revision, store.account?.scope == scope else { return }
            if !formLoaded || scope != draftScope {
                form = saved; savedEncryptionKey = saved.encryptionKey; formLoaded = true
                confirmEncryptionKey = ""; draftScope = scope
            }
            guard let scope, store.account?.requiresDataRestart == false,
                  store.isAccountAvailable(for: scope.region) else { accessMessage = summary; return }
            let access: NativeSyncAccess = try await store.request("settings.sync.access", scope.bridgeArguments)
            guard !Task.isCancelled, accessRevision == revision, store.account?.scope == scope else { return }
            verifiedAccess = access
            verifiedScope = scope
            refreshICloudReadiness()
        } catch {
            if !Task.isCancelled && accessRevision == revision { accessMessage = error.localizedDescription }
        }
    }

    private func verifyEnable() {
        guard !accountBlocked, let scope = verifiedScope else { return }
        busy = true
        actionTask = Task {
            defer { busy = false }
            do {
                let access: NativeSyncAccess = try await store.request("settings.sync.access", scope.bridgeArguments)
                guard !Task.isCancelled, verifiedScope == scope, !accountBlocked else { return }
                verifiedAccess = access
                form.enabled = access.active()
            } catch {
                if !Task.isCancelled && scope == verifiedScope {
                    verifiedScope = nil
                    accessMessage = error.localizedDescription
                }
            }
        }
    }
    private func run(_ operation: String) {
        if (operation == "run" || operation == "test") && transferBlocked {
            status = accountBlocked ? summary : (iCloudReadiness.message ?? iCloudReadiness.title)
            return
        }
        let keyEmpty = form.encryptionKey.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
        // Clearing the key cannot succeed while sync is enabled, testing, or running;
        // let validation report the missing-key requirement directly.
        if keyEmpty && (operation == "run" || operation == "test" || (operation == "save" && form.enabled)) {
            perform(operation)
            return
        }
        switch NativeSyncKeyConfirmation.decision(operation: operation, key: form.encryptionKey,
                                                  savedKey: savedEncryptionKey, confirmation: confirmEncryptionKey) {
        case .mismatch:
            status = L("两次输入的同步密钥不一致，请重新输入。")
        case .confirm:
            encryptionKeyOperation = operation
            showEncryptionKeyConfirmation = true
        case .proceed:
            perform(operation)
        }
    }
    private func perform(_ operation: String, encryptionKeyConfirmed: Bool = false) {
        if (operation == "run" || operation == "test") && transferBlocked {
            status = accountBlocked ? summary : (iCloudReadiness.message ?? iCloudReadiness.title)
            return
        }
        if operation == "save" && saveBlocked {
            status = accountBlocked ? summary : (iCloudReadiness.message ?? iCloudReadiness.title)
            return
        }
        let localOnly = accountBlocked && (operation == "save" || operation == "disable")
        guard localOnly || !accountBlocked else { return }
        let scope = verifiedScope
        busy = true; status = operation == "run" ? L("正在同步…") : operation == "test" ? L("正在测试连接…") : ""
        actionTask = Task {
            defer { busy = false }
            do {
                if localOnly {
                    let args: [String: Any] = operation == "disable" ? [:] :
                        ["encryptionKey": form.encryptionKey, "encryptionKeyConfirmed": encryptionKeyConfirmed]
                    guard let generation = store.account?.sessionGeneration, draftScope == store.account?.scope else { return }
                    try await store.command("settings.sync.local", args.merging(["expectedSessionGeneration": generation]) { _, v in v })
                    let saved = try await loadSnapshot()
                    form = saved; savedEncryptionKey = saved.encryptionKey; confirmEncryptionKey = ""
                    status = L("已保存")
                    return
                }
                guard let scope, scope == store.account?.scope, !Task.isCancelled else { return }
                var args = scope.bridgeArguments
                args["settings"] = try requestObject(form)
                args["encryptionKeyConfirmed"] = encryptionKeyConfirmed
                if operation == "import" {
                    let imported: SyncForm = try await store.request("settings.sync.import", args)
                    form = imported; status = L("参数已导入，请检查后点击保存。同步加密密钥保持本机原值。")
                } else if operation == "test" || operation == "run" {
                    let result: MessageResult = try await store.request("settings.sync.\(operation)", args)
                    status = result.message + (result.warning.map { " " + $0 } ?? "")
                    if operation == "run" {
                        form.enabled = true
                        savedEncryptionKey = form.encryptionKey
                        confirmEncryptionKey = ""
                        if let saved = try? await loadSnapshot() {
                            savedEncryptionKey = saved.encryptionKey
                            form.encryptionKey = saved.encryptionKey
                        }
                        try await store.refreshLibrary()
                    }
                } else {
                    try await store.command("settings.sync.\(operation)", args)
                    if operation == "save" {
                        savedEncryptionKey = form.encryptionKey
                        confirmEncryptionKey = ""
                        status = L("已保存")
                        if let saved = try? await loadSnapshot() { form = saved }
                        refreshICloudReadiness()
                        if store.preferences.showBookSyncStatus { try await store.refreshLibrary() }
                    }
                }
            } catch {
                if !Task.isCancelled {
                    status = error.localizedDescription
                    if !localOnly && verifiedScope == scope { await load() }
                }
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
                        .disabled(key.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty || key != confirmation)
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

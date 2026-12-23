import SwiftUI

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
    @State private var editingKey = false
    @State private var confirming = false
    @State private var showingCloudReset = false
    @State private var busy = false
    @State private var status = ""

    private var cloudResetScope: NativeAccountScope? {
        guard let account = store.account,
              !account.requiresDataRestart,
              account.region == NativeOfficialCloudStorage.internationalRegion,
              store.isAccountAvailable(for: account.region),
              let scope = account.scope else { return nil }
        return scope
    }

    private var showsKeyEditor: Bool {
        guard let snapshot, !snapshot.enabled else { return false }
        return !snapshot.hasKey || editingKey
    }

    var body: some View {
        Section {
            if let snapshot {
                if snapshot.enabled {
                    Button(L("关闭同步")) { update(snapshot.generation, key: nil) }
                        .accessibilityIdentifier("backup.local.disable")
                } else if showsKeyEditor {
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
                    if snapshot.hasKey {
                        Button(L("取消")) {
                            editingKey = false
                            key = ""
                            confirmation = ""
                            status = ""
                        }.accessibilityIdentifier("backup.local.cancel")
                    }
                } else {
                    Button(L("更改同步密钥")) {
                        editingKey = true
                        key = ""
                        confirmation = ""
                        status = ""
                    }.accessibilityIdentifier("backup.local.change")
                }
            }
            if cloudResetScope != nil {
                Button(L("忘记同步密钥？重置云端数据"), role: .destructive) { showingCloudReset = true }
                    .disabled(store.syncRun?.running == true)
                    .accessibilityIdentifier("sync.reset.open")
            }
        } header: {
            Text(L("同步密钥（云同步与备份必填）"))
        } footer: {
            VStack(alignment: .leading, spacing: 4) {
                if let snapshot {
                    Text(snapshot.hasKey ? L("同步密钥已设置。") : L("未设置")).accessibilityIdentifier("backup.local.state")
                    if snapshot.enabled {
                        Text(L("更改密钥前请先关闭同步。"))
                    } else if snapshot.hasKey && editingKey {
                        Text(L("更改密钥不会修改云端已有数据的密钥；若忘记官方云密钥，请先重置云端数据。"))
                    }
                }
                if !status.isEmpty { Text(status) }
            }
        }
        .disabled(busy)
        .sheet(isPresented: $showingCloudReset) {
            if let scope = cloudResetScope {
                NativeCloudSyncResetSheet(store: store, isPresented: $showingCloudReset, scope: scope) {
                    key = ""
                    confirmation = ""
                    editingKey = false
                    status = ""
                    store.syncSettingsCache = nil
                    store.syncAccessRevision += 1
                    Task { await load() }
                }
            }
        }
        .task { await load() }
        .onChange(of: store.account?.scope) { _ in
            showingCloudReset = false
            editingKey = false
            key = ""
            confirmation = ""
            Task { await load() }
        }
        .onDisappear { key = ""; confirmation = ""; editingKey = false }
    }

    private func load() async {
        do {
            snapshot = try await store.request("settings.sync.local.get")
            if snapshot?.enabled == true { editingKey = false }
        }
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
                self.key = ""; confirmation = ""; editingKey = false; status = ""
                store.showToast(L("已保存"), success: true)
                await load()
            } catch { status = error.localizedDescription }
        }
    }
}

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
    @Binding var busy: Bool
    let showingCloudReset: Bool
    @State private var status = ""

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
                    NativeSyncKeyField(title: L("同步密钥（云同步与备份必填）"), text: $key,
                                       identifier: "backup.local.key", masked: busy || confirming || showingCloudReset)
                    NativeSyncKeyField(title: L("再次输入同步密钥"), text: $confirmation,
                                       identifier: "backup.local.confirm", masked: busy || confirming || showingCloudReset)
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
        .task { await load() }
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

/// Only the in-memory draft can be revealed. Never request a saved key.
private struct NativeSyncKeyField: View {
    let title: String
    @Binding var text: String
    let identifier: String
    let masked: Bool
    @Environment(\.scenePhase) private var scenePhase
    @State private var revealed = false
    @FocusState private var focused: Bool

    private var visible: Bool { revealed && !masked && scenePhase == .active }

    var body: some View {
        HStack(spacing: 8) {
            NativeInlineTextField(title: title, text: $text, secure: !visible, identifier: identifier)
                .textContentType(.oneTimeCode)
                .textInputAutocapitalization(.never)
                .disableAutocorrection(true)
                .privacySensitive()
                .focused($focused)
            Button {
                let editing = focused
                revealed.toggle()
                if editing { focused = true }
            } label: {
                Image(systemName: visible ? "eye.slash" : "eye")
                    .font(.system(size: 17))
                    .foregroundStyle(NativeTheme.secondary)
                    .frame(width: 44, height: 44)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .accessibilityLabel(visible ? L("隐藏同步密钥") : L("显示同步密钥"))
            .accessibilityHint(title)
            .accessibilityIdentifier(identifier + ".visibility")
        }
        .onChange(of: scenePhase) { if $0 != .active { revealed = false } }
        .onChange(of: masked) { if $0 { revealed = false } }
        .onChange(of: text.isEmpty) { if $0 { revealed = false } }
        .onDisappear { revealed = false }
    }
}

import SwiftUI
import UIKit

/// Explicit account-authorized reset. No old encryption key is collected.
struct NativeCloudSyncResetSheet: View {
    private struct Capability: Decodable {
        let supported: Bool
        let syncGeneration: Int64
    }
    @ObservedObject var store: NativeStore
    @Binding var isPresented: Bool
    let scope: NativeAccountScope
    var onReset: (String) -> Void
    @State private var capability: Capability?
    @State private var currentPassword = ""
    @State private var confirmation = ""
    @State private var useApple = false
    @State private var progress: NativeCloudResetProgress?
    private var busy: Bool { progress != nil }
    @State private var loading = true
    @State private var error = ""
    @State private var finalConfirmation = false
    @State private var requestID = UUID().uuidString
    // Memory-only exact retry, including the original single-use Apple proof.
    @State private var preparedRequest: [String: Any]?
    @State private var actionTask: Task<Void, Never>?
    @State private var foreground = UIApplication.shared.applicationState == .active

    private var passwordConfigured: Bool { store.account?.user?.passwordConfigured ?? true }
    private var appleLinked: Bool { store.account?.user?.appleLinked == true }
    private var requiredConfirmation: String { L("重置云端同步") }
    private var confirmationMatches: Bool {
        confirmation.trimmingCharacters(in: .whitespacesAndNewlines) == requiredConfirmation
    }
    private var confirmationGuide: (spacer: String, remaining: String) {
        if confirmationMatches { return ("", "") }
        if confirmation.isEmpty { return ("", requiredConfirmation) }
        if requiredConfirmation.hasPrefix(confirmation) {
            return (confirmation, String(requiredConfirmation.dropFirst(confirmation.count)))
        }
        let matchedCount = zip(confirmation, requiredConfirmation).prefix { $0 == $1 }.count
        let remaining = String(requiredConfirmation.dropFirst(matchedCount))
        return remaining.isEmpty ? ("", "") : (confirmation + " ", remaining)
    }
    private var canSubmit: Bool {
        !busy && !loading && foreground && scope == store.account?.scope && capability?.supported == true
            && confirmationMatches
            && (useApple ? appleLinked && NativeAppleSignInCoordinator.available
                : NativeAccountSecurityPolicy.isPassword(currentPassword))
            && store.syncRun?.running != true
    }

    var body: some View {
        NavigationView {
            NativeForm {
                Section {
                    Text(L("云端书籍、批注和阅读数据将被永久删除，无法恢复。本机已下载的书籍和本地阅读数据不会删除。"))
                    Text(L("请先检查其他设备是否保留副本。仅存在云端、尚未下载的数据，重置后无法找回。"))
                        .foregroundStyle(NativeTheme.secondary)
                    Text(L("重置后同步会关闭。请设置新同步密钥，并在所有设备上重新确认同步。"))
                        .foregroundStyle(NativeTheme.secondary)
                }
                if loading {
                    Section { ProgressView(L("正在检查同步状态…")) }
                } else if capability?.supported == true {
                    Section {
                        if passwordConfigured && appleLinked {
                            Toggle(L("使用 Apple 验证"), isOn: $useApple)
                        }
                        if !useApple {
                            SecureField(L("当前登录密码"), text: $currentPassword)
                                .textContentType(.password).accessibilityIdentifier("sync.reset.password")
                        } else {
                            Text(L("重置需要通过 Apple 重新验证身份。"))
                        }
                        let guide = confirmationGuide
                        ZStack(alignment: .leading) {
                            if !guide.remaining.isEmpty {
                                (Text(guide.spacer).foregroundColor(.clear)
                                    + Text(guide.remaining).foregroundColor(Color(uiColor: .placeholderText)))
                                    .lineLimit(1)
                                    .allowsHitTesting(false)
                                    .accessibilityHidden(true)
                            }
                            TextField("", text: $confirmation)
                                .accessibilityLabel(L("请输入 {0} 以确认", requiredConfirmation))
                                .accessibilityIdentifier("sync.reset.confirmation")
                        }
                        .clipped()
                    } header: {
                        Text(L("安全验证"))
                    } footer: {
                        Text(L("请输入 {0} 以确认", requiredConfirmation))
                            .font(NativeTheme.font(12, relativeTo: .caption))
                            .foregroundStyle(NativeTheme.secondary)
                    }
                    Section {
                        Button(L("重置云端同步数据"), role: .destructive) { finalConfirmation = true }
                            .disabled(!canSubmit).accessibilityIdentifier("sync.reset.review")
                    }
                } else {
                    Section { Text(L("当前服务暂不支持重置云端同步数据。")) }
                }
                if !error.isEmpty {
                    Section { Text(error).foregroundStyle(Color(uiColor: .systemRed))
                        .accessibilityIdentifier("sync.reset.error") }
                }
            }
            .font(NativeTheme.font())
            .disabled(busy)
            .textInputAutocapitalization(.never).disableAutocorrection(true)
            .navigationTitle(L("重置云端同步数据")).navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button(L("取消")) { isPresented = false }.disabled(busy)
                }
            }
        }
        .navigationViewStyle(.stack).interactiveDismissDisabled(busy)
        .accessibilityHidden(busy)
        .overlay {
            if let progress {
                NativeCloudResetDialog(stage: progress.stage)
            }
        }
        .onReceive(store.cloudResetProgress) { event in
            guard scope == store.account?.scope else { return }
            progress?.receive(channel: event.channel, stage: event.stage)
        }
        .alert(L("确认永久删除云端同步数据？"), isPresented: $finalConfirmation) {
            Button(L("取消"), role: .cancel) { }
            Button(L("永久删除并重置"), role: .destructive) { submit() }
        } message: { Text(L("此操作无法撤回。本地书库不会删除，但云端独有的数据将无法恢复。")) }
        .task {
            useApple = !passwordConfigured && appleLinked
            do { capability = try await store.request("settings.sync.reset.info", scope.bridgeArguments) }
            catch { if !Task.isCancelled { self.error = error.localizedDescription } }
            if !Task.isCancelled { loading = false }
        }
        .onChange(of: currentPassword) { _ in invalidateRetry() }
        .onChange(of: confirmation) { _ in invalidateRetry() }
        .onChange(of: useApple) { _ in currentPassword = ""; invalidateRetry() }
        .onChange(of: store.account?.scope) { current in
            if current != scope { actionTask?.cancel(); clearSecrets(); isPresented = false }
        }
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.didEnterBackgroundNotification)) { _ in
            foreground = false
            finalConfirmation = false
            if !busy { clearSecrets() }
        }
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.didBecomeActiveNotification)) { _ in foreground = true }
        .onDisappear { actionTask?.cancel(); clearSecrets() }
    }

    private func invalidateRetry() {
        guard !busy else { return }
        preparedRequest = nil
        requestID = UUID().uuidString
    }
    private func clearSecrets() {
        currentPassword = ""; confirmation = ""; preparedRequest = nil
    }
    private func submit() {
        guard canSubmit, let capability else { return }
        let attempt = NativeCloudResetProgress()
        progress = attempt
        error = ""
        actionTask = Task { @MainActor in
            defer { progress = nil }
            do {
                var args: [String: Any]
                if let preparedRequest { args = preparedRequest }
                else {
                    args = scope.bridgeArguments
                    args["requestId"] = requestID
                    args["expectedGeneration"] = capability.syncGeneration
                    args["confirmation"] = confirmation.trimmingCharacters(in: .whitespacesAndNewlines)
                    args["cloudResetConfirmed"] = true
                    if useApple {
                        guard let credential = try await NativeAppleSignInCoordinator.authorize("cloud-reset", store: store,
                            arguments: scope.bridgeArguments) else { return }
                        args["identityToken"] = credential.identityToken
                        args["nonce"] = credential.nonce
                        args["authorizationCode"] = credential.authorizationCode
                    } else { args["currentPassword"] = currentPassword }
                    guard !Task.isCancelled, scope == store.account?.scope, foreground else { return }
                    preparedRequest = args
                }
                // The display channel never becomes part of the retained idempotent request.
                args["progressChannel"] = attempt.channel.uuidString
                let result: MessageResult = try await store.request("settings.sync.reset", args)
                guard !Task.isCancelled, scope == store.account?.scope else { return }
                guard result.success == true else {
                    self.error = result.message
                    return
                }
                store.syncRun = nil
                store.syncHistory.removeAll()
                clearSecrets()
                onReset(result.message)
                isPresented = false
            } catch {
                if !Task.isCancelled, scope == store.account?.scope { self.error = error.localizedDescription }
            }
        }
    }
}

/// Stage counts describe the reset transaction, not bytes removed by deferred cloud cleanup.
private struct NativeCloudResetDialog: View {
    let stage: NativeCloudResetProgress.Stage

    private var detail: String {
        switch stage {
        case .verification: return L("正在验证账号…")
        case .cloud: return L("正在重置云端数据…")
        case .device: return L("正在更新本机同步设置…")
        }
    }

    var body: some View {
        ZStack {
            Color.black.opacity(0.22).ignoresSafeArea().accessibilityHidden(true)
            VStack(spacing: 14) {
                ProgressView().controlSize(.large).accessibilityHidden(true)
                Text(L("正在重置云端同步数据"))
                    .font(NativeTheme.font(17, relativeTo: .headline).weight(.semibold))
                HStack(spacing: 5) {
                    ForEach(1...NativeCloudResetProgress.Stage.allCases.count, id: \.self) { step in
                        Capsule().fill(step <= stage.step ? Color.accentColor : Color.secondary.opacity(0.2))
                            .frame(height: 4)
                    }
                }.accessibilityHidden(true)
                Text(L("第 {0} / {1} 步 · {2}", stage.step, NativeCloudResetProgress.Stage.allCases.count, detail))
                    .font(NativeTheme.font(14, relativeTo: .subheadline))
                    .foregroundStyle(.secondary)
                    .accessibilityIdentifier("sync.reset.stage")
            }
            .multilineTextAlignment(.center)
            .padding(24).frame(maxWidth: 310)
            .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 24, style: .continuous))
            .padding(.horizontal, 24)
            .accessibilityElement(children: .contain)
            .accessibilityAddTraits(.isModal)
            .accessibilityIdentifier("sync.reset.progress")
        }
    }
}

import SwiftUI
import UIKit

struct NativeEditProfileSheet: View {
    @ObservedObject var store: NativeStore
    @Binding var isPresented: Bool
    var onSaved: (String) -> Void

    @State private var username = ""
    @State private var currentPassword = ""
    @State private var busy = false
    @State private var error = ""
    @State private var actionTask: Task<Void, Never>?

    private var user: AccountUser? { store.account?.user }
    private var passwordConfigured: Bool { user?.passwordConfigured ?? true }
    private var appleLinked: Bool { user?.appleLinked == true }

    private var canSubmit: Bool {
        let trimmed = username.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !busy, NativeAccountSecurityPolicy.isUsername(trimmed) else { return false }
        if passwordConfigured { return NativeAccountSecurityPolicy.isPassword(currentPassword) }
        return appleLinked
    }

    var body: some View {
        NavigationView {
            NativeForm {
                Section {
                    HStack {
                        Text(L("用户名"))
                            .font(NativeTheme.font())
                        Spacer(minLength: 12)
                        TextField(L("用户名"), text: $username)
                            .multilineTextAlignment(.trailing)
                            .font(NativeTheme.font())
                            .textContentType(.username)
                            .accessibilityIdentifier("account.profile.username")
                    }
                    if let email = user?.email, !email.isEmpty {
                        HStack {
                            Text(L("邮箱"))
                                .font(NativeTheme.font())
                            Spacer(minLength: 12)
                            Text(email)
                                .font(NativeTheme.font(13))
                                .foregroundStyle(NativeTheme.secondary)
                                .lineLimit(1)
                                .truncationMode(.middle)
                        }
                    }
                } header: {
                    Text(L("账号资料"))
                } footer: {
                    Text(L("3–32 位字母、数字、点、下划线或连字符"))
                        .font(NativeTheme.font(12, relativeTo: .caption))
                        .foregroundStyle(NativeTheme.secondary)
                }

                if passwordConfigured {
                    Section {
                        SecureField(L("当前登录密码"), text: $currentPassword)
                            .font(NativeTheme.font())
                            .textContentType(.password)
                            .accessibilityIdentifier("account.profile.password")
                    } header: {
                        Text(L("安全验证"))
                    }
                } else {
                    Section {
                        Text(appleLinked
                             ? L("修改用户名需要通过 Apple ID 重新验证身份。")
                             : L("请先设置登录密码后再修改用户名。"))
                            .font(NativeTheme.font(12, relativeTo: .caption))
                            .foregroundStyle(NativeTheme.secondary)
                    } header: {
                        Text(L("安全验证"))
                    }
                }

                if !error.isEmpty {
                    Section {
                        Text(error)
                            .font(NativeTheme.font(12, relativeTo: .caption))
                            .foregroundStyle(Color(uiColor: .systemRed))
                            .accessibilityIdentifier("account.profile.error")
                    }
                }

                Section {
                    Button {
                        submit()
                    } label: {
                        HStack {
                            Spacer(minLength: 0)
                            Text(busy ? L("正在保存…") : L("保存资料"))
                                .font(NativeTheme.font().weight(.semibold))
                                .foregroundStyle(canSubmit ? Color(uiColor: .systemBlue) : NativeTheme.muted)
                            Spacer(minLength: 0)
                        }
                        .frame(minHeight: 26)
                        .contentShape(Rectangle())
                    }
                    .disabled(!canSubmit)
                    .accessibilityIdentifier("account.profile.save")
                }
            }
            .disabled(busy)
            .textInputAutocapitalization(.never)
            .disableAutocorrection(true)
            .navigationTitle(L("修改资料"))
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button(L("取消")) { isPresented = false }.disabled(busy)
                }
            }
        }
        .navigationViewStyle(.stack)
        .interactiveDismissDisabled(busy)
        .font(NativeTheme.font())
        .foregroundStyle(NativeTheme.ink)
        .tint(NativeTheme.ink)
        .onAppear {
            username = user?.username ?? ""
            currentPassword = ""
            error = ""
        }
        .onDisappear {
            actionTask?.cancel()
            currentPassword = ""
        }
    }

    private func submit() {
        guard canSubmit else { return }
        let trimmed = username.trimmingCharacters(in: .whitespacesAndNewlines)
        let password = currentPassword
        let needsApple = !passwordConfigured
        guard let expectedScope = store.account?.scope else { return }
        busy = true
        error = ""
        actionTask = Task {
            defer { busy = false }
            do {
                var args = expectedScope.bridgeArguments
                args["username"] = trimmed
                args["currentPassword"] = password
                if needsApple {
                    guard let credential = try await NativeAppleSignInCoordinator.authorize("profile", store: store, arguments: expectedScope.bridgeArguments) else {
                        return
                    }
                    args["identityToken"] = credential.identityToken
                    args["nonce"] = credential.nonce
                }
                guard !Task.isCancelled, store.account?.scope == expectedScope else { return }
                let _: AccountStatus = try await store.request("settings.account.profile", args)
                guard !Task.isCancelled else { return }
                currentPassword = ""
                isPresented = false
                onSaved(L("账号资料已更新。"))
            } catch {
                if !Task.isCancelled { self.error = error.localizedDescription }
            }
        }
    }
}

struct NativePasswordSheet: View {
    @ObservedObject var store: NativeStore
    @Binding var isPresented: Bool
    var onSaved: (String) -> Void

    @State private var currentPassword = ""
    @State private var newPassword = ""
    @State private var confirmPassword = ""
    @State private var busy = false
    @State private var error = ""
    @State private var actionTask: Task<Void, Never>?

    private var passwordConfigured: Bool { store.account?.user?.passwordConfigured ?? true }

    private var canSubmit: Bool {
        guard !busy, NativeAccountSecurityPolicy.isPassword(newPassword),
              NativeAccountSecurityPolicy.passwordsMatch(newPassword, confirmPassword) else { return false }
        return !passwordConfigured || NativeAccountSecurityPolicy.isPassword(currentPassword)
    }

    var body: some View {
        NavigationView {
            NativeForm {
                if passwordConfigured {
                    Section {
                        SecureField(L("当前登录密码"), text: $currentPassword)
                            .font(NativeTheme.font())
                            .textContentType(.password)
                            .accessibilityIdentifier("account.password.current")
                    } header: {
                        Text(L("当前密码"))
                    }
                }

                Section {
                    SecureField(L("新密码（8–128 位）"), text: $newPassword)
                        .font(NativeTheme.font())
                        .textContentType(.newPassword)
                        .accessibilityIdentifier("account.password.new")
                    SecureField(L("确认新密码"), text: $confirmPassword)
                        .font(NativeTheme.font())
                        .textContentType(.newPassword)
                        .accessibilityIdentifier("account.password.confirm")
                } header: {
                    Text(passwordConfigured ? L("新密码") : L("设置登录密码"))
                } footer: {
                    VStack(alignment: .leading, spacing: 6) {
                        Text(passwordConfigured
                             ? L("修改密码后，本机将继续保持登录，其他设备会立即退出登录。")
                             : L("设置密码后可使用用户名或邮箱在桌面端和 Android 登录，也可安全解绑 Apple ID。"))
                            .font(NativeTheme.font(12, relativeTo: .caption))
                            .foregroundStyle(NativeTheme.secondary)
                        if !error.isEmpty {
                            Text(error)
                                .font(NativeTheme.font(12, relativeTo: .caption))
                                .foregroundStyle(Color(uiColor: .systemRed))
                                .accessibilityIdentifier("account.password.error")
                        }
                    }
                }

                Section {
                    Button {
                        submit()
                    } label: {
                        HStack {
                            Spacer(minLength: 0)
                            Text(busy ? L("正在保存…") : (passwordConfigured ? L("修改登录密码") : L("设置登录密码")))
                                .font(NativeTheme.font().weight(.semibold))
                                .foregroundStyle(canSubmit ? Color(uiColor: .systemBlue) : NativeTheme.muted)
                            Spacer(minLength: 0)
                        }
                        .frame(minHeight: 26)
                        .contentShape(Rectangle())
                    }
                    .disabled(!canSubmit)
                    .accessibilityIdentifier("account.password.save")
                }
            }
            .disabled(busy)
            .textInputAutocapitalization(.never)
            .disableAutocorrection(true)
            .navigationTitle(passwordConfigured ? L("修改登录密码") : L("设置登录密码"))
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button(L("取消")) { isPresented = false }.disabled(busy)
                }
            }
        }
        .navigationViewStyle(.stack)
        .interactiveDismissDisabled(busy)
        .font(NativeTheme.font())
        .foregroundStyle(NativeTheme.ink)
        .tint(NativeTheme.ink)
        .onAppear {
            currentPassword = ""; newPassword = ""; confirmPassword = ""; error = ""
        }
        .onDisappear {
            actionTask?.cancel()
            currentPassword = ""; newPassword = ""; confirmPassword = ""
        }
    }

    private func submit() {
        guard !busy else { return }
        if !NativeAccountSecurityPolicy.passwordsMatch(newPassword, confirmPassword) {
            error = L("两次输入的密码不一致。"); return
        }
        guard canSubmit else { return }
        let current = passwordConfigured ? currentPassword : ""
        let target = newPassword
        let wasConfigured = passwordConfigured
        guard let expectedScope = store.account?.scope else { return }
        busy = true
        error = ""
        actionTask = Task {
            defer { busy = false }
            do {
                var args = expectedScope.bridgeArguments
                args["currentPassword"] = current
                args["newPassword"] = target
                if !wasConfigured {
                    guard let credential = try await NativeAppleSignInCoordinator.authorize("password", store: store, arguments: expectedScope.bridgeArguments) else { return }
                    args["identityToken"] = credential.identityToken
                    args["nonce"] = credential.nonce
                }
                guard !Task.isCancelled, store.account?.scope == expectedScope else { return }
                let _: AccountStatus = try await store.request("settings.account.password", args)
                guard !Task.isCancelled else { return }
                currentPassword = ""; newPassword = ""; confirmPassword = ""; error = ""
                isPresented = false
                onSaved(wasConfigured ? L("密码已修改，其他设备已退出登录。") : L("登录密码已设置。"))
            } catch {
                if !Task.isCancelled { self.error = error.localizedDescription }
            }
        }
    }
}

struct NativeAccountErasureSheet: View {
    @ObservedObject var store: NativeStore
    @Binding var isPresented: Bool
    let options: NativeRemovalOptions
    let scope: NativeAccountScope
    var onClosed: (NativeRemovalResult) -> Void

    private var copy: NativeRemovalOptions.Copy { options.text }
    private var title: String { L("注销账号") }
    private var phrase: String { copy.deleteToken }
    private var hint: String { copy.confirmHint.replacingOccurrences(of: "{0}", with: phrase) }
    private var needsApple: Bool { !passwordConfigured || appleLinked }

    @State private var closePassword = ""
    @State private var closeConfirmation = ""
    @State private var closeError = ""
    @State private var busy = false
    @State private var actionTask: Task<Void, Never>?
    @State private var showFinalConfirmation = false
    @State private var erasureConfirmation = NativeAccountErasureConfirmation()
    @State private var appIsActive = UIApplication.shared.applicationState == .active

    private var user: AccountUser? { store.account?.user }
    private var passwordConfigured: Bool { user?.passwordConfigured ?? true }
    private var appleLinked: Bool { user?.appleLinked == true }

    private var closeConfirmationMatches: Bool {
        let trimmed = closeConfirmation.trimmingCharacters(in: .whitespacesAndNewlines)
        return trimmed == phrase
    }

    private var canSubmit: Bool {
        guard !busy, appIsActive, closeConfirmationMatches, scope == store.account?.scope,
              (1...90).contains(options.reviewDays),
              !needsApple || (appleLinked && NativeAppleSignInCoordinator.available) else { return false }
        return !passwordConfigured || NativeAccountSecurityPolicy.isPassword(closePassword)
    }

    var body: some View {
        NavigationView {
            NativeForm {
                Section {
                    Text([store.account?.regionName, user?.username].compactMap { $0 }.joined(separator: " · "))
                        .font(NativeTheme.font().weight(.semibold))
                    Text(L("受理后所有设备会退出登录。预计 {0} 天内完成审核。通过后将删除账号、关联个人资料和官方云数据；核查云数据或撤销 Apple 授权可能需要更多时间。请在本机账号页查看注销进度和最终结果。", options.reviewDays))
                        .font(NativeTheme.font(13))
                        .foregroundStyle(NativeTheme.secondary)
                        .accessibilityIdentifier("account.deletion.timeline")
                    Text(L("请先导出需要的资料。依法须保留的记录、本机书库、iCloud 和自备存储不受影响。注销不会取消 Apple 订阅，请在系统设置中管理订阅。"))
                        .font(NativeTheme.font(13))
                        .foregroundStyle(NativeTheme.secondary)
                }

                Section {
                    if passwordConfigured {
                        SecureField(L("当前登录密码"), text: $closePassword)
                            .font(NativeTheme.font())
                            .frame(minHeight: 26)
                            .textContentType(.password)
                            .accessibilityLabel(L("当前登录密码"))
                            .accessibilityIdentifier("account.close.password")
                    }
                    TextField(hint, text: $closeConfirmation)
                        .font(NativeTheme.font())
                        .frame(minHeight: 26)
                        .accessibilityLabel(hint)
                        .accessibilityIdentifier("account.close.confirmation")
                } header: {
                    Text(L("安全验证"))
                } footer: {
                    VStack(alignment: .leading, spacing: 6) {
                        Text(needsApple ? hint + " " + (NativeAppleSignInCoordinator.available
                             ? copy.appleRequired : copy.appleUnavailable) : hint)
                            .font(NativeTheme.font(12, relativeTo: .caption))
                            .foregroundStyle(store.isColorfulModeActive ? NativeTheme.secondaryOnColorful : NativeTheme.secondary)
                        if !closeError.isEmpty {
                            Text(closeError)
                                .font(NativeTheme.font(12, relativeTo: .caption))
                                .foregroundStyle(Color(uiColor: .systemRed))
                                .accessibilityIdentifier("account.close.error")
                        }
                    }
                }

                Section {
                    Button(role: .destructive) {
                        guard canSubmit else { return }
                        erasureConfirmation.review(scope: scope, now: .now)
                        showFinalConfirmation = true
                    } label: {
                        HStack {
                            Spacer(minLength: 0)
                            Text(L("继续注销"))
                                .font(NativeTheme.font().weight(.semibold))
                                .foregroundStyle(canSubmit ? Color(uiColor: .systemRed) : NativeTheme.muted)
                            Spacer(minLength: 0)
                        }
                        .frame(minHeight: 26)
                        .contentShape(Rectangle())
                    }
                    .disabled(!canSubmit)
                    .accessibilityIdentifier("account.deletion.review")
                }
            }
            .disabled(busy)
            .textInputAutocapitalization(.never)
            .disableAutocorrection(true)
            .navigationTitle(title)
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button(L("取消")) { isPresented = false }
                        .disabled(busy)
                }
            }
        }
        .navigationViewStyle(.stack)
        .interactiveDismissDisabled(busy)
        .font(NativeTheme.font())
        .foregroundStyle(NativeTheme.ink)
        .tint(NativeTheme.ink)
        .onAppear {
            closePassword = ""; closeConfirmation = ""; closeError = ""
        }
        .confirmationDialog(L("再次确认注销账号？"), isPresented: $showFinalConfirmation, titleVisibility: .visible) {
            Button(L("确认注销"), role: .destructive) { submit() }
                .accessibilityIdentifier("account.deletion.finalConfirm")
            Button(L("取消"), role: .cancel) { erasureConfirmation.cancel() }
        } message: {
            Text(L("接受申请后无法继续登录。确认注销后不能撤回。"))
        }
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.didBecomeActiveNotification)) { _ in
            appIsActive = true
        }
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.didEnterBackgroundNotification)) { _ in
            appIsActive = false
            showFinalConfirmation = false
            erasureConfirmation.cancel()
            if !busy { closePassword = ""; closeConfirmation = "" }
        }
        .onChange(of: store.account?.scope) { current in
            if current != scope {
                showFinalConfirmation = false
                erasureConfirmation.cancel()
                if !busy { isPresented = false }
            }
        }
        .onDisappear {
            actionTask?.cancel()
            erasureConfirmation.cancel()
            closePassword = ""; closeConfirmation = ""; closeError = ""
        }
    }

    private func submit() {
        guard canSubmit, erasureConfirmation.take(scope: store.account?.scope, now: .now) else {
            erasureConfirmation.cancel()
            return
        }
        let currentPassword = passwordConfigured ? closePassword : ""
        let confirmation = closeConfirmation.trimmingCharacters(in: .whitespacesAndNewlines)
        let expectedScope = scope
        guard store.account?.scope == expectedScope else { return }
        busy = true
        closeError = ""
        actionTask = Task {
            defer { busy = false }
            do {
                var args = expectedScope.bridgeArguments
                args["currentPassword"] = currentPassword
                args["confirmation"] = confirmation
                if needsApple {
                    guard let credential = try await NativeAppleSignInCoordinator.authorize("delete", store: store, arguments: expectedScope.bridgeArguments) else {
                        return
                    }
                    args["identityToken"] = credential.identityToken
                    args["nonce"] = credential.nonce
                    if let authCode = credential.authorizationCode, !authCode.isEmpty {
                        args["authorizationCode"] = authCode
                    }
                }
                guard !Task.isCancelled, appIsActive, store.account?.scope == expectedScope else { return }
                args["reviewDays"] = options.reviewDays
                let result: NativeRemovalResult = try await store.request("settings.account.deletion.submit", args)
                if result.status != "unknown" && result.status != "rejected" { NativeAppleCredentialStore.forget(expectedScope) }
                guard !Task.isCancelled else { return }
                // Managed completion publishes canonical signed-out status even if this sheet disappears.
                closePassword = ""; closeConfirmation = ""; closeError = ""
                onClosed(result)
                isPresented = false
            } catch {
                if !Task.isCancelled { closeError = error.localizedDescription }
            }
        }
    }
}

struct NativeAppleLinkSheet: View {
    enum Mode: String, Identifiable {
        case bind, unbind
        var id: String { rawValue }
    }

    @ObservedObject var store: NativeStore
    let mode: Mode
    let scope: NativeAccountScope
    var onDismiss: () -> Void
    var onCompleted: (String) -> Void

    @State private var currentPassword = ""
    @State private var busy = false
    @State private var error = ""
    @State private var actionTask: Task<Void, Never>?

    private var passwordConfigured: Bool { store.account?.user?.passwordConfigured ?? true }
    private var canSubmit: Bool {
        !busy && store.account?.scope == scope && passwordConfigured && NativeAccountSecurityPolicy.isPassword(currentPassword)
    }

    var body: some View {
        NavigationView {
            NativeForm {
                Section {
                    Text(mode == .bind
                         ? L("绑定后可直接使用 Apple ID 登录当前账号。")
                         : L("解绑后将无法再使用此 Apple ID 直接登录当前账号。"))
                        .font(NativeTheme.font(13))
                        .foregroundStyle(NativeTheme.secondary)
                }

                if passwordConfigured {
                    Section {
                        SecureField(L("当前登录密码"), text: $currentPassword)
                            .font(NativeTheme.font())
                            .textContentType(.password)
                            .accessibilityIdentifier("account.apple.password")
                    } header: {
                        Text(L("安全验证"))
                    }
                } else {
                    Section {
                        Text(mode == .bind
                             ? L("请先设置登录密码后再绑定 Apple ID。")
                             : L("请先设置登录密码后再解绑 Apple ID，以免无法登录。"))
                            .font(NativeTheme.font(12, relativeTo: .caption))
                            .foregroundStyle(NativeTheme.secondary)
                    } header: {
                        Text(L("安全验证"))
                    }
                }

                if !error.isEmpty {
                    Section {
                        Text(error)
                            .font(NativeTheme.font(12, relativeTo: .caption))
                            .foregroundStyle(Color(uiColor: .systemRed))
                            .accessibilityIdentifier("account.apple.error")
                    }
                }

                Section {
                    Button(role: mode == .unbind ? .destructive : nil) {
                        submit()
                    } label: {
                        HStack {
                            Spacer(minLength: 0)
                            Text(submitTitle)
                                .font(NativeTheme.font().weight(.semibold))
                                .foregroundStyle(submitTint)
                            Spacer(minLength: 0)
                        }
                        .frame(minHeight: 26)
                        .contentShape(Rectangle())
                    }
                    .disabled(!canSubmit)
                    .accessibilityIdentifier(mode == .bind ? "account.apple.bind.confirm" : "account.apple.unbind.confirm")
                }
            }
            .disabled(busy)
            .textInputAutocapitalization(.never)
            .disableAutocorrection(true)
            .navigationTitle(mode == .bind ? L("绑定 Apple ID") : L("解绑 Apple ID"))
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button(L("取消")) { onDismiss() }.disabled(busy)
                }
            }
        }
        .navigationViewStyle(.stack)
        .interactiveDismissDisabled(busy)
        .font(NativeTheme.font())
        .foregroundStyle(NativeTheme.ink)
        .tint(NativeTheme.ink)
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.willResignActiveNotification)) { _ in
            if !busy { currentPassword = "" }
        }
        .onChange(of: store.account?.scope) { current in
            if current != scope {
                actionTask?.cancel()
                currentPassword = ""
                if !busy { onDismiss() }
            }
        }
        .onDisappear {
            actionTask?.cancel()
            currentPassword = ""
        }
    }

    private var submitTitle: String {
        if busy { return mode == .bind ? L("正在绑定 Apple ID…") : L("正在解绑 Apple ID…") }
        return mode == .bind ? L("绑定 Apple ID") : L("确认解绑")
    }

    private var submitTint: Color {
        guard canSubmit else { return NativeTheme.muted }
        return mode == .unbind ? Color(uiColor: .systemRed) : Color(uiColor: .systemBlue)
    }

    private func submit() {
        guard canSubmit, let expectedScope = store.account?.scope else { return }
        let password = currentPassword
        busy = true
        error = ""
        actionTask = Task {
            defer { busy = false }
            do {
                if mode == .bind {
                    guard let credential = try await NativeAppleSignInCoordinator.authorize(
                        "bind", store: store, arguments: expectedScope.bridgeArguments) else {
                        return
                    }
                    guard !Task.isCancelled, store.account?.scope == expectedScope else { return }
                    let args = credential.bridgeArguments.merging(["currentPassword": password]) { _, value in value }
                        .merging(expectedScope.bridgeArguments) { _, value in value }
                    let _: AccountStatus = try await store.request("settings.account.apple.bind", args)
                    guard !Task.isCancelled, store.account?.scope == expectedScope else { return }
                    currentPassword = ""
                    onCompleted(L("Apple ID 绑定成功。"))
                    onDismiss()
                } else {
                    let args = expectedScope.bridgeArguments.merging(["currentPassword": password]) { _, v in v }
                    let _: AccountStatus = try await store.request("settings.account.apple.unbind", args)
                    guard !Task.isCancelled, store.account?.scope == expectedScope else { return }
                    currentPassword = ""
                    onCompleted(L("已解绑 Apple ID。"))
                    onDismiss()
                }
            } catch {
                if !Task.isCancelled { self.error = error.localizedDescription }
            }
        }
    }
}

import SwiftUI

/// Signed-out sign-in and registration surface. It mirrors the compact
/// account typography: one centred masthead, a two-option mode switch, a
/// single inset field card, one primary action and an optional Apple action.
struct NativeAccountAuthView: View {
    @ObservedObject var store: NativeStore
    let serverUrl: String
    let loading: Bool
    let fullBeta: Bool
    var loadError = ""
    var showDeletionProgress: (() -> Void)?

    @Environment(\.dismiss) private var dismiss
    @Environment(\.colorScheme) private var colorScheme
    @State private var register = false
    @State private var username = ""
    @State private var email = ""
    @State private var password = ""
    @State private var confirmation = ""
    @State private var registration = NativeRegistrationPolicy()
    @State private var registrationCode = ""
    @State private var registrationNow = Date()
    @State private var obscured = false
    @State private var resetMode = false
    @State private var resetCode = ""
    @State private var resetPassword = ""
    @State private var resetConfirmation = ""
    @State private var resetFlow = NativePasswordResetFlow()
    @State private var showPassword = false
    @State private var showConfirmation = false
    @State private var showResetPassword = false
    @State private var showResetConfirmation = false
    @State private var busy = false
    @State private var status = ""
    @State private var actionTask: Task<Void, Never>?
    @FocusState private var focusedInput: NativeAccountInput?
    @State private var codeFocusRequest = 0

    private var countdownDeadline: Date? {
        let resetUntil = resetFlow.blockedUntil(resetScope, resend: resetMode, now: registrationNow)
        let latest = max(registration.resendAt, resetUntil)
        return latest > registrationNow ? latest : nil
    }

    private var activeServerUrl: String { store.account?.serverUrl ?? serverUrl }
    private var region: Int { store.account?.region ?? NativeAccountRegionPolicy.internationalRegion }
    private var accountAvailable: Bool { store.account != nil && store.isAccountAvailable(for: region) }
    private var registrationAvailable: Bool { store.isRegistrationAvailable(for: region) }
    private var showInvitationNotice: Bool {
        fullBeta && !resetMode && store.account?.region == NativeAccountRegionPolicy.internationalRegion
    }
    private var displayStatus: String {
        guard !busy else { return "" }
        return status.isEmpty ? loadError : status
    }

    var body: some View {
        ScrollView {
            VStack(spacing: 0) {
                header
                modeSwitch
                    .padding(.top, 22)
                if store.account?.requiresDataRestart == true {
                    Text(L("区域已切换，请重新打开应用后使用该区域的独立书库和同步。"))
                        .font(NativeTheme.font(12, relativeTo: .caption))
                        .foregroundStyle(NativeTheme.warning)
                        .accessibilityIdentifier("account.restart")
                        .padding(.top, 8)
                }
                fieldCard
                    .disabled(busy || !accountAvailable)
                    .opacity(accountAvailable ? 1 : 0.55)
                    .padding(.top, 18)
                secondaryAction
                    .padding(.top, showInvitationNotice ? 0 : 10)
                if register && !registrationAvailable {
                    Text(L("注册暂未上线") + "\n" + L("本地阅读和备份免费。试用期内与永久买断享有相同的多端同步功能。"))
                        .font(NativeTheme.font(12.5, relativeTo: .caption))
                        .foregroundStyle(NativeTheme.warning)
                        .multilineTextAlignment(.center)
                        .fixedSize(horizontal: false, vertical: true)
                        .accessibilityIdentifier("account.registrationUnavailable")
                        .padding(.top, 12)
                }
                if !displayStatus.isEmpty {
                    Text(displayStatus)
                        .font(NativeTheme.font(12.5, relativeTo: .caption))
                        .foregroundStyle(NativeTheme.secondary)
                        .multilineTextAlignment(.center)
                        .fixedSize(horizontal: false, vertical: true)
                        .accessibilityIdentifier("account.status")
                        .padding(.top, 12)
                }
                primaryButton
                    .padding(.top, showInvitationNotice ? 6 : 18)
                if NativeAppleSignInCoordinator.available && !resetMode && accountAvailable && (!register || registrationAvailable) {
                    if showInvitationNotice {
                        Text(L("使用 Apple 隐藏邮箱注册时，转发地址须与受邀邮箱一致。建议先用受邀邮箱注册，再绑定 Apple ID。"))
                            .font(NativeTheme.font(12.5, relativeTo: .caption))
                            .foregroundStyle(store.isColorfulModeActive ? NativeTheme.secondaryOnColorful : NativeTheme.secondary)
                            .multilineTextAlignment(.center)
                            .fixedSize(horizontal: false, vertical: true)
                            .accessibilityIdentifier("account.apple.invitation")
                            .padding(.top, 16)
                    } else {
                        orDivider.padding(.top, 20)
                    }
                    appleButton
                        .padding(.top, showInvitationNotice ? 10 : 16)
                }
                if let showDeletionProgress, !register, !resetMode {
                    Button(L("注销进度"), action: showDeletionProgress)
                        .frame(minHeight: 44).disabled(busy || loading)
                        .accessibilityIdentifier("account.deletion.status")
                }
                legalFooter
                    .padding(.top, 18)
                    .padding(.bottom, 28)
            }
            .padding(.horizontal, 24)
            .padding(.top, 16)
            .background {
                Color.clear.contentShape(Rectangle()).onTapGesture { focusedInput = nil }
            }
        }
        .scrollDismissesKeyboardIfAvailable()
        .background(background)
        .textInputAutocapitalization(.never)
        .disableAutocorrection(true)
        .opacity(obscured ? 0 : 1)
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.willResignActiveNotification)) { _ in
            maskPasswords(); obscured = true
        }
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.didBecomeActiveNotification)) { _ in obscured = false }
        .onChange(of: busy) { if $0 { focusedInput = nil; maskPasswords() } }
        .onChange(of: codeFocusRequest) { _ in
            // The request has finished and the fields are enabled in this update.
            // Never queue delayed focus that could override a later tap.
            if !busy, register, registration.pending != nil, focusedInput == nil {
                focusedInput = .registrationCode
            }
        }
        .disabled(loading)
        .id("account.signed-out")
        .task(id: countdownDeadline) {
            let deadline = countdownDeadline
            let now = Date()
            registrationNow = now
            guard let deadline = deadline, deadline > now else { return }
            while !Task.isCancelled, Date() < deadline {
                do { try await Task.sleep(nanoseconds: 1_000_000_000) }
                catch { return }
                guard !Task.isCancelled else { return }
                registrationNow = Date()
            }
        }
        .onChange(of: email) { _ in invalidatePendingIfNeeded() }
        .onChange(of: username) { _ in invalidatePendingIfNeeded() }
        .onChange(of: resetScope) { _ in
            if resetMode { cancelReset() }
        }
        .onChange(of: password) { _ in invalidatePendingIfNeeded() }
        .onChange(of: confirmation) { _ in invalidatePendingIfNeeded() }
        .onDisappear {
            focusedInput = nil
            actionTask?.cancel()
            clearSecrets()
        }
    }

    private var background: some View {
        Group {
            if store.isColorfulModeActive {
                NativeAmbientBackground()
            } else {
                NativeTheme.page
                    .overlay(Color.black.opacity(colorScheme == .dark ? 0 : 0.025))
                    .ignoresSafeArea()
            }
        }
    }

    private var header: some View {
        VStack(spacing: 10) {
            Text("Libzora")
                .font(NativeTheme.font(32, relativeTo: .largeTitle, useSystem: true).weight(.bold))
                .foregroundStyle(NativeTheme.ink)
                .accessibilityAddTraits(.isHeader)
            Text(subtitle)
                .font(NativeTheme.font(13.5, relativeTo: .subheadline))
                .foregroundStyle(store.isColorfulModeActive ? NativeTheme.secondaryOnColorful : NativeTheme.secondary)
                .multilineTextAlignment(.center)
                .fixedSize(horizontal: false, vertical: true)
        }
        .frame(maxWidth: .infinity)
    }

    private var subtitle: String {
        if resetMode { return L("输入发送到注册邮箱的验证码，然后设置新密码。") }
        if showInvitationNotice { return L("账号仅向受邀用户开放，无需登录即可本地阅读。") }
        return register ? L("创建账号，开启阅读之旅") : L("登录你的个人数字书库")
    }

    private var modeSwitch: some View {
        // Use the same native segmented control as the shelf's quick filters.
        // UIKit owns the Liquid Glass selection, sliding animation and drag tracking.
        Picker(L("账号操作"), selection: Binding(get: { register }, set: changeMode)) {
            Text(L("登录")).tag(false)
            Text(L("注册")).tag(true)
        }
        .pickerStyle(.segmented)
        .accessibilityIdentifier("account.mode")
        .disabled(resetMode || busy)
        .opacity(resetMode ? 0.5 : 1)
    }

    private var fieldCard: some View {
        VStack(spacing: 0) {
            if resetMode {
                textRow(icon: "envelope", placeholder: L("邮箱或用户名"), text: $username,
                        identifier: "account.usernameField", input: .identifier, next: .resetCode)
                rowDivider
                textRow(icon: "number", placeholder: L("邮箱验证码"), text: $resetCode,
                        identifier: "account.reset.code", input: .resetCode, next: .password(shown: showResetPassword))
                rowDivider
                secureRow(icon: "lock", placeholder: L("新密码（8–128 位）"), text: $resetPassword,
                          shown: $showResetPassword, identifier: "account.reset.password",
                          next: .confirmation(shown: showResetConfirmation), contentType: .newPassword)
                rowDivider
                secureRow(icon: "lock", placeholder: L("确认新密码"), text: $resetConfirmation,
                          shown: $showResetConfirmation, identifier: "account.reset.confirmation",
                          confirmation: true, contentType: .newPassword)
            } else if register {
                if !registration.isResumed {
                    textRow(icon: "person", placeholder: L("用户名"), text: $username,
                            identifier: "account.usernameField", input: .username, next: .email)
                    rowDivider
                }
                textRow(icon: "envelope", placeholder: L("邮箱地址"), text: $email,
                        identifier: "account.emailField", input: .email,
                        next: registration.isResumed ? .registrationCode : .password(shown: showPassword))
                if !registration.isResumed {
                    rowDivider
                    secureRow(icon: "lock", placeholder: L("设置密码（8–128 个字符）"), text: $password,
                              shown: $showPassword, identifier: "account.password",
                              next: .confirmation(shown: showConfirmation), contentType: .newPassword)
                    rowDivider
                    secureRow(icon: "lock", placeholder: L("再次确认密码"), text: $confirmation,
                              shown: $showConfirmation, identifier: "account.confirmation", confirmation: true,
                              next: registration.pending == nil ? nil : .registrationCode, contentType: .newPassword)
                }
                rowDivider
                registrationCodeRow
            } else {
                textRow(icon: "envelope", placeholder: L("邮箱或用户名"), text: $username,
                        identifier: "account.usernameField", input: .identifier, next: .password(shown: showPassword))
                rowDivider
                secureRow(icon: "lock", placeholder: L("密码"), text: $password,
                          shown: $showPassword, identifier: "account.password", contentType: .password)
            }
        }
        .background(NativeTheme.surface, in: RoundedRectangle(cornerRadius: 22, style: .continuous))
        .overlay {
            RoundedRectangle(cornerRadius: 22, style: .continuous)
                .stroke(NativeTheme.ink.opacity(colorScheme == .dark ? 0.10 : 0.055), lineWidth: 0.5)
        }
        .clipShape(RoundedRectangle(cornerRadius: 22, style: .continuous))
        .shadow(color: .black.opacity(colorScheme == .dark ? 0.12 : 0.035), radius: 16, y: 6)
    }

    private var rowDivider: some View {
        Rectangle()
            .fill(NativeTheme.ink.opacity(0.075))
            .frame(height: 0.5)
            .padding(.leading, 52)
            .padding(.trailing, 18)
    }

    private func textRow(icon: String, placeholder: String, text: Binding<String>, identifier: String,
                         input: NativeAccountInput, next: NativeAccountInput) -> some View {
        NativeAccountTextField(icon: icon, title: placeholder, text: text, identifier: identifier,
                               focus: $focusedInput, input: input, next: next)
    }

    private func secureRow(icon: String, placeholder: String, text: Binding<String>, shown: Binding<Bool>,
                           identifier: String, confirmation: Bool = false, next: NativeAccountInput? = nil,
                           contentType: UITextContentType) -> some View {
        NativeAccountPasswordField(icon: icon, title: placeholder, text: text, shown: shown,
                                   identifier: identifier, focus: $focusedInput, confirmation: confirmation,
                                   next: next, contentType: contentType)
    }

    private var registrationCodeRow: some View {
        NativeAccountFieldRow(icon: "checkmark.shield", focus: { focusedInput = .registrationCode }) {
            TextField("", text: $registrationCode,
                      prompt: Text(L("邮箱验证码")).foregroundColor(NativeTheme.secondary))
                .font(NativeTheme.font(15))
                .foregroundStyle(NativeTheme.ink)
                .nativeAccountPlainInput()
                .focused($focusedInput, equals: .registrationCode)
                .submitLabel(.done)
                .onSubmit { focusedInput = nil }
                // Do not rewrite marked text while the IME is composing.
                // NativeRegistrationPolicy validates ASCII digits before use.
                .accessibilityLabel(L("邮箱验证码"))
                .accessibilityIdentifier("account.registration.code")
            Button { sendRegistrationCode() } label: {
                Text(sendCodeTitle)
                    .font(NativeTheme.font(11.5, relativeTo: .caption))
                    .foregroundStyle(canSendCode ? NativeTheme.ink : NativeTheme.muted)
                    .lineLimit(1)
                    .minimumScaleFactor(0.72)
                    .padding(.horizontal, 10)
                    .frame(height: 30)
                    .background(NativeTheme.sunk, in: Capsule())
                    .overlay(Capsule().stroke(NativeTheme.strong.opacity(0.65), lineWidth: 0.5))
                    .contentShape(Capsule())
            }
            .buttonStyle(NativeAccountPressStyle())
            .disabled(!canSendCode)
            .accessibilityIdentifier("account.registration.resend")
        }
    }

    private var sendCodeTitle: String {
        let seconds = registration.resendSeconds(registrationNow)
        if seconds > 0 {
            return L("{0} 秒后重发").replacingOccurrences(of: "{0}", with: String(seconds))
        }
        return registration.pending == nil ? L("发送验证码") : L("重新发送验证码")
    }

    private var canSendCode: Bool {
        store.account != nil && !busy && !loading && accountAvailable && registrationAvailable && registration.canRequestCode(registrationNow)
    }

    @ViewBuilder private var secondaryAction: some View {
        HStack {
            let blockedUntil = resetFlow.blockedUntil(resetScope, resend: resetMode, now: registrationNow)
            if resetMode {
                Button { beginReset(resend: true) } label: {
                    Text(mailActionTitle(L("重新发送验证码"), until: blockedUntil))
                        .font(NativeTheme.font(13, relativeTo: .subheadline))
                        .foregroundStyle(NativeTheme.secondary)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .disabled(busy || loading || !accountAvailable || blockedUntil > registrationNow)
                .accessibilityIdentifier("account.reset.resend")
            } else if showInvitationNotice {
                Button { dismiss() } label: {
                    Text(L("以访客身份返回"))
                        .font(NativeTheme.font(13, relativeTo: .subheadline).weight(.medium))
                        .foregroundStyle(NativeTheme.ink)
                        .frame(minHeight: 44)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .disabled(busy)
                .accessibilityIdentifier("account.guest.back")
            }
            Spacer(minLength: 0)
            if resetMode {
                Button { cancelReset() } label: {
                    Text(L("返回登录"))
                        .font(NativeTheme.font(13, relativeTo: .subheadline))
                        .foregroundStyle(NativeTheme.secondary)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .disabled(busy)
                .accessibilityIdentifier("account.reset.cancel")
            } else if register && registration.isResumed {
                Button { invalidatePendingIfNeeded() } label: {
                    Text(L("返回修改注册信息"))
                        .font(NativeTheme.font(13, relativeTo: .subheadline))
                        .foregroundStyle(NativeTheme.secondary)
                        .frame(minHeight: 44)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .disabled(busy)
                .accessibilityIdentifier("account.registration.edit")
            } else if !register && accountAvailable {
                Button { beginReset() } label: {
                    Text(mailActionTitle(L("忘记密码？"), until: blockedUntil))
                        .font(NativeTheme.font(13, relativeTo: .subheadline))
                        .foregroundStyle(NativeTheme.secondary)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .disabled(busy || loading || blockedUntil > registrationNow)
                .accessibilityIdentifier("account.forgot")
            }
        }
        .frame(maxWidth: .infinity, minHeight: 18)
    }

    private var primaryButton: some View {
        Button { submit() } label: {
            Group {
                if busy {
                    ProgressView().tint(NativeTheme.page)
                        .accessibilityIdentifier("account.submit.loading")
                } else {
                    Text(primaryTitle)
                        .font(NativeAccountActionTypography.font())
                }
            }
            .foregroundStyle(NativeTheme.page)
            .frame(maxWidth: .infinity)
            .frame(height: 52)
            .background(NativeTheme.ink, in: Capsule())
            .shadow(color: .black.opacity(colorScheme == .dark ? 0 : 0.09), radius: 8, y: 3)
            .contentShape(Capsule())
        }
        .buttonStyle(NativeAccountPressStyle())
        .disabled(!primaryEnabled)
        .opacity(primaryEnabled || busy ? 1 : 0.5)
        .accessibilityLabel(primaryTitle)
        .accessibilityIdentifier(primaryIdentifier)
    }

    private var canResumeRegistration: Bool {
        register && registrationAvailable && registration.offersContinuation(
            email: email, code: registrationCode,
            hasNewCredentials: !username.isEmpty || !password.isEmpty || !confirmation.isEmpty)
    }

    private var primaryTitle: String {
        if resetMode { return L("重置密码") }
        if !accountAvailable { return L("暂未上线") }
        if canResumeRegistration { return L("继续注册") }
        if register && registration.isResumed { return L("确认注册") }
        return register ? (registrationAvailable ? L("注册") : L("注册暂未上线")) : L("登录")
    }

    private var primaryIdentifier: String {
        if resetMode { return "account.reset.submit" }
        if accountAvailable && register && registration.pending != nil { return "account.registration.confirm" }
        return "account.submit"
    }

    private var primaryEnabled: Bool {
        guard store.account != nil, !loading, !busy else { return false }
        if !accountAvailable { return false }
        if resetMode { return true }
        if register { return registrationAvailable }
        return true
    }

    private var orDivider: some View {
        HStack(spacing: 12) {
            Rectangle().fill(NativeTheme.divider).frame(height: 0.5)
            Text(L("或"))
                .font(NativeTheme.font(12, relativeTo: .caption))
                .foregroundStyle(NativeTheme.secondary)
            Rectangle().fill(NativeTheme.divider).frame(height: 0.5)
        }
    }

    private var appleButton: some View {
        NativeAppleSignInButton(
            registerMode: register && registrationAvailable,
            colorScheme: colorScheme,
            cornerRadius: 26
        ) { signInWithApple() }
        .frame(height: 52)
        .overlay(Capsule().stroke(NativeTheme.strong, lineWidth: 0.8).allowsHitTesting(false))
        .disabled(busy || loading || (register && !registrationAvailable))
    }

    private var legalFooter: some View {
        HStack(spacing: NativeLocalization.isCjk ? 0 : 4) {
            Text(L("继续使用即表示同意"))
            NavigationLink { NativeLegalDocumentPage(store: store, kind: .terms) } label: {
                Text(L("《用户协议》")).foregroundStyle(NativeTheme.ink)
            }
            Text(L("和"))
            NavigationLink { NativeLegalDocumentPage(store: store, kind: .privacy) } label: {
                Text(L("《隐私政策》")).foregroundStyle(NativeTheme.ink)
            }
        }
        .font(NativeTheme.font(11.5, relativeTo: .caption2))
        .foregroundStyle(NativeTheme.secondary)
        .lineLimit(1)
        .minimumScaleFactor(0.75)
        .frame(maxWidth: .infinity)
        .accessibilityElement(children: .contain)
    }

    private func changeMode(_ toRegister: Bool) {
        guard !busy, !resetMode else { return }
        focusedInput = nil
        maskPasswords()
        register = toRegister
        registration.invalidatePending(); registrationCode = ""
        password = ""; confirmation = ""
        resetMode = false; resetCode = ""; resetPassword = ""; resetConfirmation = ""
        status = ""
    }

    private func invalidatePendingIfNeeded() {
        guard registration.pending != nil else { return }
        registration.invalidatePending(); registrationCode = ""
        status = ""
    }

    private func submit() {
        guard !busy else { return }
        guard accountAvailable else { return }
        if resetMode { submitReset(); return }
        if register {
            if registration.pending != nil { confirmRegistration() }
            else if canResumeRegistration { resumeRegistration() }
            else { beginRegistration() }
        } else {
            login()
        }
    }

    private func resumeRegistration() {
        guard !busy, canResumeRegistration, let account = store.account else { return }
        let address = email.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !address.isEmpty else { status = L("请输入有效的邮箱地址。"); return }
        let args: [String: Any] = [
            "serverUrl": activeServerUrl, "email": address, "region": region,
            "expectedSessionGeneration": account.sessionGeneration ?? 0
        ]
        busy = true; status = ""
        actionTask = Task {
            defer { busy = false }
            do {
                let pending: NativeRegistrationPending = try await store.request("settings.account.register.resume", args)
                guard !Task.isCancelled, canResumeRegistration,
                      address == email.trimmingCharacters(in: .whitespacesAndNewlines),
                      account.sessionGeneration == store.account?.sessionGeneration else { return }
                registrationNow = Date()
                registration.update(pending, now: registrationNow, resumed: true)
                status = L("将使用上次填写的注册信息，请确认。")
            } catch {
                if !Task.isCancelled { status = error.localizedDescription }
            }
        }
    }

    private func beginRegistration() {
        guard !busy else { return }
        guard accountAvailable else { return }
        guard registrationAvailable else {
            status = L("注册暂未上线") + "\n" + L("本地阅读和备份免费。试用期内与永久买断享有相同的多端同步功能。")
            return
        }
        if let message = registrationValidationMessage() {
            status = message
            return
        }
        guard registration.canRequestCode(Date()) else {
            status = mailActionTitle(L("发送验证码"), until: registration.resendAt)
            return
        }
        let name = username.trimmingCharacters(in: .whitespacesAndNewlines)
        let address = email.trimmingCharacters(in: .whitespacesAndNewlines)
        busy = true; status = L("正在发送验证码…")
        let args: [String: Any] = [
            "serverUrl": activeServerUrl, "username": name, "email": address,
            "password": password, "confirmPassword": confirmation, "region": region, "expectedSessionGeneration": store.account?.sessionGeneration ?? 0
        ]
        actionTask = Task {
            defer { busy = false }
            do {
                let pending: NativeRegistrationPending = try await store.requestWithCaptcha("settings.account.register", args)
                guard !Task.isCancelled else { return }
                registrationNow = Date(); registration.update(pending, now: registrationNow)
                registrationCode = ""
                status = L("验证码发送请求已受理，请查收邮件。")
                codeFocusRequest += 1
            } catch is CancellationError {
                if !Task.isCancelled { status = "" }
            } catch {
                if !Task.isCancelled {
                    if let retry = (error as? NativeFailure)?.retryAfterSeconds {
                        registrationNow = Date(); registration.applyRetry(after: retry, now: registrationNow)
                    }
                    status = error.localizedDescription
                }
            }
        }
    }

    private func sendRegistrationCode() {
        guard canSendCode else { return }
        let now = Date()
        if registration.pending != nil && registration.remainingSeconds(now) == 0 {
            registration.clear()
        }
        if registration.pending == nil { beginRegistration() } else { resendRegistration() }
    }

    private func handleRegistrationFailure(_ error: Error) {
        if let code = (error as? NativeFailure)?.code,
           NativeRegistrationPolicy.endsRegistration(code) {
            registration.clear()
            registrationCode = ""
        }
        status = error.localizedDescription
    }

    private func resendRegistration() {
        guard accountAvailable else { return }
        guard !busy, let pending = registration.pending, registration.canResend(Date()) else { return }
        busy = true; status = L("正在发送验证码…")
        actionTask = Task {
            defer { busy = false }
            do {
                let renewed: NativeRegistrationPending = try await store.requestWithCaptcha(
                    "settings.account.register.resend", ["registrationId": pending.registrationId])
                guard !Task.isCancelled else { return }
                registrationNow = Date(); registration.update(renewed, now: registrationNow)
                registrationCode = ""
                status = L("验证码发送请求已受理，请查收邮件。")
                codeFocusRequest += 1
            } catch is CancellationError {
                if !Task.isCancelled { status = "" }
            } catch {
                if !Task.isCancelled {
                    if let retry = (error as? NativeFailure)?.retryAfterSeconds {
                        registrationNow = Date(); registration.applyRetry(after: retry, now: registrationNow)
                    }
                    handleRegistrationFailure(error)
                }
            }
        }
    }

    private func confirmRegistration() {
        guard accountAvailable else { return }
        guard !busy, let pending = registration.pending else { return }
        let now = Date()
        guard registration.canConfirm(registrationCode, now: now) else {
            status = registration.remainingSeconds(now) == 0
                ? L("注册验证已过期，请重新发送验证码。")
                : L("请输入邮件中的验证码。")
            return
        }
        busy = true; status = L("正在验证邮箱…")
        actionTask = Task {
            defer { busy = false }
            do {
                let revision = store.accountRevision
                let account: AccountStatus = try await store.request(
                    "settings.account.register.confirm",
                    ["registrationId": pending.registrationId, "code": registrationCode])
                guard !Task.isCancelled else { return }
                registration.clear(); registrationCode = ""; clearSecrets()
                store.acceptSnapshot(account, revision: revision); status = ""
            } catch {
                if !Task.isCancelled { handleRegistrationFailure(error) }
            }
        }
    }

    private func login() {
        guard !busy else { return }
        guard accountAvailable else { return }
        let identifier = username.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !identifier.isEmpty else { status = L("请输入有效的用户名或邮箱。"); return }
        guard !password.isEmpty else { status = L("密码需为 8–128 位，且不能全部为空格。"); return }
        busy = true; status = ""
        actionTask = Task {
            defer { busy = false; password = "" }
            do {
                let revision = store.accountRevision
                let account: AccountStatus = try await store.requestWithCaptcha(
                    "settings.account.login",
                    ["serverUrl": activeServerUrl, "username": identifier, "password": password, "region": region, "expectedSessionGeneration": store.account?.sessionGeneration ?? 0])
                guard !Task.isCancelled else { return }
                store.acceptSnapshot(account, revision: revision); status = ""; password = ""
            } catch is CancellationError {
                if !Task.isCancelled { status = "" }
            } catch {
                if !Task.isCancelled { status = error.localizedDescription }
            }
        }
    }

    private var resetScope: NativePasswordResetFlow.Scope {
        .init(region: region, serverUrl: activeServerUrl,
              sessionGeneration: store.account?.sessionGeneration ?? 0, username: username)
    }

    private func beginReset(resend: Bool = false) {
        guard accountAvailable else { return }
        guard !busy, !loading, !register, resend == resetMode else { return }
        let scope = resetScope
        let now = Date()
        guard !scope.identifier.isEmpty else { status = L("请输入有效的用户名或邮箱。"); return }
        if !resend && resetFlow.canResume(scope, now: now) {
            clearSecrets()
            resetMode = true; status = ""
            return
        }
        guard resetFlow.blockedUntil(scope, resend: resend, now: now) <= now else { return }
        busy = true; status = L("正在发送验证码…")
        actionTask = Task {
            defer { busy = false }
            do {
                let result: MessageResult = try await store.requestWithCaptcha(
                    "settings.account.reset.request",
                    ["serverUrl": scope.serverUrl, "username": scope.identifier, "region": scope.region,
                     "expectedSessionGeneration": scope.sessionGeneration])
                guard !Task.isCancelled, resetScope == scope else { return }
                let now = Date()
                registrationNow = now
                resetFlow.recordRequest(scope, accepted: true, retryAfter: result.retryAfterSeconds, now: now)
                if !resend { clearSecrets() }
                resetMode = true; resetCode = ""
                status = result.message
            } catch is CancellationError {
                if !Task.isCancelled { status = "" }
            } catch {
                guard !Task.isCancelled, resetScope == scope else { return }
                let now = Date()
                registrationNow = now
                resetFlow.recordRequest(scope, accepted: false,
                    retryAfter: (error as? NativeFailure)?.retryAfterSeconds, now: now)
                status = error.localizedDescription
            }
        }
    }

    private func submitReset() {
        guard !busy, resetMode else { return }
        guard accountAvailable else { return }
        let scope = resetScope
        guard resetFlow.canResume(scope, now: Date()) else {
            resetCode = ""; status = L("找回密码信息已变更，请重新获取验证码。")
            return
        }
        if !NativeAccountSecurityPolicy.passwordsMatch(resetPassword, resetConfirmation) {
            status = L("两次输入的密码不一致。")
            return
        }
        busy = true; status = L("正在重置密码…")
        actionTask = Task {
            defer { busy = false }
            do {
                guard resetScope == scope else { return }
                let result: MessageResult = try await store.request(
                    "settings.account.reset.confirm",
                    ["serverUrl": scope.serverUrl, "username": scope.identifier, "code": resetCode,
                     "newPassword": resetPassword, "confirmPassword": resetConfirmation])
                guard !Task.isCancelled, resetScope == scope else { return }
                resetFlow.expireCode()
                cancelReset(); status = result.message
            } catch {
                guard !Task.isCancelled, resetScope == scope else { return }
                if (error as? NativeFailure)?.code == "OTP_EXPIRED" {
                    resetFlow.expireCode(); resetCode = ""
                }
                status = error.localizedDescription
            }
        }
    }

    private func cancelReset() {
        resetMode = false
        clearSecrets()
        status = L("已返回登录。")
    }

    private func signInWithApple() {
        guard !busy else { return }
        guard accountAvailable else { return }
        if register && !registrationAvailable {
            status = L("注册暂未上线") + "\n" + L("本地阅读和备份免费。试用期内与永久买断享有相同的多端同步功能。")
            return
        }
        let scope: [String: Any] = ["region": region, "serverUrl": activeServerUrl, "expectedSessionGeneration": store.account?.sessionGeneration ?? 0]
        busy = true; status = ""
        actionTask = Task {
            defer { busy = false }
            do {
                guard let credential = try await NativeAppleSignInCoordinator.authorize("login", store: store, arguments: scope) else {
                    status = ""
                    return
                }
                guard !Task.isCancelled else { return }
                let args = credential.bridgeArguments.merging(scope) { _, v in v }
                let _: AccountStatus = try await store.request("settings.account.apple.login", args)
                guard !Task.isCancelled else { return }
                status = ""
            } catch {
                if !Task.isCancelled { status = error.localizedDescription }
            }
        }
    }

    private func registrationValidationMessage() -> String? {
        let address = email.trimmingCharacters(in: .whitespacesAndNewlines)
        if address.isEmpty { return L("请输入有效的邮箱地址。") }
        let name = username.trimmingCharacters(in: .whitespacesAndNewlines)
        if !NativeAccountSecurityPolicy.isUsername(name) {
            return L("用户名需为 3–32 位字母、数字、点、下划线或连字符。")
        }
        if !NativeAccountSecurityPolicy.isPassword(password) {
            return L("密码需为 8–128 位，且不能全部为空格。")
        }
        if !NativeAccountSecurityPolicy.passwordsMatch(password, confirmation) {
            return L("两次输入的密码不一致。")
        }
        return nil
    }

    private func mailActionTitle(_ original: String, until: Date) -> String {
        let seconds = Int(ceil(until.timeIntervalSince(registrationNow)))
        return seconds <= 0 ? original : L("{0} 秒后可重新发送").replacingOccurrences(of: "{0}", with: String(seconds))
    }

    private func maskPasswords() {
        showPassword = false; showConfirmation = false
        showResetPassword = false; showResetConfirmation = false
    }

    private func clearSecrets() {
        focusedInput = nil
        maskPasswords()
        password = ""; confirmation = ""
        resetCode = ""; resetPassword = ""; resetConfirmation = ""
    }
}

private extension View {
    @ViewBuilder func scrollDismissesKeyboardIfAvailable() -> some View {
        if #available(iOS 16.0, *) {
            scrollDismissesKeyboard(.interactively)
        } else {
            self
        }
    }
}

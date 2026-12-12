import SwiftUI

/// Signed-out sign-in and registration surface. It mirrors the compact
/// account typography: one centred masthead, a two-option mode switch, a
/// single inset field card, one primary action and an optional Apple action.
struct NativeAccountAuthView: View {
    @ObservedObject var store: NativeStore
    let serverUrl: String
    let loading: Bool
    var loadError = ""

    @Environment(\.colorScheme) private var colorScheme
    @Environment(\.dismiss) private var dismiss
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
    @State private var showingRegionUnavailableAlert = false
    @State private var notifiedInitialUnavailable = false
    @State private var busy = false
    @State private var status = ""
    @State private var actionTask: Task<Void, Never>?
    @FocusState private var codeFocused: Bool
    private let clock = Timer.publish(every: 1, on: .main, in: .common).autoconnect()

    private var activeServerUrl: String { store.account?.serverUrl ?? serverUrl }
    private var region: Int { store.account?.region ?? NativeAccountRegionPolicy.internationalRegion }
    private var accountAvailable: Bool { store.isAccountAvailable(for: region) }
    private var registrationAvailable: Bool { store.isRegistrationAvailable(for: region) }
    private var displayStatus: String { status.isEmpty ? loadError : status }

    var body: some View {
        ScrollView {
            VStack(spacing: 0) {
                header
                modeSwitch
                    .padding(.top, 22)
                regionRow
                    .padding(.top, 20)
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
                    .padding(.top, 10)
                if !accountAvailable {
                    Text(L("中国区账号注册与登录功能暂未上线，当前版本无需账号即可免费使用全部本地功能。"))
                        .font(NativeTheme.font(12.5, relativeTo: .caption))
                        .foregroundStyle(NativeTheme.warning)
                        .multilineTextAlignment(.center)
                        .fixedSize(horizontal: false, vertical: true)
                        .accessibilityIdentifier("account.regionUnavailable")
                        .padding(.top, 12)
                } else if register && !registrationAvailable {
                    Text(L("注册暂未上线") + "\n" + L("本地阅读和备份免费，多端同步需永久买断。"))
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
                    .padding(.top, 18)
                if NativeAppleSignInCoordinator.available && !resetMode && accountAvailable && (!register || registrationAvailable) {
                    orDivider
                        .padding(.top, 20)
                    appleButton
                        .padding(.top, 16)
                }
                legalFooter
                    .padding(.top, 18)
                    .padding(.bottom, 28)
            }
            .padding(.horizontal, 24)
            .padding(.top, 62)
        }
        .scrollDismissesKeyboardIfAvailable()
        .background(background)
        .overlay(alignment: .topLeading) {
            backCircle
                .padding(.leading, 20)
                .padding(.top, 8)
        }
        .textInputAutocapitalization(.never)
        .disableAutocorrection(true)
        .opacity(obscured ? 0 : 1)
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.willResignActiveNotification)) { _ in
            maskPasswords(); obscured = true
        }
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.didBecomeActiveNotification)) { _ in obscured = false }
        .onChange(of: busy) { if $0 { maskPasswords() } }
        .disabled(loading)
        .id("account.signed-out")
        .alert(L("中国区账号暂未上线"), isPresented: $showingRegionUnavailableAlert) {
            Button(L("好"), role: .cancel) {}
        } message: {
            Text(L("中国区账号注册与登录功能暂未上线。当前版本无需账号即可免费使用全部本地功能；如需使用账号功能，请切换到国际区。"))
        }
        .onAppear { notifyInitialUnavailableIfNeeded() }
        .onChange(of: loading) { _ in notifyInitialUnavailableIfNeeded() }
        .onReceive(clock) { registrationNow = $0 }
        .onChange(of: email) { _ in invalidatePendingIfNeeded() }
        .onChange(of: username) { _ in invalidatePendingIfNeeded() }
        .onChange(of: resetScope) { _ in
            if resetMode { cancelReset() }
        }
        .onChange(of: password) { _ in invalidatePendingIfNeeded() }
        .onChange(of: confirmation) { _ in invalidatePendingIfNeeded() }
        .onDisappear {
            actionTask?.cancel()
            clearSecrets()
        }
    }

    private var background: some View {
        Group {
            if store.preferences.colorfulMode {
                NativeAmbientBackground()
            } else {
                NativeTheme.page
                    .overlay(Color.black.opacity(colorScheme == .dark ? 0 : 0.025))
                    .ignoresSafeArea()
            }
        }
    }

    private var backCircle: some View {
        Button { dismiss() } label: {
            Image(systemName: "chevron.left")
                .font(.system(size: 16, weight: .semibold))
                .foregroundStyle(NativeTheme.ink)
                .frame(width: 38, height: 38)
                .background(NativeTheme.surface, in: Circle())
                .overlay(Circle().stroke(NativeTheme.divider.opacity(0.7), lineWidth: 0.5))
                .shadow(color: .black.opacity(0.10), radius: 8, y: 3)
        }
        .buttonStyle(.plain)
        .accessibilityLabel(L("返回"))
        .accessibilityIdentifier("account.back")
    }

    private var header: some View {
        VStack(spacing: 10) {
            Text("Libzora")
                .font(NativeTheme.font(32, relativeTo: .largeTitle, useSystem: true).weight(.bold))
                .foregroundStyle(NativeTheme.ink)
                .accessibilityAddTraits(.isHeader)
            Text(subtitle)
                .font(NativeTheme.font(13.5, relativeTo: .subheadline))
                .foregroundStyle(store.preferences.colorfulMode ? NativeTheme.secondaryOnColorful : NativeTheme.secondary)
                .multilineTextAlignment(.center)
                .fixedSize(horizontal: false, vertical: true)
        }
        .frame(maxWidth: .infinity)
    }

    private var subtitle: String {
        if resetMode { return L("输入发送到注册邮箱的验证码，然后设置新密码。") }
        if !accountAvailable { return L("中国区账号功能暂未上线，当前版本全部本地功能免费使用。") }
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

    private var regionRow: some View {
        HStack(spacing: 12) {
            Text(L("账号区域"))
                .font(NativeTheme.font(14).weight(.medium))
                .foregroundStyle(NativeTheme.ink)
            Spacer(minLength: 12)
            Menu {
                // Native selection state reserves the same checkmark gutter for
                // every row; an image in a button label offsets only the selected text.
                Picker(L("账号区域"), selection: Binding(get: { region }, set: selectRegion)) {
                    Text(L("中国区")).tag(0)
                    Text(L("国际区")).tag(1)
                }
                .labelsHidden()
            } label: {
                HStack(spacing: 8) {
                    Image(systemName: "globe")
                        .font(.system(size: 12, weight: .regular))
                        .foregroundStyle(NativeTheme.secondary)
                        .accessibilityHidden(true)
                    Text(region == 0 ? L("中国区") : L("国际区"))
                        .font(NativeTheme.font(14))
                        .foregroundStyle(NativeTheme.ink)
                    Image(systemName: "chevron.down")
                        .font(.system(size: 10, weight: .semibold))
                        .foregroundStyle(NativeTheme.secondary)
                }
                .padding(.horizontal, 14)
                .frame(height: 36)
                .modifier(NativeLiquidGlassSurface(shape: Capsule(), tint: NativeTheme.surface.opacity(0.35)))
                .contentShape(Capsule())
            }
            .disabled(loading || busy)
            .accessibilityIdentifier("account.region")
            .accessibilityLabel(L("账号区域"))
            .accessibilityValue(region == 0 ? L("中国区") : L("国际区"))
        }
        .frame(minHeight: 36)
    }

    private var fieldCard: some View {
        VStack(spacing: 0) {
            if resetMode {
                textRow(icon: "envelope", placeholder: L("邮箱或用户名"), text: $username,
                        identifier: "account.usernameField")
                rowDivider
                textRow(icon: "number", placeholder: L("邮箱验证码"), text: $resetCode,
                        identifier: "account.reset.code", contentType: .oneTimeCode, keyboard: .numberPad)
                rowDivider
                secureRow(icon: "lock", placeholder: L("新密码（8–128 位）"), text: $resetPassword,
                          shown: $showResetPassword, identifier: "account.reset.password", contentType: .newPassword)
                rowDivider
                secureRow(icon: "lock", placeholder: L("确认新密码"), text: $resetConfirmation,
                          shown: $showResetConfirmation, identifier: "account.reset.confirmation", contentType: .newPassword)
            } else if register {
                if !registration.isResumed {
                    textRow(icon: "person", placeholder: L("用户名"), text: $username,
                            identifier: "account.usernameField", contentType: .username)
                    rowDivider
                }
                textRow(icon: "envelope", placeholder: L("邮箱地址"), text: $email,
                        identifier: "account.emailField", contentType: .emailAddress, keyboard: .emailAddress)
                rowDivider
                registrationCodeRow
                if !registration.isResumed {
                    rowDivider
                    secureRow(icon: "lock", placeholder: L("设置密码（8–128 个字符）"), text: $password,
                              shown: $showPassword, identifier: "account.password", contentType: .newPassword)
                    rowDivider
                    secureRow(icon: "lock", placeholder: L("再次确认密码"), text: $confirmation,
                              shown: $showConfirmation, identifier: "account.confirmation", contentType: .newPassword)
                }
            } else {
                textRow(icon: "envelope", placeholder: L("邮箱或用户名"), text: $username,
                        identifier: "account.usernameField")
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
                         contentType: UITextContentType? = nil, keyboard: UIKeyboardType = .default) -> some View {
        NativeAccountTextField(icon: icon, title: placeholder, text: text, identifier: identifier,
                               contentType: contentType, keyboard: keyboard)
    }

    private func secureRow(icon: String, placeholder: String, text: Binding<String>, shown: Binding<Bool>,
                           identifier: String, contentType: UITextContentType? = nil) -> some View {
        NativeAccountPasswordField(icon: icon, title: placeholder, text: text, shown: shown,
                                   identifier: identifier, contentType: contentType)
    }

    private var registrationCodeRow: some View {
        NativeAccountFieldRow(icon: "checkmark.shield") {
            TextField("", text: $registrationCode,
                      prompt: Text(L("邮箱验证码")).foregroundColor(NativeTheme.secondary))
                .font(NativeTheme.font(15))
                .foregroundStyle(NativeTheme.ink)
                .keyboardType(.numberPad)
                .textContentType(.oneTimeCode)
                .focused($codeFocused)
                .onChange(of: registrationCode) { value in
                    registrationCode = String(value.filter { $0.isASCII && $0.isNumber }.prefix(8))
                }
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
            HStack(spacing: 9) {
                if busy { ProgressView().tint(NativeTheme.page) }
                Text(primaryTitle)
                    .font(NativeAccountActionTypography.font())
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
        .opacity(primaryEnabled ? 1 : 0.5)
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
        if !accountAvailable { return true }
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

    private func notifyInitialUnavailableIfNeeded() {
        guard !loading, !notifiedInitialUnavailable, !accountAvailable, store.account?.isLoggedIn != true else { return }
        notifiedInitialUnavailable = true
        showingRegionUnavailableAlert = true
    }

    private func showChinaUnavailableDialog() {
        showingRegionUnavailableAlert = true
    }

    private func changeMode(_ toRegister: Bool) {
        guard !busy, !resetMode else { return }
        maskPasswords()
        register = toRegister
        codeFocused = false
        registration.invalidatePending(); registrationCode = ""
        password = ""; confirmation = ""
        resetMode = false; resetCode = ""; resetPassword = ""; resetConfirmation = ""
        status = ""
        if !loading && !accountAvailable && register {
            showChinaUnavailableDialog()
        }
    }

    private func invalidatePendingIfNeeded() {
        guard registration.pending != nil else { return }
        registration.invalidatePending(); registrationCode = ""
        status = ""
    }

    private func submit() {
        guard !busy else { return }
        guard accountAvailable else { showingRegionUnavailableAlert = true; return }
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
        guard accountAvailable else { showingRegionUnavailableAlert = true; return }
        guard registrationAvailable else {
            status = L("注册暂未上线") + "\n" + L("本地阅读和备份免费，多端同步需永久买断。")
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
                focusRegistrationCode()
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

    private func focusRegistrationCode() {
        // Focus after the request task finishes and SwiftUI re-enables the field.
        let pendingId = registration.pending?.registrationId
        codeFocused = false
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.2) {
            guard !busy, register, let pendingId, registration.pending?.registrationId == pendingId else { return }
            codeFocused = true
        }
    }

    private func sendRegistrationCode() {
        guard canSendCode else { return }
        if registration.pending != nil && registration.remainingSeconds(registrationNow) == 0 {
            registration.clear()
        }
        if registration.pending == nil { beginRegistration() } else { resendRegistration() }
    }

    private func resendRegistration() {
        guard accountAvailable else { showingRegionUnavailableAlert = true; return }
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
                focusRegistrationCode()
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

    private func confirmRegistration() {
        guard accountAvailable else { showingRegionUnavailableAlert = true; return }
        guard !busy, let pending = registration.pending else { return }
        guard registration.canConfirm(registrationCode, now: registrationNow) else {
            status = registration.remainingSeconds(registrationNow) == 0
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
                if !Task.isCancelled { status = error.localizedDescription }
            }
        }
    }

    private func login() {
        guard !busy else { return }
        guard accountAvailable else { showingRegionUnavailableAlert = true; return }
        let identifier = username.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !identifier.isEmpty else { status = L("请输入有效的用户名或邮箱。"); return }
        guard !password.isEmpty else { status = L("密码需为 8–128 位，且不能全部为空格。"); return }
        busy = true; status = L("正在登录…")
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
        guard accountAvailable else { showingRegionUnavailableAlert = true; return }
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
                resetFlow.recordRequest(scope, accepted: true, retryAfter: result.retryAfterSeconds, now: Date())
                if !resend { clearSecrets() }
                resetMode = true; resetCode = ""
                status = result.message
            } catch is CancellationError {
                if !Task.isCancelled { status = "" }
            } catch {
                guard !Task.isCancelled, resetScope == scope else { return }
                resetFlow.recordRequest(scope, accepted: false,
                    retryAfter: (error as? NativeFailure)?.retryAfterSeconds, now: Date())
                status = error.localizedDescription
            }
        }
    }

    private func submitReset() {
        guard !busy, resetMode else { return }
        guard accountAvailable else { showingRegionUnavailableAlert = true; return }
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

    private func selectRegion(_ selected: Int) {
        guard !loading, !busy, selected != region else { return }
        busy = true
        registration.clear(); registrationCode = ""
        maskPasswords()
        username = ""; email = ""; password = ""; confirmation = ""
        resetMode = false; resetCode = ""; resetPassword = ""; resetConfirmation = ""
        resetFlow = NativePasswordResetFlow(); status = ""
        actionTask = Task {
            defer { busy = false }
            do {
                let revision = store.accountRevision
                let account: AccountStatus = try await store.request("settings.account.select", ["region": selected])
                guard !Task.isCancelled else { return }
                store.acceptSnapshot(account, revision: revision)
                try await store.reloadAccount(validate: true)
                guard !Task.isCancelled, let validated = store.account else { return }
                if !store.isAccountAvailable(for: validated.region), !validated.isLoggedIn {
                    notifiedInitialUnavailable = true
                    showChinaUnavailableDialog()
                }
            } catch {
                if !Task.isCancelled {
                    try? await store.reloadAccount()
                    status = error.localizedDescription
                    if !store.isAccountAvailable(for: selected) {
                        showChinaUnavailableDialog()
                    }
                }
            }
        }
    }

    private func signInWithApple() {
        guard !busy else { return }
        guard accountAvailable else { showingRegionUnavailableAlert = true; return }
        if register && !registrationAvailable {
            status = L("注册暂未上线") + "\n" + L("本地阅读和备份免费，多端同步需永久买断。")
            return
        }
        let scope: [String: Any] = ["region": region, "serverUrl": activeServerUrl, "expectedSessionGeneration": store.account?.sessionGeneration ?? 0]
        busy = true; status = L("正在通过 Apple 登录…")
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

import AuthenticationServices
import SwiftUI
import UIKit

struct NativeRemovalResult: Decodable {
    let message: String
    let status: String?
}

struct NativeRemovalOptions: Decodable {
    struct Copy: Decodable {
        let disableTitle, disableToken, disableWarning: String
        let deleteTitle, deleteToken, deleteWarning, appleRequired, appleUnavailable, checkStatus, confirmHint: String
    }
    let reviewDays: Int
    let serverDisabled: Bool?
    let hasReceipt: Bool
    let text: Copy
}

struct NativeAccountPage: View {
    @ObservedObject var store: NativeStore
    // NativeShell is embedded in UIHostingController, like the reader's speech
    // dock. SwiftUI scenePhase is not a reliable app-foreground signal here.
    @State private var membershipForeground = NativeMembershipForeground(
        uiKitIsBackground: UIApplication.shared.applicationState == .background)
    @ObservedObject private var membershipReads: NativeAccountMembershipReads

    init(store: NativeStore) {
        self.store = store
        self.membershipReads = store.membershipReads
    }
    @State private var serverUrl = ""
    @State private var verificationResendAt = Date.distantPast
    @State private var registrationNow = Date()
    @State private var emailCode = ""
    @State private var emailCodeSent = false
    @State private var emailBusy = false
    @State private var emailStatus = ""
    @State private var emailStatusIsError = false
    @State private var appleLinkSheetMode: NativeAppleLinkSheet.Mode?
    @State private var appleStatus = ""
    @State private var appleStatusIsError = false
    @State private var signOutScope: NativeAccountScope?
    @State private var accountLoadGeneration = 0
    @State private var showingEditProfile = false
    @State private var showingPasswordSheet = false
    @State private var showingCloseAccount = false
    @State private var didLoadAccountOnThisEntry = false
    @State private var loadedRemovalContext: RemovalContext?
    @State private var removal: NativeRemovalOptions?
    @State private var removalScope: NativeAccountScope?
    @State private var receiptCheckBusy = false
    @State private var showingDeletionProgress = false
    @State private var pendingDeletionResult: NativeRemovalResult?
    @State private var deletionProgressMessage = ""
    @State private var deletionProgressCanRefresh = true
    @State private var loading = true
    @State private var signingOut = false
    @State private var status = ""
    @State private var emailTask: Task<Void, Never>?

    private var emailCountdownDeadline: Date? {
        verificationResendAt > registrationNow ? verificationResendAt : nil
    }

    var body: some View {
        if let account = store.account, store.isAccountAvailable(for: account.region) {
            accountContent
        } else {
            Text(L("当前书库暂不支持账号服务，仍可在本地阅读。"))
                .padding()
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                .background(NativeAmbientBackground())
                .nativePageBar(title: "")
        }
    }

    private var accountContent: some View {
        Group {
            if store.account?.isLoggedIn == true {
                signedInForm
            } else {
                NativeAccountAuthView(store: store, serverUrl: serverUrl, loading: loading, fullBeta: fullBeta,
                                      loadError: status, showDeletionProgress: receiptAction)
            }
        }
        .nativePageBar(
            title: store.account?.isLoggedIn == true ? L("用户账号") : "",
            backIdentifier: "account.back"
        )
        .alert(L("退出登录？"),
               isPresented: Binding(get: { signOutScope != nil }, set: { if !$0 { signOutScope = nil } }),
               presenting: signOutScope) { scope in
            Button(L("退出登录"), role: .destructive) { signOut(scope) }
                .accessibilityIdentifier("account.logout.confirm")
            Button(L("取消"), role: .cancel) {}
        } message: { _ in
            Text(L("退出后将暂停当前账号的云端同步，本机书库和阅读进度不受影响。"))
        }
        .sheet(item: $appleLinkSheetMode) { mode in
            if let scope = store.account?.scope {
                NativeAppleLinkSheet(store: store, mode: mode, scope: scope, onDismiss: { appleLinkSheetMode = nil }) { message in
                    appleStatus = message
                    appleStatusIsError = false
                }
            }
        }
        .sheet(isPresented: $showingEditProfile) {
            NativeEditProfileSheet(store: store, isPresented: $showingEditProfile) { message in
                status = message
            }
        }
        .sheet(isPresented: $showingPasswordSheet) {
            NativePasswordSheet(store: store, isPresented: $showingPasswordSheet) { message in
                status = message
            }
        }
        .sheet(isPresented: $showingCloseAccount, onDismiss: deletionConfirmationDismissed) {
            if let removal, let scope = removalScope {
                NativeAccountErasureSheet(store: store, isPresented: $showingCloseAccount,
                                          options: removal, scope: scope) { result in
                    pendingDeletionResult = result
                }
            }
        }
        .task {
            guard !didLoadAccountOnThisEntry else { return }
            await load()
            if !Task.isCancelled { didLoadAccountOnThisEntry = true }
        }
        .task(id: removalContext) {
            if loadedRemovalContext != removalContext { await loadRemovalOptions() }
        }
        .sheet(isPresented: $showingDeletionProgress) { deletionProgressSheet }
        .task(id: emailCountdownDeadline) {
            let deadline = emailCountdownDeadline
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
        .onChange(of: store.account?.scope) { _ in
            emailTask?.cancel()
            emailBusy = false
            emailCodeSent = false; emailCode = ""; verificationResendAt = .distantPast
            emailStatus = ""; emailStatusIsError = false
            appleStatus = ""; appleStatusIsError = false
            appleLinkSheetMode = nil
            if store.account?.isLoggedIn == true {
                showingDeletionProgress = false
                deletionProgressMessage = ""
            }
            signOutScope = nil
            status = ""
        }
        .onAppear {
            let state = UIApplication.shared.applicationState
            if state != .inactive { membershipForeground.observe(.snapshot(background: state == .background)) }
        }
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.didBecomeActiveNotification)) { _ in
            membershipForeground.observe(.didBecomeActive)
        }
        .onReceive(NotificationCenter.default.publisher(for: UIApplication.didEnterBackgroundNotification)) { _ in
            membershipForeground.observe(.didEnterBackground)
        }
        .onDisappear {
            emailTask?.cancel()
            emailBusy = false
        }
    }

    private var fullBeta: Bool {
        Bundle.main.object(forInfoDictionaryKey: "LibzoraAccountDeployment") as? String == "full-beta"
    }

    private var membershipScope: NativeAccountScope? {
        guard let account = store.account, !account.requiresDataRestart, store.isAccountAvailable(for: account.region) else { return nil }
        return account.scope
    }

    private var signedInForm: some View {
        let key = membershipReads.request(scope: membershipScope,
                                          foreground: membershipForeground.isForeground, automatic: store.canRefreshAutomatically)
        let catalogAvailable = !fullBeta || membershipReads.allowsPaidCatalog(for: key)
        return NativeForm {
            if let account = store.account, account.isLoggedIn {
                restartNotice
                NativeMembershipSections(store: store, membershipReads: membershipReads, cloudPurchase: store.cloudPurchase,
                    membershipReadKey: key, paidCatalogAvailable: catalogAvailable,
                    onSignOut: { signOutScope = account.scope },
                    onRefreshAccount: {
                        guard !Task.isCancelled, account.scope == store.account?.scope, !signingOut else { return }
                        async let options: Void = loadRemovalOptions()
                        await load()
                        await options
                    },
                    signingOut: signingOut, accountStatus: status) {
                    accountSecuritySection
                }
                if let receiptAction {
                    Section { Button(L("注销进度"), action: receiptAction).accessibilityIdentifier("account.deletion.status") }
                }
                closeAccountSection
            }
        }
        .textInputAutocapitalization(.never).disableAutocorrection(true)
        .id("account.signed-in")
        // Attach to the stable List, not to each conditional section in a Group.
        .task(id: key) { await membershipReads.readAccount(key, store: store) }
        .task(id: membershipReads.nextRead(for: key)) {
            if let deadline = membershipReads.nextRead(for: key) {
                await membershipReads.readWhenDue(key, at: deadline, store: store)
            }
        }
    }

    /// A region switch reloads the region's account automatically, so the
    /// restart warning must also stay visible on the signed-in page.
    @ViewBuilder private var restartNotice: some View {
        if store.account?.requiresDataRestart == true {
            Text(L("区域已切换，请重新打开应用后使用该区域的独立书库和同步。"))
                .font(NativeTheme.font(12, relativeTo: .caption)).foregroundStyle(NativeTheme.warning)
                .accessibilityIdentifier("account.restart")
        }
    }

    private func accountField(_ title: String, text: Binding<String>, secure: Bool = false, identifier: String) -> some View {
        Group {
            if secure { SecureField(title, text: text) }
            else { TextField(title, text: text) }
        }
        .font(NativeTheme.font())
        .frame(minHeight: 26)
        .accessibilityLabel(title)
        .accessibilityIdentifier(identifier)
    }

    private func centeredActionLabel(_ title: String, tint: Color, weight: Font.Weight = .semibold) -> some View {
        HStack {
            Spacer(minLength: 0)
            Text(title).font(NativeTheme.font().weight(weight)).foregroundStyle(tint)
            Spacer(minLength: 0)
        }
        .frame(minHeight: 26)
        .contentShape(Rectangle())
    }

    private func accountFooterText(_ text: String) -> some View {
        Text(text)
            .font(NativeTheme.font(12, relativeTo: .caption))
            .foregroundStyle(store.isColorfulModeActive ? NativeTheme.secondaryOnColorful : NativeTheme.secondary)
    }

    /// The registered email can only be verified while signed in; recovery and
    /// verification use the server's code policy and expiry.
    @ViewBuilder private func emailRows(for user: AccountUser) -> some View {
        if user.emailVerified == true {
            NativeSettingsRow(
                title: L("注册邮箱"),
                value: user.email ?? L("已验证"),
                chevron: false,
                detailColor: NativeTheme.secondary,
                verticalPadding: 4
            )
        } else if user.email == nil {
            NativeSettingsRow(
                title: L("注册邮箱"),
                value: L("未设置"),
                chevron: false,
                detailColor: NativeTheme.warning,
                verticalPadding: 4
            )
            .accessibilityIdentifier("account.email.missing")
        } else {
            NativeSettingsRow(
                title: L("注册邮箱"),
                value: L("未验证"),
                chevron: false,
                detailColor: NativeTheme.warning,
                verticalPadding: 4
            )
            if emailCodeSent {
                accountField(L("邮箱验证码"), text: $emailCode, identifier: "account.email.code")
                    .textContentType(.oneTimeCode)
                    .disabled(emailBusy || signingOut)
                Button { verifyEmail() } label: {
                    centeredActionLabel(emailBusy ? L("正在验证邮箱…") : L("确认验证"),
                                        tint: emailBusy || signingOut ? NativeTheme.muted : Color(uiColor: .systemBlue))
                }.disabled(emailBusy || signingOut).accessibilityIdentifier("account.email.verify")
            }
            Button { sendEmailCode() } label: {
                HStack {
                    Text(mailActionTitle(emailCodeSent ? L("重新发送验证码") : L("发送验证码"), until: verificationResendAt))
                        .foregroundStyle(emailBusy || signingOut || verificationResendAt > registrationNow
                                         ? NativeTheme.muted : Color(uiColor: .systemBlue))
                    Spacer()
                }
                .contentShape(Rectangle())
            }.disabled(emailBusy || signingOut || verificationResendAt > registrationNow)
             .accessibilityIdentifier("account.email.send")
            if !emailStatus.isEmpty {
                Text(emailStatus)
                    .font(NativeTheme.font(12, relativeTo: .caption))
                    .foregroundStyle(emailStatusIsError ? Color(uiColor: .systemRed) : NativeTheme.secondary)
                    .accessibilityIdentifier("account.email.status")
            }
        }
    }

    private func mailActionTitle(_ original: String, until: Date) -> String {
        let seconds = Int(ceil(until.timeIntervalSince(registrationNow)))
        return seconds <= 0 ? original : L("{0} 秒后可重新发送").replacingOccurrences(of: "{0}", with: String(seconds))
    }

    private func mailRetryDate(_ seconds: Int?, previous: Date) -> Date {
        guard let seconds else { return previous }
        registrationNow = Date()
        return max(previous, registrationNow.addingTimeInterval(TimeInterval(min(86400, max(1, seconds)))))
    }

    private func sendEmailCode() {
        guard verificationResendAt <= Date(), !emailBusy, !signingOut, let scope = store.account?.scope else { return }
        emailBusy = true; emailStatus = L("正在发送邮箱验证码…"); emailStatusIsError = false
        emailTask = Task {
            defer { emailBusy = false }
            do {
                let result: MessageResult = try await store.requestWithCaptcha("settings.account.email.request", scope.bridgeArguments)
                guard !Task.isCancelled, store.account?.scope == scope else { return }
                verificationResendAt = mailRetryDate(result.retryAfterSeconds, previous: verificationResendAt)
                emailCodeSent = true; emailCode = ""; emailStatus = result.message; emailStatusIsError = false
            } catch is CancellationError {
                if !Task.isCancelled { emailStatus = ""; emailStatusIsError = false }
            } catch {
                if !Task.isCancelled, store.account?.scope == scope {
                    verificationResendAt = mailRetryDate((error as? NativeFailure)?.retryAfterSeconds, previous: verificationResendAt)
                    emailStatus = error.localizedDescription; emailStatusIsError = true
                }
            }
        }
    }

    private func verifyEmail() {
        guard let scope = store.account?.scope, !emailBusy, !signingOut else { return }
        emailBusy = true; emailStatus = L("正在验证邮箱…"); emailStatusIsError = false
        emailTask = Task {
            defer { emailBusy = false }
            do {
                let _: AccountStatus = try await store.request("settings.account.email.verify", scope.bridgeArguments.merging(["code": emailCode]) { _, v in v })
                guard !Task.isCancelled, store.account?.scope == scope else { return }
                emailCodeSent = false; emailCode = ""; emailStatus = ""; emailStatusIsError = false
                status = L("邮箱验证成功。")
            } catch {
                if !Task.isCancelled, store.account?.scope == scope {
                    emailCode = ""; emailStatus = error.localizedDescription; emailStatusIsError = true
                }
            }
        }
    }

    private func load() async {
        accountLoadGeneration += 1
        let generation = accountLoadGeneration
        let account = store.account
        status = ""
        defer { loading = false }
        do {
            try await store.reloadAccount(validate: true)
        } catch {
            guard !Task.isCancelled, generation == accountLoadGeneration, !signingOut else { return }
            try? await store.reloadAccount()
            guard !Task.isCancelled, generation == accountLoadGeneration, !signingOut,
                  account?.scope == store.account?.scope, account?.region == store.account?.region,
                  account?.sessionGeneration == store.account?.sessionGeneration else { return }
            status = error.localizedDescription
        }
    }

    private func signOut(_ scope: NativeAccountScope) {
        guard !signingOut, store.account?.scope == scope else { return }
        emailTask?.cancel()
        emailBusy = false
        signingOut = true; status = ""
        // Replacing the signed-in form must not cancel the pending revocation reply.
        Task {
            defer { signingOut = false }
            guard !Task.isCancelled, store.account?.scope == scope else { return }
            do {
                let result: MessageResult = try await store.request("settings.account.logout", scope.bridgeArguments)
                if !Task.isCancelled, result.success == false, acceptsSignOutReply(scope) {
                    store.showToast(result.message)
                }
                try await store.reloadAccount()
            } catch {
                guard !Task.isCancelled, acceptsSignOutReply(scope) else { return }
                status = error.localizedDescription
            }
        }
    }

    // Local sign-out is published before the server responds. A later login must
    // never receive a previous session's warning or error.
    private func acceptsSignOutReply(_ scope: NativeAccountScope) -> Bool {
        guard let current = store.account else { return false }
        return current.scope == scope || (!current.isLoggedIn && current.region == scope.region
            && current.serverUrl == scope.serverUrl && current.sessionGeneration == scope.sessionGeneration + 1)
    }

    @ViewBuilder private var accountSecuritySection: some View {
        if let user = store.account?.user {
            Section {
                Button {
                    showingEditProfile = true
                } label: {
                    NativeSettingsRow(title: L("修改用户名"), value: user.username, verticalPadding: 4)
                }
                .buttonStyle(.plain)
                .disabled(signingOut)
                .accessibilityIdentifier("account.profile.open")

                Button {
                    showingPasswordSheet = true
                } label: {
                    NativeSettingsRow(
                        title: user.passwordConfigured ? L("修改登录密码") : L("设置登录密码"),
                        value: user.passwordConfigured ? "" : L("未设置"),
                        detailColor: user.passwordConfigured ? NativeTheme.muted : NativeTheme.warning,
                        verticalPadding: 4
                    )
                }
                .buttonStyle(.plain)
                .disabled(signingOut)
                .accessibilityIdentifier("account.password.open")

                emailRows(for: user)

                if NativeAppleSignInCoordinator.available || user.appleLinked == true {
                    appleLinkRows(for: user)
                }
            } header: {
                Text(L("账号资料与安全"))
            } footer: {
                if !user.passwordConfigured {
                    accountFooterText(L("当前账号尚未设置登录密码。设置密码后可在其他平台登录，或解绑 Apple ID。"))
                } else if user.emailVerified != true, user.email != nil {
                    accountFooterText(emailCodeSent ? L("验证码已发送至注册邮箱，有效期以邮件为准。") : L("注册邮箱尚未验证。验证后可找回密码。"))
                }
            }
        }
    }

    @ViewBuilder private func appleLinkRows(for user: AccountUser) -> some View {
        if user.appleLinked == true {
            Button {
                if !user.passwordConfigured {
                    appleStatus = L("请先设置登录密码后再解绑 Apple ID，以免无法登录。")
                    appleStatusIsError = true
                } else {
                    appleStatus = ""; appleStatusIsError = false
                    appleLinkSheetMode = .unbind
                }
            } label: {
                NativeSettingsRow(
                    title: L("Apple ID"),
                    value: L("已绑定"),
                    detailColor: NativeTheme.secondary,
                    verticalPadding: 4
                )
            }
            .buttonStyle(.plain)
            .disabled(signingOut)
            .accessibilityIdentifier("account.apple.unbind")
        } else {
            Button {
                appleStatus = ""; appleStatusIsError = false
                appleLinkSheetMode = .bind
            } label: {
                NativeSettingsRow(
                    title: L("Apple ID"),
                    value: L("未绑定"),
                    detailColor: NativeTheme.secondary,
                    verticalPadding: 4
                )
            }
            .buttonStyle(.plain)
            .disabled(signingOut)
            .accessibilityIdentifier("account.apple.bind")
        }
        if !appleStatus.isEmpty {
            Text(appleStatus)
                .font(NativeTheme.font(12, relativeTo: .caption))
                .foregroundStyle(appleStatusIsError ? Color(uiColor: .systemRed) : NativeTheme.secondary)
                .accessibilityIdentifier("account.apple.status")
        }
    }

    private struct RemovalContext: Equatable {
        let region: Int
        let endpoint: String
        let generation: Int64?
    }

    private var removalContext: RemovalContext? {
        store.account.map { RemovalContext(region: $0.region, endpoint: $0.serverUrl, generation: $0.sessionGeneration) }
    }

    private func loadRemovalOptions() async {
        let account = store.account
        let generation = account?.sessionGeneration
        if !showingCloseAccount { removal = nil; removalScope = nil }
        guard let account else { return }
        let options: NativeRemovalOptions? = try? await store.request(
            "settings.account.removal", account.scope?.bridgeArguments ?? [:])
        guard !Task.isCancelled, generation == store.account?.sessionGeneration,
              account.scope == store.account?.scope, account.serverUrl == store.account?.serverUrl,
              account.region == store.account?.region, !showingCloseAccount else { return }
        removal = options
        removalScope = account.scope
        loadedRemovalContext = removalContext
    }

    private func deletionConfirmationDismissed() {
        if let result = pendingDeletionResult {
            pendingDeletionResult = nil
            serverUrl = store.account?.serverUrl ?? serverUrl
            deletionProgressMessage = result.message
            deletionProgressCanRefresh = NativeDeletionProgressPolicy.canRefresh(hasLocalResult: true, status: result.status)
            showingDeletionProgress = true
        }
        Task { await loadRemovalOptions() }
    }

    // No public lookup form: only the protected receipt for this endpoint can
    // reveal the action. Never send registration fields or the receipt to Swift.
    private var receiptAction: (() -> Void)? {
        guard removal?.hasReceipt == true, let account = store.account,
              account.scope == removalScope, !account.requiresDataRestart,
              loadedRemovalContext == removalContext else { return nil }
        return {
            guard !receiptCheckBusy, account.region == store.account?.region,
                  account.serverUrl == store.account?.serverUrl,
                  account.sessionGeneration == store.account?.sessionGeneration else { return }
            deletionProgressMessage = ""
            showingDeletionProgress = true
            checkReceipt(account)
        }
    }

    private var deletionProgressSheet: some View {
        NavigationView {
            NativeForm {
                Section {
                    if receiptCheckBusy {
                        ProgressView().accessibilityIdentifier("account.deletion.progress.loading")
                    } else {
                        Text(deletionProgressMessage)
                            .font(NativeTheme.font())
                            .accessibilityIdentifier("account.deletion.progress.message")
                    }
                    if deletionProgressCanRefresh {
                        Button(L("刷新")) {
                            if let account = store.account { checkReceipt(account) }
                        }
                        .disabled(receiptCheckBusy)
                        .accessibilityIdentifier("account.deletion.progress.refresh")
                    }
                }
            }
            .navigationTitle(L("注销进度"))
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .confirmationAction) {
                    Button(L("完成")) { showingDeletionProgress = false }
                        .accessibilityIdentifier("account.deletion.progress.done")
                }
            }
        }
        .navigationViewStyle(.stack)
        .accessibilityIdentifier("account.deletion.progress")
    }

    private func checkReceipt(_ account: AccountStatus) {
        guard !receiptCheckBusy else { return }
        receiptCheckBusy = true
        Task {
            defer { receiptCheckBusy = false }
            do {
                let result: NativeRemovalResult = try await store.request("settings.account.deletion.status", [
                    "region": account.region, "serverUrl": account.serverUrl,
                    "expectedSessionGeneration": account.sessionGeneration ?? 0
                ])
                guard sameReceiptScope(account) else { return }
                if let scope = account.scope, store.account?.isLoggedIn == false,
                   result.status == "accepted" || result.status == "finished" { NativeAppleCredentialStore.forget(scope) }
                deletionProgressMessage = result.message.isEmpty
                    ? L("这台设备没有可查询的注销申请。请使用提交申请的设备查询。")
                    : result.message
                deletionProgressCanRefresh = NativeDeletionProgressPolicy.canRefresh(hasLocalResult: !result.message.isEmpty, status: result.status)
                await loadRemovalOptions()
            } catch {
                guard sameReceiptScope(account) else { return }
                deletionProgressMessage = L("暂时无法查询，请联网后重试。")
                deletionProgressCanRefresh = true
            }
        }
    }

    private func sameReceiptScope(_ requested: AccountStatus) -> Bool {
        guard let current = store.account else { return false }
        return NativeDeletionProgressPolicy.acceptsCallback(
            sameEndpoint: requested.region == current.region && requested.serverUrl == current.serverUrl,
            currentIsLoggedIn: current.isLoggedIn,
            requested: requested.scope,
            current: current.scope)
    }

    @ViewBuilder private var closeAccountSection: some View {
        if let removal, let scope = removalScope, scope == store.account?.scope,
           removal.serverDisabled != true {
            Section {
                Button(role: .destructive) {
                    guard removal.reviewDays > 0, scope == store.account?.scope else { return }
                    showingCloseAccount = true
                } label: {
                    centeredActionLabel(
                        L("注销账号"),
                        tint: (signingOut || removal.reviewDays <= 0) ? NativeTheme.muted : Color(uiColor: .systemRed),
                        weight: .regular
                    )
                }
                .disabled(signingOut || removal.reviewDays <= 0)
                .accessibilityIdentifier("account.deletion.open")
            } footer: {
                if removal.reviewDays <= 0 {
                    accountFooterText(L("目前无法发起注销，请联网刷新后重试。"))
                }
            }
        }
    }
}

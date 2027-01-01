#!/usr/bin/env python3
"""Source contracts for native account confirmation and retained-cloud action rows.

These checks guard view composition only; device tests verify actual rendering.
"""

import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
NATIVE = ROOT / "src/Libzora.Mobile.iOS/NativeUI"


class IOSAccountActionsTests(unittest.TestCase):
    def test_logout_uses_alert_and_keeps_explicit_confirmation(self):
        account = (NATIVE / "NativeAccount.swift").read_text(encoding="utf-8")
        self.assertIn('onSignOut: { signOutScope = account.scope }', account)
        self.assertNotIn('.confirmationDialog(L("退出登录？")', account)
        alert = account.split('.alert(L("退出登录？")', 1)[1].split('.sheet(item:', 1)[0]
        self.assertIn('presenting: signOutScope) { scope in', alert)
        self.assertIn('role: .destructive) { signOut(scope) }', alert)
        self.assertIn('accessibilityIdentifier("account.logout.confirm")', alert)
        self.assertIn('Button(L("取消"), role: .cancel) {}', alert)
        self.assertIn("本机书库和阅读进度不受影响。", alert)

    def test_deletion_status_is_available_only_with_a_scoped_device_receipt(self):
        account = (NATIVE / "NativeAccount.swift").read_text(encoding="utf-8")
        policy = (NATIVE / "NativeAccountSecurityPolicy.swift").read_text(encoding="utf-8")
        auth = (NATIVE / "NativeAccountAuth.swift").read_text(encoding="utf-8")
        security = (NATIVE / "NativeAccountSecurity.swift").read_text(encoding="utf-8")
        self.assertIn('guard removal?.hasReceipt == true', account)
        self.assertIn('loadedRemovalContext == removalContext', account)
        self.assertIn('showDeletionProgress: receiptAction', account)
        self.assertIn('if let showDeletionProgress, !register, !resetMode', auth)
        self.assertIn('account.deletion.timeline', security)
        self.assertIn('options.reviewDays))', security)
        self.assertIn('status != "rejected"', policy)
        self.assertIn('.sheet(isPresented: $showingDeletionProgress)', account)
        self.assertIn('accessibilityIdentifier("account.deletion.progress.refresh")', account)

    def test_successful_logout_does_not_populate_login_status(self):
        account = (NATIVE / "NativeAccount.swift").read_text(encoding="utf-8")
        logout = account.split('private func signOut(_ scope: NativeAccountScope)', 1)[1].split(
            '@ViewBuilder private var accountSecuritySection', 1)[0]
        self.assertIn('signingOut = true; status = ""', logout)
        self.assertIn('store.account?.scope == scope', logout)
        self.assertIn('store.request("settings.account.logout", scope.bridgeArguments)', logout)
        self.assertIn('result.success == false, acceptsSignOutReply(scope)', logout)
        self.assertIn('store.showToast(result.message)', logout)
        bridge = (NATIVE.parent / 'IOSNativeFrontend.Settings.cs').read_text(encoding='utf-8')
        self.assertIn('SignOutAsync(token, expectedScope: ExpectedAccountScope(args))', bridge)
        self.assertIn('("success", revoked)', bridge)
        self.assertNotIn('status = result.message', logout)
        self.assertNotIn('正在退出', logout)
        self.assertIn('status = error.localizedDescription', logout)

    def test_beta_invitation_and_guest_exit_are_scoped_to_signed_out_international_auth(self):
        account = (NATIVE / "NativeAccount.swift").read_text(encoding="utf-8")
        auth = (NATIVE / "NativeAccountAuth.swift").read_text(encoding="utf-8")
        self.assertIn('"LibzoraAccountDeployment") as? String == "full-beta"', account)
        self.assertIn('fullBeta: fullBeta', account)
        self.assertIn('fullBeta && !resetMode && store.account?.region == NativeAccountRegionPolicy.internationalRegion', auth)
        self.assertLess(auth.index('header\n'), auth.index('fieldCard\n'))
        self.assertIn('if showInvitationNotice { return L("账号仅向受邀用户开放，无需登录即可本地阅读。") }', auth)
        self.assertIn('else if showInvitationNotice {\n                Button { dismiss() }', auth)
        self.assertIn('accessibilityIdentifier("account.guest.back")', auth)
        apple = auth.split('if NativeAppleSignInCoordinator.available', 1)[1].split('appleButton', 1)[0]
        self.assertIn('if showInvitationNotice', apple)
        self.assertIn('转发地址须与受邀邮箱一致。建议先用受邀邮箱注册，再绑定 Apple ID。', apple)
        self.assertIn('NativeRegistrationPolicy.endsRegistration(code)', auth)

    def test_auth_busy_state_uses_only_button_spinner_and_keeps_errors(self):
        auth = (NATIVE / "NativeAccountAuth.swift").read_text(encoding="utf-8")
        display = auth.split('private var displayStatus:', 1)[1].split('var body:', 1)[0]
        self.assertIn('guard !busy else { return "" }', display)
        self.assertIn('status.isEmpty ? loadError : status', display)
        button = auth.split('private var primaryButton:', 1)[1].split(
            'private var canResumeRegistration:', 1)[0]
        self.assertIn('if busy {', button)
        self.assertIn('ProgressView().tint(NativeTheme.page)', button)
        self.assertIn('} else {\n                    Text(primaryTitle)', button)
        self.assertIn('.accessibilityLabel(primaryTitle)', button)
        self.assertIn('.disabled(!primaryEnabled)', button)
        login = auth.split('private func login()', 1)[1].split(
            'private var resetScope:', 1)[0]
        self.assertIn('busy = true; status = ""', login)
        self.assertNotIn('正在登录', login)
        self.assertIn('status = error.localizedDescription', login)

    def test_retention_has_only_one_action_outside_the_information_row(self):
        membership = (NATIVE / "NativeMembership.swift").read_text(encoding="utf-8")
        retention = membership.split('@ViewBuilder private func retentionAccess', 1)[1].split(
            '@ViewBuilder private func exportBetaButton', 1)[0]
        self.assertIn('}\n            exportBetaButton(', retention)
        self.assertIn('retained: true, showsDeadline: false)', retention)
        self.assertNotIn('requestMembershipRead()', retention)
        self.assertNotIn('membership.retained.newExport', membership)
        self.assertNotIn('membership.retained.refresh', membership)

    def test_public_beta_section_removed_and_deletion_section_preserved(self):
        membership = (NATIVE / "NativeMembership.swift").read_text(encoding="utf-8")
        account = (NATIVE / "NativeAccount.swift").read_text(encoding="utf-8")
        self.assertNotIn('Section(L("邀请公测"))', membership)
        self.assertNotIn('暂时无法确认官方云订阅状态。', membership)
        self.assertIn('account.deletion.open', account)
        self.assertIn('removal.serverDisabled != true', account)

    def test_manual_refresh_revalidates_profile_and_keeps_other_reads(self):
        membership = (NATIVE / 'NativeMembership.swift').read_text(encoding='utf-8')
        self.assertIn('refresh: refreshAccount, signOut: onSignOut', membership)
        refresh = membership.split('private func refreshAccount()', 1)[1].split('private func refresh()', 1)[0]
        self.assertIn('requestMembershipRead()', refresh)
        self.assertIn('async let devices: Void = refresh()', refresh)
        self.assertIn('await onRefreshAccount()', refresh)
        account = (NATIVE / 'NativeAccount.swift').read_text(encoding='utf-8')
        callback = account.split('onRefreshAccount: {', 1)[1].split('signingOut: signingOut', 1)[0]
        self.assertIn('loadRemovalOptions()', callback)
        self.assertIn('await load()', callback)
        load = account.split('private func load() async', 1)[1].split('private func signOut(', 1)[0]
        self.assertIn('status = ""', load)
        self.assertIn('store.reloadAccount(validate: true)', load)
        self.assertIn('account?.scope == store.account?.scope', load)
        self.assertIn('status = error.localizedDescription', load)

    def test_export_rows_keep_their_hit_targets_and_safety_guards(self):
        membership = (NATIVE / "NativeMembership.swift").read_text(encoding="utf-8")
        buttons = membership.split('@ViewBuilder private func exportBetaButton', 1)[1].split(
            'private func beginCloudExport', 1)[0]
        self.assertEqual(buttons.count('.frame(maxWidth: .infinity, minHeight: 28, alignment: .leading)'), 1)
        self.assertEqual(buttons.count('.contentShape(Rectangle())'), 1)
        self.assertIn('Color(uiColor: .systemBlue)', buttons)
        self.assertIn('confirmationAlert = .exportCloud(scope: scope, end: end, retained: retained)', buttons)
        self.assertNotIn('beginCloudExport(', buttons)
        export = membership.split('private func beginCloudExport', 1)[1].split('private func planLink', 1)[0]
        self.assertIn('guard !exportingBeta, !signingOut, cloudScope == scope, Date() < end', export)
        self.assertNotIn('startNewRetainedExport', export)

    def test_kick_and_cloud_exports_use_centered_alerts(self):
        membership = (NATIVE / "NativeMembership.swift").read_text(encoding="utf-8")
        self.assertNotIn('.confirmationDialog(L("踢出设备？")', membership)
        self.assertIn('.alert(confirmationAlert?.title ?? "",', membership)
        self.assertIn('accessibilityIdentifier("membership.kick.confirm")', membership)
        self.assertIn('confirmationAlert = .kick(device, scope: scope)', membership)
        self.assertIn('Button(L("退出登录"), role: .destructive) { kick(device, scope: scope) }', membership)
        kick = membership.split('private func kick(', 1)[1].split('struct NativePlanBadge', 1)[0]
        self.assertIn('detailsScope == scope, store.account?.scope == scope', kick)
        self.assertIn('var arguments = scope.bridgeArguments', kick)
        self.assertIn('arguments["deviceId"] = device.deviceId', kick)
        self.assertIn('store.request("settings.membership.kick", arguments)', kick)
        bridge = (NATIVE.parent / 'IOSNativeFrontend.Settings.cs').read_text(encoding='utf-8')
        self.assertIn('KickAsync(Guid.Parse(Text(args, "deviceId")), token, expectedScope: ExpectedAccountScope(args))', bridge)
        self.assertIn('Text(L("“{0}”会退出登录并释放设备名额。", device.name))', membership)
        self.assertIn('membership.retained.export.confirm', membership)
        self.assertIn('case .kick: return L("踢出设备？")', membership)
        self.assertIn('return retained ? L("导出官方云备份？") : L("导出公测云端备份？")', membership)

    def test_cloud_space_is_below_always_visible_membership_plans(self):
        account = (NATIVE / "NativeAccount.swift").read_text(encoding="utf-8")
        form = account.split('private var signedInForm: some View {', 1)[1].split('.textInputAutocapitalization', 1)[0]
        self.assertIn('accountSecuritySection', form)
        self.assertLess(form.index('accountSecuritySection'), form.index('closeAccountSection'))
        security = account.split('@ViewBuilder private var accountSecuritySection: some View {', 1)[1].split(
            '@ViewBuilder private func appleLinkRows', 1)[0]
        self.assertIn('emailRows(for: user)', security)
        self.assertIn('appleLinkRows(for: user)', security)
        deletion = account.split('@ViewBuilder private var closeAccountSection: some View {', 1)[1]
        self.assertIn('centeredActionLabel(', deletion)
        self.assertIn('Color(uiColor: .systemRed)', deletion)

        membership = (NATIVE / "NativeMembership.swift").read_text(encoding="utf-8")
        body = membership.split('var body: some View {', 1)[1].split('.disabled(signingOut)', 1)[0]
        self.assertLess(body.index('Section(devicesSectionHeader)'), body.index('middleSections()'))
        self.assertNotIn('membershipPlansExpanded', membership)
        self.assertNotIn('DisclosureGroup(L("会员方案")', body)
        self.assertNotIn('membership.plans.disclosure', body)
        self.assertIn('Text(L("会员方案"))', body)
        self.assertIn('.listRowInsets(EdgeInsets(top: 0, leading: 0, bottom: 0, trailing: 0))', body)
        self.assertLess(body.index('Text(L("会员方案"))'), body.index('Section(L("官方云空间"))'))
        self.assertLess(body.index('Section(L("官方云空间"))'), body.index('Section(devicesSectionHeader)'))
        header = (NATIVE / "NativeAccountUsage.swift").read_text(encoding="utf-8")
        self.assertNotIn('NativeAccountPaidCloudUsage', header)
        self.assertNotIn('account.officialCloud.paidUsage', header)
        self.assertIn('NativeAccountCloudQuotaRow(', body)
        self.assertIn('retainedUsedBytes(', body)
        quota_section = (NATIVE / "NativeOfficialCloudStorageSection.swift").read_text(encoding="utf-8")
        usage_rows = (NATIVE / "NativeCloudPeriodUsageRows.swift").read_text(encoding="utf-8")
        self.assertNotIn('总额度 {0}', quota_section)
        self.assertNotIn('统计自 {0}', usage_rows)
        self.assertIn('row(L("请求次数"), value: totalRequests, id: "totalRequests")', usage_rows)
        self.assertNotIn('PUT 请求', usage_rows)

    def test_cloud_traffic_and_device_details_do_not_repeat_status(self):
        rows = (NATIVE / "NativeCloudPeriodUsageRows.swift").read_text(encoding="utf-8")
        self.assertNotIn('部分下载流量尚未更新', rows)
        self.assertIn('(usage.incompleteDownloads ?? 0) > 0 ? L("已统计下载流量") : L("下载流量")', rows)
        device = (NATIVE / "NativeAccountUsage.swift").read_text(encoding="utf-8").split('struct NativeDeviceRow:', 1)[1]
        self.assertIn('Text(device.name)', device)
        self.assertIn('Text(L("当前设备"))', device)
        self.assertIn('Text(L("最近活跃 {0}", activity))', device)
        self.assertNotIn('device.platform, activity', device)

    def test_cloud_subscription_section_shows_loading_before_unavailable(self):
        membership = (NATIVE / "NativeMembership.swift").read_text(encoding="utf-8")
        self.assertIn('NativeCloudStoreKitSection(', membership)
        cloud = (NATIVE / "NativeCloudStoreKit.swift").read_text(encoding="utf-8")
        self.assertIn('NativeCloudCatalogPresentation.resolve(', cloud)
        self.assertIn('accessibilityIdentifier("membership.cloud.loading")', cloud)
        self.assertIn('NativeMembershipCatalogFreshness<NativeAccountScope>()', cloud)

    def test_sync_provider_uses_push_page_with_official_cloud_first(self):
        sync = (NATIVE / "NativeSyncSettings.swift").read_text(encoding="utf-8")
        self.assertIn('NavigationLink(isActive: $pickingProvider)', sync)
        self.assertIn('NativeSyncProviderOptionPage(', sync)
        self.assertIn('displayName: L("官方云同步"), providerId: NativeSyncProviderKind.officialCloud.bridgeID)] + personalProviders', sync)
        self.assertNotIn('chevron.up.chevron.down', sync)
        self.assertIn('iCloudCheckedScope', sync)
        self.assertIn('savedEnabled || suspended', sync)
        self.assertNotIn('NativeOfficialCloudStorageSection(', sync)
        self.assertIn('NativeSyncDraftStore.saveSelection(', sync)
        picker = (NATIVE / "NativeSyncProviderPicker.swift").read_text(encoding="utf-8")
        self.assertIn('NativeSyncDraftStore.preferredProviderID(for: scope)', picker)
        self.assertIn('"\(keyPrefix)\(scope.region).\(scope.accountId)"', picker)
        self.assertIn('let defaultToOfficial = preferred == nil', picker)
        self.assertIn('!value.settings.providerChosenByUser', picker)
        self.assertIn('!value.settings.hasSavedPersonalConfiguration', picker)
        self.assertNotIn('secretKey', picker)
        self.assertNotIn('webDavPassword', picker)
        body = sync.split('if !accountBlocked && form.providerKind != nil {', 1)[1].split('.disabled(busy || loading)', 1)[0]
        self.assertLess(body.index('accessibilityIdentifier("sync.enable")'), body.index('iCloudReadinessSection'))
        filters = (NATIVE / "NativeLibraryFilters.swift").read_text(encoding="utf-8")
        self.assertIn('NavigationView {', filters)
        self.assertIn('.navigationTitle(L("筛选书籍")).navigationBarTitleDisplayMode(.inline).navigationBarHidden(false)', filters)
        self.assertIn('NativeInteractivePopEnabler()', filters)
        self.assertEqual(filters.count('Image(systemName: "chevron.left")'), 2)
        self.assertNotIn('.nativePageBar(', filters)

    def test_ios_feedback_and_terms_omit_qq_group(self):
        feedback = (NATIVE / "NativeFeedback.swift").read_text(encoding="utf-8")
        self.assertIn('accessibilityIdentifier("feedback.supportEmail")', feedback)
        self.assertIn('accessibilityIdentifier("feedback.issues")', feedback)
        self.assertNotIn('feedback.qqGroup', feedback)
        self.assertNotIn('QQ 交流群', feedback)
        self.assertNotIn('1109898894', feedback)
        self.assertNotIn('本机仅保留近 72 小时', feedback)
        self.assertNotIn('不会自动上传', feedback)

        for page in ("website/terms.html", "website/privacy.html"):
            document = (ROOT / page).read_text(encoding="utf-8")
            for lang in ("zh-CN", "en-US", "zh-Hant"):
                marker = f'<article data-legal="{lang}"'
                self.assertIn(marker, document)
                article = document.split(marker, 1)[1].split('</article>', 1)[0]
                self.assertNotIn('1109898894', article)
                self.assertNotIn('QQ', article)
                self.assertIn('support@libzora.org', article)
                self.assertIn('TestFlight', article)
                self.assertIn({'zh-CN': '官方云', 'en-US': 'Libzora Cloud', 'zh-Hant': '官方雲端'}[lang], article)
                if page.endswith('privacy.html'):
                    for term in ('Cloudflare Workers', 'R2', 'Resend', 'Fish Audio', 'Apple', '7 ', '30 '):
                        self.assertIn(term, article)
                    self.assertIn({'zh-CN': '注销进度', 'en-US': 'Account Deletion Status', 'zh-Hant': '註銷進度'}[lang], article)

    def test_profile_header_matches_account_page_and_unified_plan_names(self):
        settings = (NATIVE / "NativeSettings.swift").read_text(encoding="utf-8")
        models = (NATIVE / "NativeModels.swift").read_text(encoding="utf-8")
        self.assertIn('.frame(width: 44, height: 44).accessibilityHidden(true)', settings)
        self.assertIn('NativeTheme.font(20, relativeTo: .title3).weight(.semibold)', settings)
        self.assertNotIn('试用订阅', settings)
        self.assertNotIn('永久买断', settings)
        self.assertNotIn('免费账户', settings)
        self.assertNotIn('试用订阅', models)
        self.assertNotIn('永久买断', models)
        self.assertIn('case "trial": return region + " · " + membership.planExpiryText', settings)

    def test_storekit_spinners_inline_and_trial_plan_details_follow_account_quota(self):
        storekit = (NATIVE / "NativeStoreKit.swift").read_text(encoding="utf-8")
        cloud = (NATIVE / "NativeCloudStoreKit.swift").read_text(encoding="utf-8")
        details = (NATIVE / "NativeAccountPlanDetails.swift").read_text(encoding="utf-8")
        membership = (NATIVE / "NativeMembership.swift").read_text(encoding="utf-8")
        self.assertNotIn('if purchase.busy { ProgressView() }', storekit)
        self.assertNotIn('if purchase.busy { ProgressView() }', cloud)
        self.assertIn('purchase.activeAction == .buy', storekit)
        self.assertIn('purchase.activeAction == .restore', storekit)
        self.assertNotIn('一次购买，永久解锁会员权益。同步需自备存储，不含存储空间。', storekit)
        self.assertNotIn('换机请登录原账号，并使用购买时的 Apple 账户恢复。', storekit)
        self.assertIn('purchase.activeAction == .subscribe(found.id)', cloud)
        self.assertIn('purchase.activeAction == .restore', cloud)
        self.assertIn('benefit(L("更多阅读伙伴"), id: "memberCompanions")', details)
        self.assertNotIn('小猫', details)
        self.assertNotIn('NativeOfficialCloudStorage.trialOfferBytes', details)
        self.assertIn('NativeOfficialCloudStorage.formatBytes(trialBytes, locale: uiLocale)', details)
        self.assertIn('NativeMembershipPlanDetail(plan: plan, trialBytes: trialBytes)', membership)
        self.assertIn('showPaidPlans && paidCatalogAvailable', membership)
        self.assertIn('benefit(L("试用期内包含 Pro 功能"), id: "trialIncludesPro")', details)
        self.assertNotIn('官方云同步试用', membership)
        self.assertNotIn('membership.trial.status', membership)
        self.assertIn('Text(L("已领取"))', membership)
        self.assertIn('accessibilityIdentifier("membership.trial.claimed")', membership)

    def test_pushed_pages_use_in_page_navigation_bar(self):
        nav = (NATIVE / "NativeNavigationBar.swift").read_text(encoding="utf-8")
        self.assertIn('struct NativePageBarModifier: ViewModifier', nav)
        self.assertIn('struct NativeInPageUINavigationBar: UIViewRepresentable', nav)
        self.assertIn('objc_setAssociatedObject(navigation, &interactivePopDelegateKey', nav)
        for path in NATIVE.glob("*.swift"):
            self.assertNotIn('nativeBackButton(', path.read_text(encoding="utf-8"), path.name)
        account = (NATIVE / "NativeAccount.swift").read_text(encoding="utf-8")
        self.assertIn('backIdentifier: "account.back"', account)
        for name in ("NativeSyncSettings.swift", "NativeSettings.swift", "NativeTrash.swift", "NativeFeedback.swift"):
            self.assertIn('.nativePageBar(', (NATIVE / name).read_text(encoding="utf-8"), name)

    def test_profile_subpages_hide_bottom_dock_and_restore_fast_on_pop(self):
        nav = (NATIVE / "NativeNavigationBar.swift").read_text(encoding="utf-8")
        theme = (NATIVE / "NativeTheme.swift").read_text(encoding="utf-8")
        shell = (NATIVE / "NativeShell.swift").read_text(encoding="utf-8")
        policy = (NATIVE / "NativeTabBarVisibilityPolicy.swift").read_text(encoding="utf-8")

        self.assertIn('.modifier(NativeHideTabBar())', nav)
        self.assertIn('struct NativeTabBarHider: UIViewControllerRepresentable', nav)
        self.assertIn('tabs.setTabBarHidden(hidden, animated: animated)', nav)
        self.assertIn('coordinator.notifyWhenInteractionChanges', nav)
        self.assertIn('context.viewController(forKey: .from)', nav)
        self.assertIn('NativeTabBarHider(horizontalSizeClass: horizontalSizeClass)', theme)
        self.assertIn('if #available(iOS 18.0, *), tabs.isTabBarHidden { return 0 }', theme)
        self.assertIn('NativeTabBarVisibility.reconcileActiveWindow(animated: false)', shell)
        self.assertIn('enum NativeTabBarVisibilityPolicy', policy)


if __name__ == "__main__":
    unittest.main()

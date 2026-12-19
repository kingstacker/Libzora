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
        self.assertIn('.alert(L("退出登录？"), isPresented: $confirmSignOut)', account)
        self.assertNotIn('.confirmationDialog(L("退出登录？")', account)
        alert = account.split('.alert(L("退出登录？")', 1)[1].split('.sheet(item:', 1)[0]
        self.assertIn('role: .destructive) { signOut() }', alert)
        self.assertIn('accessibilityIdentifier("account.logout.confirm")', alert)
        self.assertIn('Button(L("取消"), role: .cancel) {}', alert)
        self.assertIn("本机书库和阅读进度不受影响。", alert)

    def test_retention_actions_are_outside_the_information_row(self):
        membership = (NATIVE / "NativeMembership.swift").read_text(encoding="utf-8")
        retention = membership.split('@ViewBuilder private func retentionAccess', 1)[1].split(
            '@ViewBuilder private func exportBetaButton', 1)[0]
        self.assertIn('}\n            exportBetaButton(', retention)
        self.assertIn('retentionOnly: true, showsDeadline: false)', retention)
        self.assertIn('}\n        Button { requestMembershipRead() }', retention)
        self.assertIn('accessibilityIdentifier("membership.retained.refresh")', retention)
        self.assertIn('.frame(maxWidth: .infinity, minHeight: 28, alignment: .leading)', retention)

    def test_invited_retention_is_not_wrapped_in_one_timeline_row(self):
        membership = (NATIVE / "NativeMembership.swift").read_text(encoding="utf-8")
        section = membership.split('Section(L("邀请公测")) {', 1)[1].split(
            'if membershipReads.officialFailed', 1)[0]
        self.assertLess(section.index('retentionAccess(retention, scope: scope)'),
                        section.index('TimelineView('))
        self.assertIn('} else {\n                        TimelineView', section)

    def test_export_rows_keep_their_hit_targets_and_safety_guards(self):
        membership = (NATIVE / "NativeMembership.swift").read_text(encoding="utf-8")
        buttons = membership.split('@ViewBuilder private func exportBetaButton', 1)[1].split(
            'private func beginCloudExport', 1)[0]
        self.assertEqual(buttons.count('.frame(maxWidth: .infinity, minHeight: 28, alignment: .leading)'), 2)
        self.assertEqual(buttons.count('.contentShape(Rectangle())'), 2)
        self.assertIn('Color(uiColor: .systemBlue)', buttons)
        self.assertIn('foregroundStyle(NativeTheme.secondary)', buttons)
        self.assertIn('confirmationAlert = .exportCloud(scope: scope, end: end, retained: retained, startNew: false)', buttons)
        self.assertIn('confirmationAlert = .exportCloud(scope: scope, end: end, retained: retained, startNew: true)', buttons)
        self.assertNotIn('beginCloudExport(', buttons)
        export = membership.split('private func beginCloudExport', 1)[1].split('private func planLink', 1)[0]
        self.assertIn('guard !exportingBeta, !signingOut, cloudScope == scope, Date() < end', export)
        self.assertIn('if startNew { args["startNewRetainedExport"] = true }', export)

    def test_kick_and_cloud_exports_use_centered_alerts(self):
        membership = (NATIVE / "NativeMembership.swift").read_text(encoding="utf-8")
        self.assertNotIn('.confirmationDialog(L("踢出设备？")', membership)
        self.assertNotIn('.confirmationDialog(L("新建一次完整导出？")', membership)
        self.assertIn('.alert(confirmationAlert?.title ?? "",', membership)
        self.assertIn('accessibilityIdentifier("membership.kick.confirm")', membership)
        self.assertIn('Button(L("退出登录"), role: .destructive) { kick(device) }', membership)
        self.assertIn('Text(L("“{0}”会退出登录并释放设备名额。", device.name))', membership)
        self.assertIn('membership.retained.export.confirm', membership)
        self.assertIn('membership.retained.newExport.confirm', membership)
        self.assertIn('case .kick: return L("踢出设备？")', membership)
        self.assertIn('return retained ? L("导出官方云备份？") : L("导出公测云端备份？")', membership)
        self.assertIn('if startNew { return L("新建一次完整导出？") }', membership)

    def test_retention_section_is_placed_immediately_before_delete_account(self):
        account = (NATIVE / "NativeAccount.swift").read_text(encoding="utf-8")
        form = account.split('private var signedInForm: some View {', 1)[1].split('.textInputAutocapitalization', 1)[0]
        self.assertIn('emailVerificationSection', form)
        self.assertIn('accountSecuritySection', form)
        self.assertIn('appleLinkSection', form)
        self.assertLess(form.index('appleLinkSection'), form.index('closeAccountSection'))

        membership = (NATIVE / "NativeMembership.swift").read_text(encoding="utf-8")
        body = membership.split('var body: some View {', 1)[1].split('.disabled(signingOut)', 1)[0]
        self.assertLess(body.index('Section(devicesSectionHeader)'), body.index('middleSections()'))
        self.assertLess(body.index('middleSections()'), body.index('Section(L("官方云保留期"))'))

    def test_cloud_subscription_section_shows_loading_before_unavailable(self):
        membership = (NATIVE / "NativeMembership.swift").read_text(encoding="utf-8")
        self.assertIn('NativeCloudCatalogPresentation.awaitingBetaAccess(', membership)
        self.assertIn('accessibilityIdentifier("membership.cloud.loading")', membership)
        cloud = (NATIVE / "NativeCloudStoreKit.swift").read_text(encoding="utf-8")
        self.assertIn('NativeCloudCatalogPresentation.resolve(', cloud)
        self.assertIn('accessibilityIdentifier("membership.cloud.loading")', cloud)
        self.assertIn('NativeMembershipCatalogFreshness<NativeAccountScope>()', cloud)


if __name__ == "__main__":
    unittest.main()

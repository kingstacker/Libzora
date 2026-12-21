#!/usr/bin/env python3
"""Composition contracts; real network/device behavior is covered separately."""
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
NATIVE = ROOT / "src/Libzora.Mobile.iOS/NativeUI"


class IOSSyncRefreshTests(unittest.TestCase):
    def test_bookshelf_pull_uses_shared_sync_but_initial_load_stays_local(self):
        source = (NATIVE / "NativeBookshelf.swift").read_text(encoding="utf-8")
        self.assertIn(".refreshable { await refresh(userInitiated: true) }", source)
        refresh = source.split("private func refresh(userInitiated:", 1)[1]
        self.assertIn("if userInitiated {\n            await store.refreshWithSync()\n            return", refresh)
        self.assertIn("try await store.refreshLibrary(timeoutNanoseconds:", refresh)
        self.assertNotIn('store.request("library.sync")', source)
        self.assertNotIn("NativeShelfSyncOutcome", source)

    def test_materials_pull_syncs_then_reloads_materials(self):
        source = (NATIVE / "NativeReadingData.swift").read_text(encoding="utf-8")
        materials = source.split("struct NativeReadingDashboard:", 1)[0]
        pull = materials.split("}.refreshable {", 1)[1].split(".background(", 1)[0]
        self.assertLess(pull.index("await store.refreshWithSync()"), pull.index("_ = await load()"))
        self.assertIn("guard !Task.isCancelled", pull)
        self.assertNotIn("refreshWithSync", materials.split(".task(id:", 1)[1])

    def test_dashboard_pull_syncs_then_reloads_dashboard(self):
        source = (NATIVE / "NativeReadingData.swift").read_text(encoding="utf-8")
        dashboard = source.split("struct NativeReadingDashboard:", 1)[1]
        pull = dashboard.split("}.refreshable {", 1)[1].split(".background(", 1)[0]
        self.assertLess(pull.index("await store.refreshWithSync()"), pull.index("await load()"))
        self.assertIn("guard !Task.isCancelled", pull)
        self.assertNotIn("refreshWithSync", dashboard.split(".task(id:", 1)[1])

    def test_sync_loading_and_blocked_grants_preserve_saved_switch(self):
        source = (NATIVE / "NativeSyncSettings.swift").read_text(encoding="utf-8")
        blocked = source.split("if accountBlocked && !loading", 1)[1].split("if !accountBlocked", 1)[0]
        self.assertIn(".constant(savedEnabled && savedForm?.selectedProviderID == form.selectedProviderID)", blocked)
        self.assertNotIn(".constant(false)", blocked)
        self.assertIn('ProgressView(L("正在检查同步状态…"))', source)
        self.assertNotIn("loading = false\n            guard let scope, isInternational", source)

    def test_manual_sync_and_recheck_buttons_use_full_row_hit_targets(self):
        source = (NATIVE / "NativeSyncSettings.swift").read_text(encoding="utf-8")
        self.assertIn('NativeSettingsRow(title: currentRun?.paused == true ? L("继续同步") : L("立即同步")', source)
        self.assertIn('NativeSettingsRow(title: L("重新验证同步权限"), chevron: false', source)
        self.assertIn('NativeSettingsRow(title: L("重新检查官方云同步"), chevron: false', source)

    def test_import_and_reader_writes_share_the_automatic_scheduler(self):
        shell = (ROOT / "src/Libzora.Mobile/MobileShell.axaml.cs").read_text(encoding="utf-8")
        queue = (ROOT / "src/Libzora.Mobile/MobileShell.AutoSync.cs").read_text(encoding="utf-8")
        self.assertIn("modules.Library.Books.DataChanged += OnLocalSyncDataChanged", shell)
        self.assertIn("modules.Reader.Data.DataChanged += OnLocalSyncDataChanged", shell)
        self.assertIn("LoadLocalConnectionProfileAsync(token)", queue)
        self.assertIn("SyncScheduleTarget.Same(target, current)", queue)
        self.assertIn("CancellationTokenSource.CreateLinkedTokenSource(accountToken, permit)", queue)
        self.assertIn("Sync.ResetAutomaticRequests()", queue)

    def test_only_pull_to_refresh_shows_sync_completion_capsule(self):
        bridge_sync = (NATIVE / "NativeBridge.Sync.swift").read_text(encoding="utf-8")
        start_sync = bridge_sync.split("func startSync(", 1)[1].split("@MainActor func refreshWithSync()", 1)[0]
        apply_run = bridge_sync.split("func applySyncRun(", 1)[1].split("func applySyncProgress(", 1)[0]
        pull_refresh = bridge_sync.split("private func performSyncRefresh()", 1)[1].split("func applySyncRun(", 1)[0]
        self.assertNotIn("showToast(", start_sync)
        self.assertNotIn("showToast(", apply_run)
        self.assertIn("showToast(", pull_refresh)

    def test_ios_lifecycle_flushes_pending_sync_on_background_and_resumes_on_foreground(self):
        frontend = (ROOT / "src/Libzora.Mobile.iOS/IOSNativeFrontend.cs").read_text(encoding="utf-8")
        self.assertIn("shell.RequestAutoSync(MobileShell.AutoSyncGap.OnResume);", frontend)
        self.assertIn("shell.RequestBackgroundPendingSync();", frontend)
        self.assertIn("_shell.RequestBackgroundPendingSync();", frontend)

    def test_sync_settings_reuses_session_cache_across_revisits(self):
        source = (NATIVE / "NativeSyncSettings.swift").read_text(encoding="utf-8")
        picker = (NATIVE / "NativeSyncProviderPicker.swift").read_text(encoding="utf-8")
        bridge = (NATIVE / "NativeBridge.swift").read_text(encoding="utf-8")
        self.assertIn("struct NativeSyncSettingsCache", picker)
        self.assertIn("store.syncSettingsCache = NativeSyncSettingsCache(", source)
        self.assertIn("var syncSettingsCache: NativeSyncSettingsCache?", bridge)


if __name__ == "__main__":
    unittest.main()

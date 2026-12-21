import Foundation

struct NativeSyncRun {
    var id = UUID().uuidString
    let scope: NativeAccountScope
    let providerID: String
    var running = true
    var paused = false
    var message: String
    var completedFiles = 0
    var totalFiles: Int?
}

extension NativeStore {
    func startSync(providerID: String, scope: NativeAccountScope) {
        guard syncRun?.running != true, scope == account?.scope, !restartRequired else { return }
        let run = NativeSyncRun(scope: scope, providerID: providerID, message: L("正在同步…"))
        syncRun = run
        // The app owns this request so closing settings never cancels it.
        Task {
            let args = scope.bridgeArguments.merging(["providerId": providerID, "syncRunId": run.id]) { _, next in next }
            do {
                let result: MessageResult = try await request("settings.sync.run", args)
                guard var current = syncRun, current.id == run.id, scope == account?.scope else { return }
                current.running = false
                current.paused = result.paused == true
                let message = result.message + (result.warning.map { " " + $0 } ?? "")
                // Successful outcomes are transient capsules, not a permanent
                // footer that reappears every time settings is opened.
                current.message = result.success == true ? "" : message
                syncRun = current
                if !current.paused { showToast(message, success: result.success == true) }
                try? await refreshLibrary()
            } catch {
                guard var current = syncRun, current.id == run.id, scope == account?.scope else { return }
                current.running = false
                current.message = L("同步失败") + " · " + error.localizedDescription
                syncRun = current
                try? await refreshLibrary()
            }
        }
    }

    @MainActor func refreshWithSync() async {
        guard preferences.onboardingAccepted, !Task.isCancelled else { return }
        if let syncRefreshTask { await syncRefreshTask.value; return }
        // The app, not the pulled page, owns the transfer. Leaving that page
        // must not cancel it; repeated pulls share this same request.
        let task = Task { @MainActor in
            defer { self.syncRefreshTask = nil }
            await self.performSyncRefresh()
        }
        syncRefreshTask = task
        await task.value
    }

    @MainActor private func performSyncRefresh() async {
        guard preferences.onboardingAccepted, !Task.isCancelled else { return }
        let expectedScope = account?.scope
        var outcome: MessageResult?
        var failure: String?
        do {
            // Pull is explicit and ignores the auto-sync switch. The bridge
            // runs only the enabled saved profile, never the page's draft.
            outcome = try await request("library.sync")
        } catch {
            if Task.isCancelled { return }
            failure = error.localizedDescription
        }
        guard !Task.isCancelled, account?.scope == expectedScope else { return }
        do { try await refreshLibrary() }
        catch { if failure == nil { failure = error.localizedDescription } }
        guard !Task.isCancelled, account?.scope == expectedScope else { return }
        if let failure { showToast(failure) }
        else if let outcome, !outcome.message.isEmpty {
            showToast(outcome.message + (outcome.warning.map { " " + $0 } ?? ""), success: outcome.success == true)
        }
    }

    func applySyncRun(_ event: NativeEvent) {
        guard let scope = event.account?.scope, scope == account?.scope, !restartRequired,
              let id = event.sessionId, let providerID = event.providerId else { return }
        if event.busy == true {
            // A backend start is emitted only after acquiring the single
            // engine gate. It is authoritative even over a queued UI request.
            syncRun = NativeSyncRun(id: id, scope: scope, providerID: providerID, message: event.message ?? "")
            return
        }
        // Ignore late outcomes from a run superseded by another request.
        guard var run = syncRun, run.id == id else { return }
        run.running = false
        run.paused = event.status == "paused"
        run.message = event.status == "success" || event.status == "skipped" ? "" : event.message ?? ""
        syncRun = run
        if !run.paused, let message = event.message, !message.isEmpty {
            showToast(message, success: event.status == "success")
        }
    }

    func applySyncProgress(_ event: NativeEvent) {
        guard var run = syncRun, run.running, run.id == event.sessionId, run.scope == account?.scope,
              let message = event.message else { return }
        run.message = message
        run.totalFiles = event.totalFiles
        run.completedFiles = event.completedFiles ?? 0
        syncRun = run
    }
}

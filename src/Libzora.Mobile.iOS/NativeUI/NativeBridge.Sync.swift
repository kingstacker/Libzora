import Foundation

struct NativeSyncRun {
    let id = UUID().uuidString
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
                current.message = result.message + (result.warning.map { " " + $0 } ?? "")
                syncRun = current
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

    func applySyncProgress(_ event: NativeEvent) {
        guard var run = syncRun, run.running, run.id == event.sessionId, run.scope == account?.scope,
              let message = event.message else { return }
        run.message = message
        run.totalFiles = event.totalFiles
        run.completedFiles = event.completedFiles ?? 0
        syncRun = run
    }
}

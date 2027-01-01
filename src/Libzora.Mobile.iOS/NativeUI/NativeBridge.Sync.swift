import Foundation

struct NativeBookTransferProgress: Equatable {
    let direction: String
    let progress: Double

    var isDownload: Bool { direction == "download" }
    var badgeStatus: Int { isDownload ? 2 : 0 }
}

/// Only active transfers carry a number. A pending local or remote book
/// keeps the cloud arrow until a per-book byte event arrives.
struct NativeShelfSyncBadge: Equatable {
    let status: Int
    var percent: Int?

    init?(status: Int?, transfer: NativeBookTransferProgress?, uploaded: Bool) {
        if let transfer, transfer.progress.isFinite {
            self.status = transfer.badgeStatus
            percent = min(transfer.isDownload ? 100 : 99, Int((min(1, max(0, transfer.progress)) * 100).rounded()))
        } else if let status, status == 2 || (status == 0 && !uploaded) {
            self.status = status
        } else { return nil }
    }
}

struct NativeSyncHistoryEntry: Identifiable, Equatable {
    let id: UUID
    let scope: NativeAccountScope
    let timestamp: Date
    let message: String
    let isError: Bool

    init(id: UUID = UUID(), scope: NativeAccountScope, timestamp: Date = Date(), message: String, isError: Bool = false) {
        self.id = id
        self.scope = scope
        self.timestamp = timestamp
        self.message = message
        self.isError = isError
    }
}

struct NativeSyncRun {
    var id = UUID().uuidString
    let scope: NativeAccountScope
    let providerID: String
    var running = true
    var paused = false
    var message: String
    var completedFiles = 0
    var totalFiles: Int?
    // Suppress the stale pending arrow until the post-run library snapshot arrives.
    var uploadedBookIDs: Set<String> = []
    var missingBookIDs: [String] = []

    // Resolve against the current local shelf only. Do not copy titles into the shared sync warning or log.
    func missingBooks(in library: [LibraryBook]) -> [LibraryBook] {
        guard !missingBookIDs.isEmpty else { return [] }
        let ids = Set(missingBookIDs.map { $0.lowercased() })
        return library.filter { ids.contains($0.id.lowercased()) }
    }
    var currentFileProgress: Double = 0
    var uploadBytesPerSecond: Int64?
}

extension NativeStore {
    func startSync(providerID: String, scope: NativeAccountScope) {
        guard syncRun?.running != true, scope == account?.scope, !restartRequired else { return }
        let run = NativeSyncRun(scope: scope, providerID: providerID, message: L("正在同步…"))
        syncRun = run
        appendSyncHistory(L("开始同步"), scope: scope)
        // The app owns this request so closing settings never cancels it.
        Task {
            let args = scope.bridgeArguments.merging(["providerId": providerID, "syncRunId": run.id]) { _, next in next }
            do {
                let result: MessageResult = try await request("settings.sync.run", args)
                guard var current = syncRun, current.id == run.id, scope == account?.scope else { return }
                current.running = false
                current.paused = result.paused == true
                if result.success != true { current.uploadedBookIDs.removeAll() }
                current.uploadBytesPerSecond = nil
                let message = result.message + (result.warning.map { " " + $0 } ?? "")
                // Only pull-to-refresh shows a completion capsule; settings runs
                // finish silently on success and keep pauses/errors in the footer.
                current.message = result.success == true ? "" : message
                current.missingBookIDs = result.success == true ? [] : result.missingBookIds ?? []
                syncRun = current
                appendSyncHistory(message, scope: scope, isError: result.success != true && result.paused != true)
                bookTransferProgress.removeAll()
                try? await refreshLibrary()
            } catch {
                guard var current = syncRun, current.id == run.id, scope == account?.scope else { return }
                current.running = false
                current.uploadBytesPerSecond = nil
                current.uploadedBookIDs.removeAll()
                current.message = L("同步失败") + " · " + error.localizedDescription
                syncRun = current
                appendSyncHistory(current.message, scope: scope, isError: true)
                bookTransferProgress.removeAll()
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
        if let failure {
            if let expectedScope { appendSyncHistory(L("同步失败") + " · " + failure, scope: expectedScope, isError: true) }
            showToast(failure)
        }
        else if let outcome, !outcome.message.isEmpty {
            let text = outcome.message + (outcome.warning.map { " " + $0 } ?? "")
            if let runID = outcome.syncRunId, var current = syncRun, current.id == runID,
               current.scope == expectedScope, let missing = outcome.missingBookIds, !missing.isEmpty {
                current.message = text
                current.missingBookIDs = missing
                syncRun = current
            }
            if let expectedScope { appendSyncHistory(text, scope: expectedScope, isError: outcome.success != true) }
            showToast(text, success: outcome.success == true)
        }
    }

    func applySyncRun(_ event: NativeEvent) {
        guard let scope = event.account?.scope, scope == account?.scope, !restartRequired,
              let id = event.sessionId, let providerID = event.providerId else { return }
        if event.busy == true {
            // A backend start is emitted only after acquiring the single
            // engine gate. It is authoritative even over a queued UI request.
            if syncRun?.id != id { bookTransferProgress = bookTransferProgress.filter { $0.value.isDownload } }
            let startMessage = event.message ?? ""
            syncRun = NativeSyncRun(id: id, scope: scope, providerID: providerID, message: startMessage)
            appendSyncHistory(startMessage.isEmpty ? L("开始同步") : startMessage, scope: scope)
            return
        }
        // Ignore late outcomes from a run superseded by another request.
        guard var run = syncRun, run.id == id else { return }
        run.running = false
        run.paused = event.status == "paused"
        run.missingBookIDs = event.status == "error" ? event.missingBookIds ?? [] : []
        if event.status != "success" && event.status != "skipped" { run.uploadedBookIDs.removeAll() }
        run.uploadBytesPerSecond = nil
        run.message = event.status == "success" || event.status == "skipped" ? "" : event.message ?? ""
        syncRun = run
        if event.status != "skipped", let finalMessage = event.message, !finalMessage.isEmpty {
            appendSyncHistory(finalMessage, scope: scope, isError: event.status == "error")
        }
        bookTransferProgress.removeAll()
    }

    func applySyncProgress(_ event: NativeEvent) {
        guard var run = syncRun, run.running, run.id == event.sessionId, run.scope == account?.scope,
              let message = event.message else { return }
        run.message = message
        run.totalFiles = event.totalFiles
        run.completedFiles = event.completedFiles ?? 0
        if let value = event.progress, value.isFinite {
            run.currentFileProgress = min(1, max(0, value))
        } else {
            run.currentFileProgress = 0
        }
        if let speed = event.uploadBytesPerSecond, speed >= 0 {
            run.uploadBytesPerSecond = speed
        }
        syncRun = run
        if let entry = event.historyEntry, !entry.isEmpty {
            appendSyncHistory(entry, scope: run.scope)
        }
    }

    func appendSyncHistory(_ message: String, scope: NativeAccountScope, isError: Bool = false) {
        let trimmed = message.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        if let last = syncHistory.last, last.scope == scope, last.message == trimmed, last.isError == isError {
            return
        }
        syncHistory.append(NativeSyncHistoryEntry(scope: scope, message: trimmed, isError: isError))
        if syncHistory.count > 40 {
            syncHistory.removeFirst(syncHistory.count - 40)
        }
    }

    func applyBookSyncProgress(_ event: NativeEvent) {
        guard let rawId = event.bookId, !rawId.isEmpty,
              let direction = event.direction, direction == "upload" || direction == "download" else { return }
        // On-demand reader downloads do not belong to a sync run. All uploads do.
        if event.sessionId != nil || direction == "upload" {
            guard let run = syncRun, run.running, run.id == event.sessionId,
                  run.scope == account?.scope, !restartRequired else { return }
        }
        let key = rawId.lowercased()
        if direction == "upload", event.status == "uploaded" {
            syncRun?.uploadedBookIDs.insert(key)
            if bookTransferProgress[key]?.direction == direction { bookTransferProgress.removeValue(forKey: key) }
            return
        }
        if let value = event.progress, value.isFinite {
            let clamped = min(1, max(0, value))
            let next = NativeBookTransferProgress(direction: direction, progress: clamped)
            if bookTransferProgress[key] != next {
                bookTransferProgress[key] = next
            }
        } else if bookTransferProgress[key]?.direction == direction {
            bookTransferProgress.removeValue(forKey: key)
        }
    }

    func transferProgress(for bookId: String) -> NativeBookTransferProgress? {
        bookTransferProgress[bookId.lowercased()]
    }

    func shelfSyncBadge(for id: String, status: Int?) -> NativeShelfSyncBadge? {
        let key = id.lowercased()
        return NativeShelfSyncBadge(status: status, transfer: bookTransferProgress[key],
                                   uploaded: syncRun?.uploadedBookIDs.contains(key) == true)
    }

    func seriesSyncBadge(for books: [LibraryBook]) -> NativeShelfSyncBadge? {
        var pending: NativeShelfSyncBadge?
        for book in books {
            guard let badge = shelfSyncBadge(for: book.id, status: book.syncStatus) else { continue }
            if badge.percent != nil { return badge }
            if pending == nil { pending = badge }
        }
        return pending
    }
}

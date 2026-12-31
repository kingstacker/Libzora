import Foundation

/// Foundation-only policies shared by native controls and regression tests.
struct NativeReflectionEditState: Equatable {
    private(set) var loaded = false
    private(set) var busy = false
    var canEdit: Bool { loaded && !busy }
    mutating func beginLoad() { loaded = false }
    mutating func finishLoad(succeeded: Bool) { loaded = succeeded }
    mutating func beginWrite() -> Bool {
        guard canEdit else { return false }
        busy = true
        return true
    }
    mutating func finishWrite() { busy = false }
}

enum NativeOnboardingPolicy {
    static func canOpenReader(confirmedAcceptance: Bool, debugBypass: Bool = false) -> Bool {
        confirmedAcceptance || debugBypass
    }
}

struct NativeDeletionResult: Decodable {
    let deleted: Bool
}

enum NativeMaterialExportPolicy {
    static func canExport(count: Int, loading: Bool, busy: Bool) -> Bool {
        count > 0 && !loading && !busy
    }
}

struct NativeMaterialLoadRevision {
    private var value = 0
    mutating func next() -> Int { value += 1; return value }
    func isCurrent(_ revision: Int) -> Bool { revision == value }
}

struct NativePendingMaterialDeletes {
    private(set) var ids: Set<String> = []
    mutating func begin(_ id: String) -> Bool { ids.insert(id).inserted }
    mutating func finish(_ id: String) { ids.remove(id) }
    func includes(_ id: String) -> Bool { ids.contains(id) }
}

/// Each explicit Wikipedia tab selection or retry is scoped to one word. Re-rendering (including
/// appearance changes) has no authority to start a network request.
struct NativeWikipediaConsent {
    struct Request: Equatable {
        let term: String
        fileprivate let id = UUID()
    }

    private(set) var pending: Request?

    mutating func selectTab(term: String, showingWikipedia: Bool, hasArticle: Bool = false) {
        guard showingWikipedia else { cancel(); return }
        guard !hasArticle else { return }
        let query = term.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !query.isEmpty, pending == nil else { return }
        pending = Request(term: query)
    }

    mutating func cancel() { pending = nil }

    func accepts(_ request: Request, term: String, showingWikipedia: Bool) -> Bool {
        showingWikipedia && pending == request
            && request.term == term.trimmingCharacters(in: .whitespacesAndNewlines)
    }
}

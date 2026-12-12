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

/// Installation-wide and independent of the legal agreement, account region
/// and backup. An absent or unrecognized value never grants network access.
enum NativeNetworkChoice: String {
    case allowed, offline
    static let key = "libzora.network.choice.v1"

    static func read(_ defaults: UserDefaults) -> NativeNetworkChoice? {
        defaults.string(forKey: key).flatMap(Self.init(rawValue:))
    }

    static func canOpenReader(choice: Self?, accepted: Bool, debugBypass: Bool) -> Bool {
        (choice != nil || debugBypass) &&
            NativeOnboardingPolicy.canOpenReader(confirmedAcceptance: accepted, debugBypass: debugBypass)
    }
}

enum NativeOnboardingPolicy {
    static func canOpenReader(confirmedAcceptance: Bool, debugBypass: Bool = false) -> Bool {
        confirmedAcceptance || debugBypass
    }
}

struct NativeDeletionResult: Decodable {
    let deleted: Bool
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

/// Each explicit send is scoped to one visible word. Re-rendering (including
/// appearance changes) has no authority to start a network request.
struct NativeWikipediaConsent {
    struct Request: Equatable {
        let term: String
        fileprivate let id = UUID()
    }

    private(set) var pending: Request?

    mutating func approve(term: String, showingWikipedia: Bool) {
        let query = term.trimmingCharacters(in: .whitespacesAndNewlines)
        guard showingWikipedia, !query.isEmpty, pending == nil else { return }
        pending = Request(term: query)
    }

    mutating func cancel() { pending = nil }

    func accepts(_ request: Request, term: String, showingWikipedia: Bool) -> Bool {
        showingWikipedia && pending == request
            && request.term == term.trimmingCharacters(in: .whitespacesAndNewlines)
    }
}

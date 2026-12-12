import Foundation

/// Display only. The service obtains fresh device rights for every operation.
/// Zero represents verified permanent access. Missing data never unlocks sync.
struct NativeSyncAccess: Decodable, Equatable {
    let syncUntil: Int64

    func active(at now: Date = Date()) -> Bool {
        syncUntil == 0 || Date(timeIntervalSince1970: Double(syncUntil) / 1000) > now
    }

    func reachedDeadline() async -> Bool {
        guard syncUntil > 0 else { return false }
        let end = Date(timeIntervalSince1970: Double(syncUntil) / 1000)
        while !Task.isCancelled {
            let remaining = end.timeIntervalSinceNow
            if remaining <= 0 { return true }
            do { try await Task.sleep(nanoseconds: UInt64(min(remaining, 7 * 86_400) * 1_000_000_000)) }
            catch { return false }
        }
        return false
    }
}

/// Every operation that persists the sync form uses the same key-change gate.
enum NativeSyncKeyConfirmation {
    enum Decision: Equatable { case proceed, mismatch, confirm }
    enum EnableGate: Equatable { case allow, missingKey, unconfirmedKey }

    static func decision(operation: String, key: String, savedKey: String, confirmation: String) -> Decision {
        guard (operation == "save" || operation == "run"), key != savedKey else { return .proceed }
        if !key.isEmpty && key != confirmation { return .mismatch }
        return .confirm
    }

    static func canEnableSync(key: String, savedKey: String, confirmation: String) -> EnableGate {
        if key.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            return .missingKey
        }
        if key != savedKey && key != confirmation {
            return .unconfirmedKey
        }
        return .allow
    }
}

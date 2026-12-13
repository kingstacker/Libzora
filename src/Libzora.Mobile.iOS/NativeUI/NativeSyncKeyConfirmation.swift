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

/// The backup page confirms a replacement key without reading the saved key.
enum NativeSyncKeyConfirmation {
    static func matches(key: String, confirmation: String) -> Bool {
        !key.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty && key == confirmation
    }
}

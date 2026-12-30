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

/// Each confirmed attempt has a fresh UI channel, including exact server retries.
struct NativeCloudResetProgress {
    enum Stage: String, CaseIterable {
        case verification, cloud, device
        var step: Int {
            switch self { case .verification: return 1; case .cloud: return 2; case .device: return 3 }
        }
    }
    let channel = UUID()
    private(set) var stage: Stage = .verification

    mutating func receive(channel: UUID, stage: Stage) {
        guard channel == self.channel, stage.step > self.stage.step else { return }
        self.stage = stage
    }
}

/// Presentation only; bridge and service independently authorize any transfer.
enum NativeSyncProviderKind: Int {
    case s3 = 0, webDAV = 1, iCloud = 3, officialCloud = 5

    var bridgeID: String {
        switch self {
        case .s3: return "s3"
        case .webDAV: return "webdav"
        case .iCloud: return "icloud"
        case .officialCloud: return "official-cloud"
        }
    }

    var allowsConnectionFile: Bool { self == .s3 || self == .webDAV }
    var usesManagedSwitch: Bool { self == .iCloud || self == .officialCloud }

    static func canRun(savedEnabled: Bool, draftEnabled: Bool, draftMatchesSaved: Bool) -> Bool {
        savedEnabled && draftEnabled && draftMatchesSaved
    }

    static func shouldKeepLiveForm(refreshForm: Bool, sameScopeRefresh: Bool, allowed: Bool,
                                   hasAuthorizedDraft: Bool, selectedOfficial: Bool, officialActive: Bool) -> Bool {
        !refreshForm && sameScopeRefresh && ((allowed && hasAuthorizedDraft) || (selectedOfficial && officialActive))
    }

    var connectionFields: [String] {
        switch self {
        case .s3: return ["prefix", "endpoint", "bucket", "region", "accessKey", "secretKey", "pathStyle", "skipTlsVerify"]
        case .webDAV: return ["prefix", "webDavEndpoint", "webDavUsername", "webDavPassword", "skipTlsVerify"]
        case .iCloud, .officialCloud: return []
        }
    }
}

import Foundation

/// Keep native validation in the same UTF-16 coordinate space as AccountValidation.
enum NativeAccountSecurityPolicy {
    static func isPassword(_ value: String) -> Bool {
        (8...128).contains(value.utf16.count) && !value.unicodeScalars.allSatisfy {
            switch $0.value {
            case 0x09...0x0D, 0x85: return true
            default:
                return $0.properties.generalCategory == .spaceSeparator
                    || $0.properties.generalCategory == .lineSeparator
                    || $0.properties.generalCategory == .paragraphSeparator
            }
        }
    }

    static func passwordsMatch(_ first: String, _ second: String) -> Bool {
        first.utf16.elementsEqual(second.utf16)
    }

    static func isUsername(_ value: String) -> Bool {
        (3...32).contains(value.utf16.count) && value.utf8.allSatisfy {
            (48...57).contains($0) || (65...90).contains($0) || (97...122).contains($0)
                || $0 == 46 || $0 == 95 || $0 == 45
        }
    }

    static func shouldInvalidateAppleCredential(hasPassword: Bool, appleLinked: Bool,
                                                state: NativeAppleCredentialState) -> Bool {
        !hasPassword && appleLinked && (state == .revoked || state == .notFound)
    }
}

enum NativeAppleCredentialState {
    case authorized, revoked, notFound, transferred, unavailable
}

/// Responses and credential checks may only change the account that started them.
struct NativeAccountScope: Equatable {
    let region: Int
    let accountId: String
    let serverUrl: String
    let sessionGeneration: Int64

    init(region: Int, accountId: String, serverUrl: String = "", sessionGeneration: Int64 = 0) {
        self.region = region; self.accountId = accountId; self.serverUrl = serverUrl
        self.sessionGeneration = sessionGeneration
    }

    var bridgeArguments: [String: Any] {
        ["expectedAccountId": accountId, "expectedRegion": region, "expectedServerUrl": serverUrl,
         "expectedSessionGeneration": sessionGeneration]
    }
}

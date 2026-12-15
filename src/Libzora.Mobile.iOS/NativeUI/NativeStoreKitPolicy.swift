import Foundation

/// A configuration is scoped to a single authenticated session, not just an Apple account.
struct NativeStoreKitConfiguration: Decodable, Equatable {
    let enabled: Bool
    let productId: String?
    let appAccountToken: UUID?
    var clientEnvironment: String? = nil

    func offer(for scope: NativeAccountScope) -> NativeStoreKitOffer? {
        guard enabled, let productId, !productId.isEmpty, let appAccountToken,
              UUID(uuidString: scope.accountId) == appAccountToken else { return nil }
        return NativeStoreKitOffer(scope: scope, product: productId, token: appAccountToken, clientEnvironment: clientEnvironment)
    }
}

struct NativeStoreKitOffer: Equatable {
    let scope: NativeAccountScope
    let product: String
    let token: UUID
    let clientEnvironment: String?

    func accepts(productId: String, token: UUID?, nonConsumable: Bool, purchased: Bool) -> Bool {
        product == productId && self.token == token && nonConsumable && purchased
    }

    // A StoreKit test receipt can survive a same-bundle upgrade. Its
    // environment must match the concrete Libzora verifier before bridge I/O,
    // even if the product ID and app-account token are otherwise identical.
    func acceptsEnvironment(_ environment: String) -> Bool {
        switch scope.serverUrl {
        case "https://api.libzora.org": return environment == "production"
        case "https://accounts.beta.example.invalid": return environment == "sandbox"
        default: return clientEnvironment == "xcode" && environment == "xcode"
        }
    }

    /// A local verification alone is never a grant. Refunds can leave manual lifetime access intact.
    func acknowledgement(account: String, region: Int, tier: String, appleLifetime: Bool,
                         revoked: Bool) -> NativeStoreKitOutcome {
        guard UUID(uuidString: account) == token, region == scope.region else { return .retry }
        if revoked { return tier == "lifetime" ? .active : .revoked }
        return tier == "lifetime" && appleLifetime ? .active : .retry
    }
}

enum NativeStoreKitOutcome: Equatable {
    case active, revoked, retry, mismatch, noneFound, pending, cancelled, unavailable
}

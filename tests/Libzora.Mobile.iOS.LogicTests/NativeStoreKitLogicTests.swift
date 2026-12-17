import Foundation

@main
enum StoreKitLogicTests {
    static func main() throws {
        let id = UUID()
        let original = NativeAccountScope(region: 1, accountId: id.uuidString, serverUrl: "https://example.invalid", sessionGeneration: 2)
        let next = NativeAccountScope(region: 1, accountId: id.uuidString, serverUrl: original.serverUrl, sessionGeneration: 3)
        let other = NativeAccountScope(region: 1, accountId: UUID().uuidString)
        let config = NativeStoreKitConfiguration(enabled: true, productId: "sync", appAccountToken: id)
        guard let offer = config.offer(for: original) else { fatalError("missing offer") }
        precondition(offer != config.offer(for: next))
        precondition(config.offer(for: other) == nil)
        precondition(NativeStoreKitConfiguration(enabled: false, productId: "sync", appAccountToken: id).offer(for: original) == nil)
        precondition(NativeStoreKitConfiguration(enabled: true, productId: nil, appAccountToken: id).offer(for: original) == nil)
        precondition(NativeStoreKitConfiguration(enabled: true, productId: "sync", appAccountToken: nil).offer(for: original) == nil)
        precondition(offer.accepts(productId: "sync", token: id, nonConsumable: true, purchased: true))
        precondition(!offer.accepts(productId: "other", token: id, nonConsumable: true, purchased: true))
        precondition(!offer.accepts(productId: "sync", token: id, nonConsumable: false, purchased: true))
        precondition(!offer.accepts(productId: "sync", token: id, nonConsumable: true, purchased: false))
        for token in [nil, UUID()] {
            precondition(!offer.accepts(productId: "sync", token: token, nonConsumable: true, purchased: true))
        }
        let productionScope = NativeAccountScope(region: 1, accountId: id.uuidString,
                                                  serverUrl: "https://api.libzora.org", sessionGeneration: 2)
        let sandboxScope = NativeAccountScope(region: 1, accountId: id.uuidString,
                                               serverUrl: "https://sandbox.example.invalid", sessionGeneration: 2)
        guard let production = config.offer(for: productionScope),
              let sandbox = config.offer(for: sandboxScope) else { fatalError("missing scoped fixture") }
        precondition(production.acceptsEnvironment("production"))
        precondition(!production.acceptsEnvironment("sandbox"))
        precondition(!production.acceptsEnvironment("xcode"))
        precondition(sandbox.acceptsEnvironment("sandbox"))
        precondition(!sandbox.acceptsEnvironment("production"))
        precondition(!offer.acceptsEnvironment("production"))
        precondition(!offer.acceptsEnvironment("xcode"))
        let local = NativeStoreKitConfiguration(enabled: true, productId: "sync", appAccountToken: id, clientEnvironment: "xcode")
        precondition(local.offer(for: original)?.acceptsEnvironment("xcode") == true)
        precondition(local.offer(for: productionScope)?.acceptsEnvironment("xcode") == false)
        precondition(local.offer(for: sandboxScope)?.acceptsEnvironment("xcode") == false)
        precondition(local.offer(for: original)?.acceptsEnvironment("production") == false)
        func acknowledgement(_ tier: String, apple: Bool = false, revoked: Bool = false) -> NativeStoreKitOutcome {
            offer.acknowledgement(account: original.accountId, region: 1, tier: tier, appleLifetime: apple, revoked: revoked)
        }
        precondition(acknowledgement("lifetime", apple: true) == .active)
        precondition(acknowledgement("lifetime") == .retry)
        for tier in ["free", "trial", "pro"] {
            precondition(acknowledgement(tier) == .retry)
            precondition(acknowledgement(tier, revoked: true) == .revoked)
        }
        precondition(acknowledgement("lifetime", revoked: true) == .active)
        precondition(offer.acknowledgement(account: other.accountId, region: 1, tier: "lifetime", appleLifetime: true, revoked: false) == .retry)
        precondition(offer.acknowledgement(account: original.accountId, region: 0, tier: "lifetime", appleLifetime: true, revoked: true) == .retry)
        // The authenticated server receipt overrides a stale local revocation date.
        precondition(offer.acknowledgement(account: original.accountId, region: 1, tier: "free",
            appleLifetime: false, revoked: false, verifiedRevoked: true) == .revoked)
        precondition(offer.acknowledgement(account: original.accountId, region: 1, tier: "lifetime",
            appleLifetime: false, revoked: false, verifiedRevoked: true) == .active)
        precondition(offer.acknowledgement(account: original.accountId, region: 1, tier: "lifetime",
            appleLifetime: true, revoked: true, verifiedRevoked: false) == .active)
        precondition(offer.acknowledgement(account: other.accountId, region: 1, tier: "free",
            appleLifetime: false, revoked: false, verifiedRevoked: true) == .retry)
        var recovery = NativeStoreKitDeliveryLease()
        let first = recovery.begin(original)!
        precondition(recovery.begin(original) == nil)
        recovery.reset()
        let second = recovery.begin(next)!
        precondition(!recovery.complete(first, scope: original))
        precondition(recovery.begin(next) == nil)
        precondition(recovery.complete(second, scope: next))
        let third = recovery.begin(original)!
        precondition(!recovery.complete(first, scope: original))
        precondition(recovery.complete(third, scope: original))
        precondition(recovery.begin(original) != nil)
        print("StoreKit purchase scope, fenced recovery and server receipt policy passed")
    }
}

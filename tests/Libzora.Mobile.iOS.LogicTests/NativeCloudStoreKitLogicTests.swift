import Foundation

@main
enum CloudStoreKitLogicTests {
    static func main() throws {
        let token = UUID()
        let sandbox = "https://accounts.beta.example.invalid"
        func scope(_ region: Int = 1, _ origin: String = sandbox, _ id: UUID = token, _ generation: Int64 = 3) -> NativeAccountScope {
            .init(region: region, accountId: id.uuidString, serverUrl: origin, sessionGeneration: generation)
        }
        let original = scope()
        let catalog = NativeCloudStoreKitProduct.all
        let config = NativeCloudStoreKitConfiguration(enabled: true, products: catalog.reversed(), appAccountToken: token)
        guard let offer = config.offer(for: original, deployment: "full-beta") else { fatalError("missing exact offer") }
        precondition(offer != config.offer(for: scope(1, sandbox, token, 4), deployment: "full-beta"))
        for candidate in [scope(0), scope(1, "https://api.libzora.org"), scope(1, sandbox, UUID())] {
            precondition(config.offer(for: candidate, deployment: "full-beta") == nil)
        }
        for deployment in [nil, "production", "apple-sandbox", "sandbox"] {
            precondition(config.offer(for: original, deployment: deployment) == nil)
        }
        precondition(NativeCloudStoreKitConfiguration(enabled: false, products: catalog, appAccountToken: token)
            .offer(for: original, deployment: "full-beta") == nil)
        for products in [[], [catalog[0]], [catalog[0], catalog[0]],
             [catalog[0], .init(productId: catalog[1].productId, plan: catalog[1].plan, quotaBytes: 40)]] {
            precondition(NativeCloudStoreKitConfiguration(enabled: true, products: products, appAccountToken: token)
                .offer(for: original, deployment: "full-beta") == nil)
        }
        let bundle = "com.kingstacker.libzora"
        precondition(NativeCloudStoreKitOffer.isSandboxApp(environment: "sandbox", bundle: bundle, verified: true))
        precondition(!NativeCloudStoreKitOffer.isSandboxApp(environment: "sandbox", bundle: bundle, verified: false))
        precondition(!NativeCloudStoreKitOffer.isSandboxApp(environment: "production", bundle: bundle, verified: true))
        precondition(!NativeCloudStoreKitOffer.isSandboxApp(environment: "sandbox", bundle: bundle + ".widgets", verified: true))
        for candidate in catalog {
            precondition(offer.accepts(id: candidate.productId, token: token, environment: "sandbox", autoRenewable: true, purchased: true))
            precondition(!offer.accepts(id: candidate.productId, token: token, environment: "production", autoRenewable: true, purchased: true))
            precondition(!offer.accepts(id: candidate.productId, token: token, environment: "xcode", autoRenewable: true, purchased: true))
            precondition(!offer.accepts(id: candidate.productId, token: nil, environment: "sandbox", autoRenewable: true, purchased: true))
            precondition(!offer.accepts(id: candidate.productId, token: UUID(), environment: "sandbox", autoRenewable: true, purchased: true))
            precondition(!offer.accepts(id: candidate.productId, token: token, environment: "sandbox", autoRenewable: false, purchased: true))
            precondition(!offer.accepts(id: candidate.productId, token: token, environment: "sandbox", autoRenewable: true, purchased: false))
        }
        precondition(!offer.accepts(id: "com.kingstacker.libzora.sync.lifetime", token: token, environment: "sandbox",
                                    autoRenewable: true, purchased: true))
        func meta(_ index: Int, _ group: String = "testGroup", _ annual: Bool = true) -> NativeCloudStoreKitCatalogProduct {
            .init(id: catalog[index].productId, group: group, autoRenewableAnnual: annual)
        }
        precondition(NativeCloudStoreKitCatalogProduct.validPair([meta(0), meta(1)]))
        precondition(!NativeCloudStoreKitCatalogProduct.validPair([meta(0), meta(0)]))
        precondition(!NativeCloudStoreKitCatalogProduct.validPair([meta(0), meta(1, "otherGroup")]))
        precondition(!NativeCloudStoreKitCatalogProduct.validPair([meta(0, ""), meta(1, "")]))
        precondition(!NativeCloudStoreKitCatalogProduct.validPair([meta(0), meta(1, "testGroup", false)]))
        precondition(!NativeCloudStoreKitCatalogProduct.validPair([meta(0)]))
        precondition(NativeCloudStoreKitAcknowledgement(verified: true).outcome == .active)
        precondition(NativeCloudStoreKitAcknowledgement(verified: false).outcome == .retry)
        let missing = try? JSONDecoder().decode(NativeCloudStoreKitAcknowledgement.self, from: Data("{}".utf8))
        precondition(missing == nil)
        print("Cloud StoreKit capability, StoreKit metadata, environment/ownership/session, and acknowledgement checks passed")
    }
}

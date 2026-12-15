import Foundation

struct NativeCloudStoreKitProduct: Decodable, Equatable {
    let productId: String
    let plan: String
    let quotaBytes: Int64

    static let basic = Self(productId: "com.kingstacker.libzora.cloud.annual", plan: "cloud", quotaBytes: 5_000_000_000)
    static let plus = Self(productId: "com.kingstacker.libzora.cloud.plus.annual", plan: "cloud_plus", quotaBytes: 20_000_000_000)
    static let all = [basic, plus]
    static func contains(_ id: String) -> Bool { all.contains { $0.productId == id } }
}

struct NativeCloudStoreKitConfiguration: Decodable {
    let enabled: Bool
    let products: [NativeCloudStoreKitProduct]
    let appAccountToken: UUID?

    func offer(for scope: NativeAccountScope, deployment: String?) -> NativeCloudStoreKitOffer? {
        guard NativeCloudStoreKitOffer.accepts(scope, deployment: deployment), enabled, products.count == 2,
              NativeCloudStoreKitProduct.all.allSatisfy(products.contains),
              let appAccountToken, UUID(uuidString: scope.accountId) == appAccountToken else { return nil }
        return .init(scope: scope, token: appAccountToken)
    }
}

struct NativeCloudStoreKitOffer: Equatable {
    let scope: NativeAccountScope
    let token: UUID

    static func accepts(_ scope: NativeAccountScope, deployment: String?) -> Bool {
        deployment == "full-beta" && scope.region == 1 && scope.serverUrl == "https://accounts.beta.example.invalid"
    }

    static func isSandboxApp(environment: String, bundle: String, verified: Bool) -> Bool {
        verified && environment == "sandbox" && bundle == "com.kingstacker.libzora"
    }

    func accepts(id: String, token: UUID?, environment: String, autoRenewable: Bool, purchased: Bool) -> Bool {
        NativeCloudStoreKitProduct.contains(id) && self.token == token && environment == "sandbox"
            && autoRenewable && purchased
    }
}

// Only a server acknowledgement delivered within the same session can finish StoreKit delivery.
// The returned effective plan may instead reflect a manual grant or residual trial, so it
// never supplies an Apple-purchase success banner or changes access rights locally.
struct NativeCloudStoreKitAcknowledgement: Decodable {
    let verified: Bool

    var outcome: NativeStoreKitOutcome { verified ? .active : .retry }
}

struct NativeCloudStoreKitCatalogProduct: Equatable {
    let id: String
    let group: String
    let autoRenewableAnnual: Bool

    static func validPair(_ products: [Self]) -> Bool {
        products.count == 2 && products.allSatisfy { $0.autoRenewableAnnual && !$0.group.isEmpty }
            && products[0].group == products[1].group
            && NativeCloudStoreKitProduct.all.allSatisfy { candidate in products.contains { $0.id == candidate.productId } }
    }
}

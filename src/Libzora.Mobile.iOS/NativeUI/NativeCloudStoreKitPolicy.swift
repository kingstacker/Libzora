import Foundation

struct NativeCloudStoreKitProduct: Decodable, Equatable {
    let productId: String
    let plan: String
    let quotaBytes: Int64

    static let basic = Self(productId: "com.kingstacker.libzora.cloud.annual", plan: "cloud", quotaBytes: 5_000_000_000)
    static let plus = Self(productId: "com.kingstacker.libzora.cloud.plus.annual", plan: "cloud_plus", quotaBytes: 20_000_000_000)
    static let all = [basic, plus]
    static let sandboxQuotaBytes: Int64 = 500_000_000
    static let sandboxProducts = all.map { Self(productId: $0.productId, plan: $0.plan, quotaBytes: sandboxQuotaBytes) }
    static func forPlan(_ plan: String?) -> Self? { all.first { $0.plan == plan } }
    var name: String { plan == Self.basic.plan ? "Cloud" : "Cloud Plus" }

    /// This is a display catalog only, not an offer, receipt or entitlement.
    static func catalog(region: Int?) -> [Self] {
        region == 1 ? all : []
    }
    static func contains(_ id: String) -> Bool { all.contains { $0.productId == id } }
}

struct NativeCloudStoreKitConfiguration: Decodable {
    let enabled: Bool
    let products: [NativeCloudStoreKitProduct]
    let appAccountToken: UUID?
    let transactionEnvironment: String?

    func offer(for scope: NativeAccountScope, deployment: String?) -> NativeCloudStoreKitOffer? {
        guard NativeCloudStoreKitOffer.accepts(scope, deployment: deployment), enabled, transactionEnvironment == "sandbox", products.count == 2,
              NativeCloudStoreKitProduct.sandboxProducts.allSatisfy(products.contains),
              let appAccountToken, UUID(uuidString: scope.accountId) == appAccountToken else { return nil }
        return .init(scope: scope, token: appAccountToken)
    }
}

struct NativeCloudStoreKitOffer: Equatable {
    let scope: NativeAccountScope
    let token: UUID

    static func accepts(_ scope: NativeAccountScope, deployment: String?) -> Bool {
        deployment == "full-beta" && scope.region == 1 && scope.serverUrl == "https://sandbox.example.invalid"
    }

    static func isSandboxApp(environment: String, bundle: String, verified: Bool) -> Bool {
        verified && environment == "sandbox" && bundle == "com.kingstacker.libzora"
    }

    func accepts(id: String, token: UUID?, environment: String, autoRenewable: Bool, purchased: Bool, quantity: Int = 1) -> Bool {
        NativeCloudStoreKitProduct.contains(id) && self.token == token && environment == "sandbox"
            && autoRenewable && purchased && quantity == 1
    }
}

// Only a server acknowledgement delivered within the same session can finish StoreKit delivery.
// The returned effective plan may instead reflect a manual grant or residual trial, so it
// never supplies an Apple-purchase success banner or changes access rights locally.
struct NativeCloudStoreKitAcknowledgement: Decodable {
    let verified: Bool

    let transactionId: String?
    func outcome(for expectedTransaction: String) -> NativeStoreKitOutcome {
        guard verified, let id = UInt64(expectedTransaction), id > 0,
              String(id) == expectedTransaction, transactionId == expectedTransaction else { return .retry }
        return .active
    }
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

/// The role cache can expire while Apple's sheet owns the screen. Only the
/// exact operation's surviving login may keep rendering its progress/result.
enum NativeCloudRestorePresentation {
    static func belongs(to expected: NativeAccountScope, operation: NativeAccountScope?,
                        binding: NativeAccountScope?, session: NativeAccountScope?) -> Bool {
        expected == operation && expected == binding && expected == session
    }
}

/// Pure presentation state for the cloud subscription section while beta
/// access or StoreKit product metadata is being fetched. Never grants access.
enum NativeCloudCatalogPresentation: Equatable {
    case loading
    case ready
    case unavailable

    static func resolve(
        checkoutAuthorized: Bool,
        hasMatchingProduct: Bool,
        isLoadingCatalog: Bool,
        hasLoadedCatalog: Bool,
        canLoadCatalog: Bool
    ) -> Self {
        if checkoutAuthorized && hasMatchingProduct { return .ready }
        if checkoutAuthorized && (isLoadingCatalog || (!hasLoadedCatalog && canLoadCatalog)) {
            return .loading
        }
        return .unavailable
    }

    static func awaitingBetaAccess(
        fullBeta: Bool,
        signingOut: Bool,
        selectedPlanMatches: Bool,
        foreground: Bool,
        automatic: Bool,
        officialLoading: Bool,
        isInternalAccount: Bool,
        betaLoading: Bool,
        betaObserved: Bool,
        betaFailed: Bool
    ) -> Bool {
        guard fullBeta, !signingOut, selectedPlanMatches, foreground,
              officialLoading || isInternalAccount else { return false }
        return betaLoading || (automatic && !betaObserved && !betaFailed)
    }
}

/// Presentation evidence only. Never use this to choose a plan, finish a
/// transaction, authorize a checkout, compute quota, or unlock access.
enum NativeCloudUpgradePresentation {
    static let lifetime: TimeInterval = 20 * 60

    static func supersedesUnconfirmedMessage(activePlan: NativeCloudStoreKitProduct?, receipt: NativeStoreKitOutcome?) -> Bool {
        activePlan == .plus && (receipt == .pending || receipt == .retry || receipt == .unavailable)
    }

    struct Receipt: Equatable {
        let id: UInt64
        let originalId: UInt64
        let product: String
        let group: String?
        let accountToken: UUID?
        let environment: String
        let bundle: String
        let autoRenewable: Bool
        let purchased: Bool
        let quantity: Int
        let upgraded: Bool
        let revoked: Bool
        let purchasedAt: Date
        let expiresAt: Date?

        func matches(_ scope: NativeAccountScope) -> Bool {
            id > 0 && originalId > 0 && accountToken != nil
                && accountToken == UUID(uuidString: scope.accountId) && environment == "sandbox"
                && bundle == "com.kingstacker.libzora" && autoRenewable && purchased && quantity == 1
        }
    }

    struct Evidence: Equatable {
        let scope: NativeAccountScope
        let transactionId: UInt64
        let purchasedAt: Date
        let deadline: Date

        static func fromVerifiedReceipts(old: Receipt, target: Receipt, scope: NativeAccountScope,
                                         deployment: String?, now: Date) -> Self? {
            guard NativeCloudStoreKitOffer.accepts(scope, deployment: deployment),
                  old.matches(scope), target.matches(scope), old.id != target.id,
                  old.originalId == target.originalId, let group = old.group, !group.isEmpty, group == target.group,
                  old.product == NativeCloudStoreKitProduct.basic.productId,
                  target.product == NativeCloudStoreKitProduct.plus.productId,
                  old.upgraded, !old.revoked, !target.upgraded, !target.revoked,
                  old.purchasedAt <= target.purchasedAt, target.purchasedAt <= now,
                  let oldEnd = old.expiresAt, target.purchasedAt <= oldEnd,
                  let expires = target.expiresAt else { return nil }
            let deadline = min(expires, target.purchasedAt.addingTimeInterval(lifetime))
            guard now < deadline else { return nil }
            return .init(scope: scope, transactionId: target.id, purchasedAt: target.purchasedAt, deadline: deadline)
        }
    }

    struct State: Equatable {
        private(set) var evidence: Evidence?
        // A resolved receipt must not reappear on scene resume or redelivery.
        private var resolvedPurchaseAt: Date?
        private var rejectedId: UInt64?
        private var lastRecentRejection: Date?
        private var officialResolutionAt: Date?

        mutating func observe(_ candidate: Evidence, expected: NativeAccountScope, now: Date) {
            guard candidate.scope == expected, now < candidate.deadline,
                  candidate.transactionId != rejectedId,
                  resolvedPurchaseAt.map({ candidate.purchasedAt > $0 }) != false,
                  evidence.map({ candidate.purchasedAt > $0.purchasedAt }) != false else { return }
            evidence = candidate
        }

        mutating func reject(_ transactionId: UInt64, purchasedAt: Date, now: Date) {
            if evidence?.transactionId == transactionId || now < purchasedAt.addingTimeInterval(NativeCloudUpgradePresentation.lifetime) {
                lastRecentRejection = now
            }
            if evidence?.transactionId == transactionId { evidence = nil }
            if resolvedPurchaseAt.map({ purchasedAt >= $0 }) != false {
                rejectedId = transactionId
                resolvedPurchaseAt = purchasedAt
            }
        }

        mutating func confirmed(targetAt readAt: Date) {
            if officialResolutionAt.map({ readAt >= $0 }) != false { officialResolutionAt = readAt }
            if resolvedPurchaseAt.map({ readAt > $0 }) != false { resolvedPurchaseAt = readAt }
            if let current = evidence, current.purchasedAt <= readAt { evidence = nil }
        }

        /// Require fresh, authoritative *current* Cloud, even if there's
        /// separately either Apple evidence or a verified pending server hint.
        func deadline(expected: NativeAccountScope, activePlan: NativeCloudStoreKitProduct?,
                      serverDeadline: Date?, observedAt: Date, now: Date) -> Date? {
            guard activePlan == .basic else { return nil }
            let localDeadline = evidence.flatMap { $0.scope == expected && now < $0.deadline ? $0.deadline : nil }
            let trustedServer = lastRecentRejection.map { observedAt > $0 } != false
                && officialResolutionAt.map { observedAt > $0 } != false ? serverDeadline : nil
            return [localDeadline, trustedServer].compactMap { $0 }.filter { now < $0 }.min()
        }
    }
}

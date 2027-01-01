import Foundation

@main
enum CloudStoreKitLogicTests {
    static func main() throws {
        let token = UUID()
        let sandbox = "https://sandbox.libzora.org"
        func scope(_ region: Int = 1, _ origin: String = sandbox, _ id: UUID = token, _ generation: Int64 = 3) -> NativeAccountScope {
            .init(region: region, accountId: id.uuidString, serverUrl: origin, sessionGeneration: generation)
        }
        let original = scope()
        let catalog = NativeCloudStoreKitProduct.all
        precondition(NativeCloudStoreKitProduct.catalog(region: 1) == catalog)
        for blockedRegion in [nil, 0, 2, 42] as [Int?] {
            precondition(NativeCloudStoreKitProduct.catalog(region: blockedRegion).isEmpty)
        }
        precondition(catalog.map(\.plan) == ["cloud", "cloud_plus"])
        precondition(catalog.map(\.name) == ["Cloud", "Cloud Plus"])
        precondition(catalog.map(\.quotaBytes) == [5_000_000_000, 20_000_000_000])
        precondition(NativeCloudStoreKitProduct.forPlan("cloud") == .basic)
        precondition(NativeCloudStoreKitProduct.forPlan("cloud_plus") == .plus)
        for nonCloud in [nil, "free", "trial", "lifetime", "invalid"] as [String?] {
            precondition(NativeCloudStoreKitProduct.forPlan(nonCloud) == nil)
        }
        precondition(NativeCloudStoreKitProduct.sandboxProducts.allSatisfy { $0.quotaBytes == 1_000_000_000 })
        let config = NativeCloudStoreKitConfiguration(enabled: true, products: NativeCloudStoreKitProduct.sandboxProducts.reversed(), appAccountToken: token, transactionEnvironment: "sandbox")
        guard let offer = config.offer(for: original, deployment: "full-beta") else { fatalError("missing exact offer") }
        precondition(offer != config.offer(for: scope(1, sandbox, token, 4), deployment: "full-beta"))
        for candidate in [scope(0), scope(1, "https://api.libzora.org"), scope(1, sandbox, UUID())] {
            precondition(config.offer(for: candidate, deployment: "full-beta") == nil)
        }
        for deployment in [nil, "production", "apple-sandbox", "sandbox"] {
            precondition(config.offer(for: original, deployment: deployment) == nil)
        }
        precondition(NativeCloudStoreKitConfiguration(enabled: false, products: NativeCloudStoreKitProduct.sandboxProducts, appAccountToken: token, transactionEnvironment: "sandbox")
            .offer(for: original, deployment: "full-beta") == nil)
        for products in [[], [catalog[0]], [catalog[0], catalog[0]],
             [catalog[0], .init(productId: catalog[1].productId, plan: catalog[1].plan, quotaBytes: 40)]] {
            precondition(NativeCloudStoreKitConfiguration(enabled: true, products: products, appAccountToken: token, transactionEnvironment: "sandbox")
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
            precondition(!offer.accepts(id: candidate.productId, token: token, environment: "sandbox", autoRenewable: true, purchased: true, quantity: 0))
            precondition(!offer.accepts(id: candidate.productId, token: token, environment: "sandbox", autoRenewable: true, purchased: true, quantity: 2))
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
        precondition(NativeCloudStoreKitAcknowledgement(verified: true, transactionId: "789").outcome(for: "789") == .active)
        precondition(NativeCloudStoreKitAcknowledgement(verified: false, transactionId: "789").outcome(for: "789") == .retry)
        precondition(NativeCloudStoreKitAcknowledgement(verified: true, transactionId: "789").outcome(for: "790") == .retry)
        let missing = try? JSONDecoder().decode(NativeCloudStoreKitAcknowledgement.self, from: Data("{}".utf8))
        precondition(missing == nil)

        let restoreA = NativeAccountScope(region: 1, accountId: "synthetic-A", serverUrl: "https://sandbox.libzora.org", sessionGeneration: 4)
        let restoreB = NativeAccountScope(region: 1, accountId: "synthetic-B", serverUrl: restoreA.serverUrl, sessionGeneration: 4)
        let restoreNewLogin = NativeAccountScope(region: 1, accountId: "synthetic-A", serverUrl: restoreA.serverUrl, sessionGeneration: 5)
        let restoreElsewhere = NativeAccountScope(region: 1, accountId: "synthetic-A", serverUrl: "https://other.example.invalid", sessionGeneration: 4)
        precondition(NativeCloudRestorePresentation.belongs(to: restoreA, operation: restoreA, binding: restoreA, session: restoreA))
        precondition(!NativeCloudRestorePresentation.belongs(to: restoreA, operation: nil, binding: restoreA, session: restoreA))
        precondition(!NativeCloudRestorePresentation.belongs(to: restoreA, operation: restoreA, binding: nil, session: restoreA))
        precondition(!NativeCloudRestorePresentation.belongs(to: restoreA, operation: restoreA, binding: restoreA, session: nil))
        precondition(!NativeCloudRestorePresentation.belongs(to: restoreA, operation: restoreA, binding: restoreA, session: restoreB))
        precondition(!NativeCloudRestorePresentation.belongs(to: restoreA, operation: restoreA, binding: restoreA, session: restoreNewLogin))
        precondition(!NativeCloudRestorePresentation.belongs(to: restoreA, operation: restoreA, binding: restoreA, session: restoreElsewhere))
        typealias Upgrade = NativeCloudUpgradePresentation
        let now = Date(timeIntervalSince1970: 2_000_000_000)
        func t(_ seconds: TimeInterval) -> Date { now.addingTimeInterval(seconds) }
        func receipt(_ product: NativeCloudStoreKitProduct, _ id: UInt64, chain: UInt64 = 11, group: String? = "a",
                     owner: UUID? = token, environment: String = "sandbox", identity: String = "com.kingstacker.libzora",
                     auto: Bool = true, purchased: Bool = true, quantity: Int = 1, upgraded: Bool = false, revoked: Bool = false,
                     started: Date, until: Date?) -> Upgrade.Receipt {
            .init(id: id, originalId: chain, product: product.productId, group: group, accountToken: owner,
                  environment: environment, bundle: identity, autoRenewable: auto, purchased: purchased,
                  quantity: quantity, upgraded: upgraded, revoked: revoked, purchasedAt: started, expiresAt: until)
        }
        let old = receipt(.basic, 11, upgraded: true, started: t(-100), until: t(80))
        let paid = receipt(.plus, 12, started: t(-5), until: t(120))
        func evidence(_ old: Upgrade.Receipt, _ target: Upgrade.Receipt = paid, _ session: NativeAccountScope = original,
                      _ deployment: String = "full-beta", _ at: Date = now) -> Upgrade.Evidence? {
            Upgrade.Evidence.fromVerifiedReceipts(old: old, target: target, scope: session, deployment: deployment, now: at)
        }
        var assertions = 0
        func require(_ test: Bool) { precondition(test); assertions += 1 }
        guard let proof = evidence(old) else { fatalError("same-account same-chain verified upgrade not recognized") }
        require(proof.deadline == t(120))
        for wrong in [
            receipt(.plus, 12, chain: 9, started: t(-5), until: t(120)),
            receipt(.plus, 12, group: "b", started: t(-5), until: t(120)),
            receipt(.plus, 12, group: nil, started: t(-5), until: t(120)),
            receipt(.plus, 12, owner: nil, started: t(-5), until: t(120)),
            receipt(.plus, 12, owner: UUID(), started: t(-5), until: t(120)),
            receipt(.plus, 12, environment: "production", started: t(-5), until: t(120)),
            receipt(.plus, 12, identity: "com.example.other", started: t(-5), until: t(120)),
            receipt(.plus, 12, auto: false, started: t(-5), until: t(120)),
            receipt(.plus, 12, purchased: false, started: t(-5), until: t(120)),
            receipt(.plus, 12, quantity: 0, started: t(-5), until: t(120)),
            receipt(.plus, 12, quantity: 2, started: t(-5), until: t(120)),
            receipt(.plus, 12, revoked: true, started: t(-5), until: t(120)),
            receipt(.plus, 12, upgraded: true, started: t(-5), until: t(120)),
            receipt(.plus, 12, started: t(1), until: t(120)),
            receipt(.plus, 12, started: t(-150), until: t(120)),
            receipt(.plus, 12, started: t(-5), until: t(0)),
            receipt(.plus, 12, started: t(-5), until: nil),
            receipt(.plus, 11, started: t(-5), until: t(120)),
            receipt(.basic, 12, started: t(-5), until: t(120))
        ] { require(evidence(old, wrong) == nil) }
        require(evidence(receipt(.basic, 11, started: t(-100), until: t(80))) == nil)
        require(evidence(receipt(.basic, 11, upgraded: true, revoked: true, started: t(-100), until: t(80))) == nil)
        require(evidence(old, paid, original, "production") == nil)
        require(evidence(old, paid, scope(2)) == nil)
        require(evidence(old, paid, original, "full-beta", t(120)) == nil)
        require(evidence(old, receipt(.plus, 12, started: t(-5), until: t(3600)))?.deadline == t(1195))
        var pending = Upgrade.State()
        func badge(_ state: Upgrade.State, current: NativeCloudStoreKitProduct? = .basic,
                   remote: Date? = nil, readAt: Date = now, at: Date = now,
                   session: NativeAccountScope = original) -> Date? {
            state.deadline(expected: session, activePlan: current, serverDeadline: remote, observedAt: readAt, now: at)
        }
        require(badge(pending) == nil)
        require(badge(pending, current: nil, remote: t(80)) == nil)
        require(badge(pending, current: .plus, remote: t(80)) == nil)
        require(badge(pending, remote: t(80)) == t(80))
        require(badge(pending, remote: t(80), at: t(80)) == nil)
        pending.observe(proof, expected: scope(1, sandbox, token, 4), now: now)
        require(pending.evidence == nil)
        pending.observe(proof, expected: original, now: now)
        require(badge(pending) == t(120))
        require(badge(pending, current: .plus) == nil)
        require(badge(pending, current: nil) == nil)
        require(badge(pending, remote: t(80)) == t(80))
        require(badge(pending, at: t(120)) == nil)
        require(badge(pending, session: scope(1, sandbox, token, 4)) == nil)
        require(badge(pending, session: scope(1, sandbox, UUID())) == nil)
        let duplicate = pending
        pending.observe(proof, expected: original, now: t(20))
        require(pending == duplicate)
        var confirmed = pending
        confirmed.confirmed(targetAt: t(5))
        confirmed.observe(proof, expected: original, now: t(8))
        require(badge(confirmed) == nil)
        var lateConfirmation = pending
        lateConfirmation.confirmed(targetAt: t(-10))
        require(badge(lateConfirmation) == t(120))
        pending.reject(12, purchasedAt: t(-5), now: t(5))
        pending.observe(proof, expected: original, now: t(6))
        require(badge(pending) == nil)
        require(badge(pending, remote: t(80), readAt: now, at: t(5)) == nil)
        require(badge(pending, remote: t(80), readAt: t(6), at: t(6)) == t(80))
        for receipt in [NativeStoreKitOutcome.retry, .pending, .unavailable] {
            require(Upgrade.supersedesUnconfirmedMessage(activePlan: .plus, receipt: receipt))
            require(!Upgrade.supersedesUnconfirmedMessage(activePlan: .basic, receipt: receipt))
        }
        require(!Upgrade.supersedesUnconfirmedMessage(activePlan: .plus, receipt: .mismatch))
        typealias CatalogState = NativeCloudCatalogPresentation
        require(CatalogState.resolve(checkoutAuthorized: true, hasMatchingProduct: true, isLoadingCatalog: false, hasLoadedCatalog: true, canLoadCatalog: true) == .ready)
        require(CatalogState.resolve(checkoutAuthorized: true, hasMatchingProduct: true, isLoadingCatalog: true, hasLoadedCatalog: true, canLoadCatalog: true) == .ready)
        require(CatalogState.resolve(checkoutAuthorized: true, hasMatchingProduct: false, isLoadingCatalog: true, hasLoadedCatalog: false, canLoadCatalog: true) == .loading)
        require(CatalogState.resolve(checkoutAuthorized: true, hasMatchingProduct: false, isLoadingCatalog: false, hasLoadedCatalog: false, canLoadCatalog: true) == .loading)
        require(CatalogState.resolve(checkoutAuthorized: true, hasMatchingProduct: false, isLoadingCatalog: false, hasLoadedCatalog: true, canLoadCatalog: true) == .unavailable)
        require(CatalogState.resolve(checkoutAuthorized: true, hasMatchingProduct: false, isLoadingCatalog: false, hasLoadedCatalog: false, canLoadCatalog: false) == .unavailable)
        require(CatalogState.resolve(checkoutAuthorized: false, hasMatchingProduct: true, isLoadingCatalog: true, hasLoadedCatalog: false, canLoadCatalog: true) == .unavailable)
        require(CatalogState.awaitingBetaAccess(fullBeta: true, signingOut: false, selectedPlanMatches: true, foreground: true, automatic: true, officialLoading: false, isInternalAccount: true, betaLoading: true, betaObserved: false, betaFailed: false))
        require(CatalogState.awaitingBetaAccess(fullBeta: true, signingOut: false, selectedPlanMatches: true, foreground: true, automatic: true, officialLoading: false, isInternalAccount: true, betaLoading: false, betaObserved: false, betaFailed: false))
        require(!CatalogState.awaitingBetaAccess(fullBeta: true, signingOut: false, selectedPlanMatches: true, foreground: true, automatic: true, officialLoading: false, isInternalAccount: true, betaLoading: false, betaObserved: true, betaFailed: false))
        require(!CatalogState.awaitingBetaAccess(fullBeta: true, signingOut: false, selectedPlanMatches: true, foreground: true, automatic: true, officialLoading: false, isInternalAccount: true, betaLoading: false, betaObserved: false, betaFailed: true))
        require(!CatalogState.awaitingBetaAccess(fullBeta: true, signingOut: false, selectedPlanMatches: true, foreground: true, automatic: false, officialLoading: false, isInternalAccount: true, betaLoading: false, betaObserved: false, betaFailed: false))
        require(!CatalogState.awaitingBetaAccess(fullBeta: true, signingOut: false, selectedPlanMatches: true, foreground: true, automatic: true, officialLoading: false, isInternalAccount: false, betaLoading: false, betaObserved: false, betaFailed: false))
        require(!CatalogState.awaitingBetaAccess(fullBeta: false, signingOut: false, selectedPlanMatches: true, foreground: true, automatic: true, officialLoading: false, isInternalAccount: true, betaLoading: true, betaObserved: false, betaFailed: false))
        require(!CatalogState.awaitingBetaAccess(fullBeta: true, signingOut: true, selectedPlanMatches: true, foreground: true, automatic: true, officialLoading: false, isInternalAccount: true, betaLoading: true, betaObserved: false, betaFailed: false))
        require(!CatalogState.awaitingBetaAccess(fullBeta: true, signingOut: false, selectedPlanMatches: false, foreground: true, automatic: true, officialLoading: false, isInternalAccount: true, betaLoading: true, betaObserved: false, betaFailed: false))
        print("Cloud upgrade evidence/presentation: \(assertions) assertions passed")
        print("Cloud StoreKit capability, StoreKit metadata, environment/ownership/session, and acknowledgement checks passed")
    }
}

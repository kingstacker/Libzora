import StoreKit
import SwiftUI
import UIKit

/// Separate only the Cloud subscription flow; Pro continues to own its own receipt type and UI.
@MainActor
final class NativeCloudPurchase: ObservableObject {
    enum ActiveAction: Equatable {
        case subscribe(String)
        case restore
    }

    @Published private(set) var offer: NativeCloudStoreKitOffer?
    @Published private(set) var products: [Product] = []
    @Published private(set) var busy = false
    @Published private(set) var activeAction: ActiveAction?
    @Published private(set) var loadingScope: NativeAccountScope?
    @Published private(set) var loadedScope: NativeAccountScope?
    @Published private(set) var result: NativeStoreKitOutcome?
    @Published private(set) var restoreResult: NativeStoreKitOutcome?
    @Published private var restoreScope: NativeAccountScope?
    @Published private(set) var upgrade = NativeCloudUpgradePresentation.State()
    @Published private(set) var billingRetryScope: NativeAccountScope?

    func isLocalBillingRetry(for expected: NativeAccountScope) -> Bool {
        billingRetryScope == expected && scope == expected && store?.account?.scope == expected
    }

    func isLoadingCatalog(for expected: NativeAccountScope) -> Bool {
        loadingScope == expected && scope == expected && store?.account?.scope == expected
    }

    func hasLoadedCatalog(for expected: NativeAccountScope) -> Bool {
        loadedScope == expected && scope == expected && store?.account?.scope == expected
    }

    func canLoadCatalog(for expected: NativeAccountScope) -> Bool {
        scope == expected && store?.account?.scope == expected
            && store?.canRefreshAutomatically == true && store?.account?.requiresDataRestart == false
    }

    /// Keeps only an already-started restore's presentation. Not a checkout
    /// credential; stale/mismatched accounts still cannot invoke StoreKit.
    func restorePresentation(for expected: NativeAccountScope) -> Bool {
        NativeCloudRestorePresentation.belongs(to: expected, operation: restoreScope,
                                               binding: scope, session: store?.account?.scope)
    }
    private weak var store: NativeStore?
    private var scope: NativeAccountScope?
    private var listener: Task<Void, Never>?
    private var recovery: Task<Void, Never>?
    private var upgradeProbe: Task<Void, Never>?
    private var pendingUpgradeProbeUpdate = false
    private var loadingID = UUID()
    private var loadingTask: Task<Void, Never>?
    private var catalog = NativeMembershipCatalogFreshness<NativeAccountScope>()
    private var inFlight: Set<UInt64> = []
    private var seenRevocations: Set<UInt64> = []

    private var deployment: String? { Bundle.main.object(forInfoDictionaryKey: "LibzoraAccountDeployment") as? String }

    deinit {
        listener?.cancel()
        recovery?.cancel()
        upgradeProbe?.cancel()
        loadingTask?.cancel()
    }

    func bind(_ store: NativeStore) {
        self.store = store
        let next = store.canRefreshAutomatically && store.account?.requiresDataRestart == false
            ? (store.account?.scope).flatMap { NativeCloudStoreKitOffer.accepts($0, deployment: deployment) ? $0 : nil }
            : nil
        guard next != scope else { return }
        scope = next
        seenRevocations.removeAll()
        listener?.cancel()
        recovery?.cancel()
        recovery = nil
        upgradeProbe?.cancel()
        upgradeProbe = nil
        pendingUpgradeProbeUpdate = false
        upgrade = .init()
        loadingID = UUID()
        loadingTask?.cancel()
        loadingTask = nil
        loadingScope = nil
        loadedScope = nil
        catalog.reset()
        offer = nil
        products = []
        result = nil
        restoreResult = nil
        restoreScope = nil
        billingRetryScope = nil
        busy = false
        activeAction = nil
        guard let next else { return }
        listener = Task { [weak self] in
            for await update in StoreKit.Transaction.updates {
                guard !Task.isCancelled else { break }
                await self?.process(update, scope: next)
            }
        }
        retryUnfinished(next)
        inspectVerifiedUpgrade(next)
    }

    private func current(_ expected: NativeAccountScope) -> Bool {
        !Task.isCancelled && scope == expected && store?.account?.scope == expected
            && store?.canRefreshAutomatically == true && store?.account?.requiresDataRestart == false
    }

    private func configuration(_ expected: NativeAccountScope) async throws -> NativeCloudStoreKitOffer? {
        guard current(expected), let store else { throw CancellationError() }
        let config: NativeCloudStoreKitConfiguration = try await store.request(
            "settings.membership.storekit.cloud.configuration", expected.bridgeArguments, timeoutNanoseconds: 15_000_000_000)
        guard current(expected) else { throw CancellationError() }
        let offer = config.offer(for: expected, deployment: deployment)
        #if DEBUG
        NSLog("[LibzoraCloudStoreKit] config enabled=%d products=%d env=%@ matched=%d",
              config.enabled ? 1 : 0, config.products.count, config.transactionEnvironment ?? "nil", offer != nil ? 1 : 0)
        #endif
        return offer
    }

    // Reject a mislabeled archive before opening the payment sheet, not just after delivery.
    // Do not call AppTransaction.refresh() or prompt for Apple credentials here.
    private static func verifySandboxInstall() async -> Bool {
        #if DEBUG
        guard Bundle.main.bundleIdentifier == "com.kingstacker.libzora" else { return false }
        if #available(iOS 16.0, *), let result = try? await AppTransaction.shared,
           case .verified(let app) = result {
            return app.bundleID == "com.kingstacker.libzora"
                && app.environment.rawValue.lowercased() != "production"
        }
        // Local Apple Development Debug builds installed over USB/WiFi may not carry a TestFlight
        // AppTransaction receipt yet. StoreKit transaction checks and server Sandbox API validation
        // still enforce Sandbox-only delivery.
        return true
        #else
        guard #available(iOS 16.0, *), let result = try? await AppTransaction.shared,
              case .verified(let app) = result else { return false }
        return NativeCloudStoreKitOffer.isSandboxApp(environment: app.environment.rawValue.lowercased(),
                                                     bundle: app.bundleID, verified: true)
        #endif
    }

    private func existingSubscriptionStatus(
        for products: [Product]
    ) async -> (state: Product.SubscriptionInfo.RenewalState, entry: VerificationResult<StoreKit.Transaction>)? {
        guard let subscription = products.first?.subscription,
              let statuses = try? await subscription.status else { return nil }
        let priority: (Product.SubscriptionInfo.RenewalState) -> Int? = { state in
            switch state {
            case .subscribed: return 0
            case .inGracePeriod: return 1
            case .inBillingRetryPeriod: return 2
            default: return nil
            }
        }
        return statuses
            .compactMap { status -> (rank: Int, state: Product.SubscriptionInfo.RenewalState, entry: VerificationResult<StoreKit.Transaction>)? in
                guard let rank = priority(status.state),
                      let entry = Self.candidate(status.transaction) else { return nil }
                return (rank, status.state, entry)
            }
            .sorted { $0.rank < $1.rank }
            .first
            .map { ($0.state, $0.entry) }
    }

    func load(_ expected: NativeAccountScope, force: Bool = false) async {
        guard current(expected), !busy else { return }
        // Owned here rather than by a List row so switching plans or view
        // redraws do not cancel and restart the same provider request.
        if let existing = loadingTask, loadingScope == expected {
            await existing.value
            return
        }
        guard catalog.shouldLoad(expected, at: .now, force: force) else { return }
        loadingTask?.cancel()
        let id = UUID()
        loadingID = id
        loadingScope = expected
        if force || offer?.scope != expected {
            offer = nil
            products = []
            billingRetryScope = nil
        }
        if result != .pending { result = nil }
        let read = Task<Void, Never> { [weak self] in
            await self?.readCatalog(expected, id: id)
        }
        loadingTask = read
        await read.value
        if loadingID == id {
            loadingTask = nil
            if loadingScope == expected { loadingScope = nil }
        }
    }

    private func readCatalog(_ expected: NativeAccountScope, id: UUID) async {
        defer {
            if loadingID == id, loadingScope == expected { loadingScope = nil }
        }
        do {
            async let sandboxCheck = Self.verifySandboxInstall()
            guard let candidate = try await configuration(expected), loadingID == id, current(expected), !busy else {
                #if DEBUG
                NSLog("[LibzoraCloudStoreKit] stage=config_disabled")
                #endif
                if loadingID == id, current(expected), !busy {
                    offer = nil; products = []; billingRetryScope = nil
                    catalog.reset()
                    loadedScope = expected
                    if result != .pending { result = .unavailable }
                }
                return
            }
            let sandbox = await sandboxCheck
            guard loadingID == id, current(expected), !busy else { return }
            guard sandbox else {
                #if DEBUG
                NSLog("[LibzoraCloudStoreKit] stage=sandbox_check_failed")
                #endif
                offer = nil; products = []; billingRetryScope = nil
                catalog.reset()
                loadedScope = expected
                result = .unavailable
                return
            }
            let found = try await Product.products(for: NativeCloudStoreKitProduct.all.map(\.productId))
            guard loadingID == id, current(expected), !busy else { return }
            let catalogProducts = found.map { product in
                let subscription = product.subscription
                return NativeCloudStoreKitCatalogProduct(id: product.id, group: subscription?.subscriptionGroupID ?? "",
                   autoRenewableAnnual: product.type == .autoRenewable && subscription?.subscriptionPeriod.unit == .year
                        && subscription?.subscriptionPeriod.value == 1)
            }
            guard NativeCloudStoreKitCatalogProduct.validPair(catalogProducts) else {
                #if DEBUG
                NSLog("[LibzoraCloudStoreKit] stage=products_invalid count=%d", found.count)
                #endif
                offer = nil; products = []; billingRetryScope = nil
                catalog.reset()
                loadedScope = expected
                result = .unavailable
                return
            }
            #if DEBUG
            NSLog("[LibzoraCloudStoreKit] stage=ready count=%d", found.count)
            #endif
            offer = candidate
            let orderedProducts = NativeCloudStoreKitProduct.all.compactMap { p in found.first { $0.id == p.productId } }
            products = orderedProducts
            billingRetryScope = nil
            catalog.record(expected, at: .now)
            loadedScope = expected
            if result == .unavailable { result = nil }
            if let existing = await existingSubscriptionStatus(for: orderedProducts),
               loadingID == id, current(expected),
               existing.state == .inBillingRetryPeriod,
               case .verified(let tx) = existing.entry, tx.appAccountToken == candidate.token {
                billingRetryScope = expected
            }
        } catch {
            #if DEBUG
            NSLog("[LibzoraCloudStoreKit] stage=error code=%@", (error as? NativeFailure)?.code ?? String(describing: type(of: error)))
            #endif
            if current(expected), loadingID == id, !busy {
                offer = nil; products = []; billingRetryScope = nil
                catalog.reset()
                loadedScope = expected
                if result != .pending { result = .unavailable }
            }
        }
    }

    func perform(productId: String?, expected: NativeAccountScope) async {
        guard !busy, let offer, expected == offer.scope, current(expected) else { return }
        // A restore can ask Apple to authenticate; only the explicit Restore button calls it.
        if productId != nil, result == .pending || upgrade.evidence.map({ .now < $0.deadline }) == true {
            return
        }
        busy = true
        activeAction = productId.map(ActiveAction.subscribe) ?? .restore
        loadingID = UUID()
        loadingTask?.cancel()
        loadingTask = nil
        loadingScope = nil
        result = nil
        restoreScope = productId == nil ? expected : nil
        restoreResult = nil
        func publish(_ outcome: NativeStoreKitOutcome) {
            guard current(expected) else { return }
            if productId == nil { restoreResult = outcome }
            else { result = outcome }
        }
        defer {
            if scope == expected {
                busy = false
                activeAction = nil
            }
        }
        do {
            guard try await configuration(expected) == offer else {
                if current(expected) { self.offer = nil; products = []; catalog.reset(); loadedScope = expected; publish(.unavailable) }
                return
            }
            let sandbox = await Self.verifySandboxInstall()
            guard current(expected) else { return }
            guard sandbox else { self.offer = nil; products = []; catalog.reset(); loadedScope = expected; publish(.unavailable); return }
            if productId == nil {
                try await AppStore.sync()
                // The person may spend longer than the role proof or temporary
                // Beta purchase window on Apple's sheet. Never reuse a stale
                // offer to post a receipt, and never invoke Apple a second time.
                guard try await configuration(expected) == offer else {
                    if current(expected) { self.offer = nil; products = []; catalog.reset(); loadedScope = expected; publish(.unavailable) }
                    return
                }
            }
            var scopedEntries: [VerificationResult<StoreKit.Transaction>] = []
            for await entry in StoreKit.Transaction.currentEntitlements {
                guard current(expected) else { return }
                if let candidate = Self.candidate(entry) {
                    scopedEntries.append(candidate)
                }
            }
            guard current(expected) else { return }
            if productId == nil {
                // Active subscription group entries normally supply only the effective plan.
                // Inactive, revoked or upgraded historical receipts are posted only when they
                // are the latest item found for a known SKU; the server resolves the group.
                if scopedEntries.isEmpty {
                    for id in NativeCloudStoreKitProduct.all.map(\.productId) {
                        guard current(expected) else { return }
                        if let latest = await StoreKit.Transaction.latest(for: id), let candidate = Self.candidate(latest) {
                            scopedEntries.append(candidate)
                        }
                    }
                }
                var outcomes: [NativeStoreKitOutcome] = []
                for entry in scopedEntries {
                    guard current(expected) else { return }
                    outcomes.append(await deliver(entry, offer: offer))
                }
                guard current(expected) else { return }
                publish(outcomes.contains(.unavailable) ? .unavailable : outcomes.contains(.retry) ? .retry
                    : outcomes.contains(.active) ? .active : outcomes.contains(.mismatch) ? .mismatch : .noneFound)
                return
            }
            // Do not issue a new purchase for previous/pending subscriptions or transfer someone
            // else's subscription. Manage an existing subscription in Apple Account settings.
            if let previous = scopedEntries.first {
                let outcome = await deliver(previous, offer: offer)
                if current(expected) { result = outcome }
                return
            }
            guard let productId, let product = products.first(where: { $0.id == productId }) else {
                result = .unavailable
                return
            }
            if let existing = await existingSubscriptionStatus(for: [product]) {
                guard current(expected) else { return }
                if existing.state == .inBillingRetryPeriod,
                   case .verified(let tx) = existing.entry, tx.appAccountToken == offer.token {
                    billingRetryScope = expected
                }
                let outcome = await deliver(existing.entry, offer: offer)
                if current(expected) { result = outcome }
                return
            }
            guard store?.serverMaintenance == false && current(expected) else { return }
            let purchase = try await product.purchase(options: [.appAccountToken(offer.token)])
            guard current(expected) else { return }
            let outcome: NativeStoreKitOutcome
            switch purchase {
            case .success(let entry): outcome = await deliver(entry, offer: offer)
            case .pending: outcome = .pending
            case .userCancelled: outcome = .cancelled
            @unknown default: outcome = .retry
            }
            if current(expected) { result = outcome }
        } catch StoreKitError.userCancelled {
            publish(.cancelled)
        } catch {
            publish(.retry)
        }
    }

    func resumeDelivery() {
        if let scope {
            retryUnfinished(scope)
            inspectVerifiedUpgrade(scope)
        }
    }

    func openManageSubscriptions(for expected: NativeAccountScope, onDismiss: @escaping () -> Void) async {
        guard current(expected) else { return }
        let scenes = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }
        if let scene = scenes.first(where: { $0.activationState == .foregroundActive }) ?? scenes.first {
            do {
                try await AppStore.showManageSubscriptions(in: scene)
                if current(expected) {
                    resumeDelivery()
                    onDismiss()
                }
                return
            } catch {
                // Fall back to Apple's subscriptions URL below when StoreKit's sheet fails to present.
            }
        }
        if let url = URL(string: "https://apps.apple.com/account/subscriptions") {
            _ = await UIApplication.shared.open(url)
        }
    }

    private func retryUnfinished(_ expected: NativeAccountScope) {
        guard current(expected), !busy, recovery == nil else { return }
        recovery = Task { [weak self] in
            defer { if self?.scope == expected { self?.recovery = nil } }
            for await entry in StoreKit.Transaction.unfinished {
                guard !Task.isCancelled else { break }
                await self?.process(entry, scope: expected)
            }
        }
    }

    private func process(_ entry: VerificationResult<StoreKit.Transaction>, scope expected: NativeAccountScope) async {
        guard current(expected), case .verified(let transaction) = entry,
              transaction.appAccountToken == UUID(uuidString: expected.accountId),
              Self.candidate(entry) != nil else { return }
        let proof = Self.presentationReceipt(transaction)
        if proof.matches(expected), proof.product == NativeCloudStoreKitProduct.plus.productId {
            if proof.revoked || proof.upgraded || proof.expiresAt.map({ $0 <= .now }) == true {
                downgradeUpgradePresentation(proof.id, purchasedAt: proof.purchasedAt)
            } else {
                inspectVerifiedUpgrade(expected, onStoreKitUpdate: true)
            }
        } else if proof.matches(expected), proof.upgraded {
            inspectVerifiedUpgrade(expected, onStoreKitUpdate: true)
        }
        guard !busy else { return }
        // Apple has verified that the matching-account transaction was revoked.
        // Discard stale UI immediately; only the server may establish replacement rights.
        if transaction.revocationDate != nil, transaction.productType == .autoRenewable,
           transaction.ownershipType == .purchased, seenRevocations.insert(transaction.id).inserted {
            store?.updateMembershipPresentation(expected)
        }
        guard let config = try? await configuration(expected), !busy, current(expected) else { return }
        let outcome = await deliver(entry, offer: config)
        if !busy, current(expected), outcome == .active { result = outcome }
    }

    func observeOfficialUpgradeResolution(_ readAt: Date, expected: NativeAccountScope) {
        guard current(expected) else { return }
        var next = upgrade
        next.confirmed(targetAt: readAt)
        if next != upgrade { upgrade = next }
    }

    private func downgradeUpgradePresentation(_ transactionId: UInt64, purchasedAt: Date) {
        var next = upgrade
        next.reject(transactionId, purchasedAt: purchasedAt, now: .now)
        if next != upgrade { upgrade = next }
    }

    private static func presentationReceipt(_ transaction: StoreKit.Transaction) -> NativeCloudUpgradePresentation.Receipt {
        .init(id: transaction.id, originalId: transaction.originalID, product: transaction.productID,
              group: transaction.subscriptionGroupID, accountToken: transaction.appAccountToken,
              environment: receiptEnvironment(transaction), bundle: transaction.appBundleID,
              autoRenewable: transaction.productType == .autoRenewable, purchased: transaction.ownershipType == .purchased,
              quantity: transaction.purchasedQuantity, upgraded: transaction.isUpgraded, revoked: transaction.revocationDate != nil,
              purchasedAt: transaction.purchaseDate, expiresAt: transaction.expirationDate)
    }

    private func inspectVerifiedUpgrade(_ expected: NativeAccountScope, onStoreKitUpdate: Bool = false) {
        guard current(expected) else { return }
        guard upgradeProbe == nil else {
            if onStoreKitUpdate { pendingUpgradeProbeUpdate = true }
            return
        }
        // Existing bind, genuine foreground resume, or StoreKit group update only.
        // Never call AppStore.sync, ask to sign in, or poll membership from this probe.
        upgradeProbe = Task { [weak self] in
            guard let self else { return }
            defer {
                if self.current(expected) {
                    self.upgradeProbe = nil
                    let reevaluate = self.pendingUpgradeProbeUpdate
                    self.pendingUpgradeProbeUpdate = false
                    if reevaluate { self.inspectVerifiedUpgrade(expected) }
                }
            }
            guard let previous = await StoreKit.Transaction.latest(for: NativeCloudStoreKitProduct.basic.productId),
                  self.current(expected), case .verified(let old) = previous else { return }
            for await entry in StoreKit.Transaction.currentEntitlements {
                guard self.current(expected) else { return }
                guard case .verified(let target) = entry,
                      let proof = NativeCloudUpgradePresentation.Evidence.fromVerifiedReceipts(
                        old: Self.presentationReceipt(old), target: Self.presentationReceipt(target),
                        scope: expected, deployment: self.deployment, now: .now) else { continue }
                var next = self.upgrade
                next.observe(proof, expected: expected, now: .now)
                if next != self.upgrade { self.upgrade = next }
                break
            }
        }
    }

    private static func receiptEnvironment(_ transaction: StoreKit.Transaction) -> String {
        if #available(iOS 16.0, *) { return transaction.environment.rawValue.lowercased() }
        return transaction.environmentStringRepresentation.lowercased()
    }

    private static func candidate(_ entry: VerificationResult<StoreKit.Transaction>) -> VerificationResult<StoreKit.Transaction>? {
        switch entry {
        case .verified(let item), .unverified(let item, _):
            return NativeCloudStoreKitProduct.contains(item.productID) && receiptEnvironment(item) == "sandbox" ? entry : nil
        }
    }

    private func deliver(_ entry: VerificationResult<StoreKit.Transaction>,
                         offer: NativeCloudStoreKitOffer) async -> NativeStoreKitOutcome {
        guard current(offer.scope), let store, case .verified(let transaction) = entry else { return .retry }
        let environment = Self.receiptEnvironment(transaction)
        guard offer.accepts(id: transaction.productID, token: transaction.appAccountToken, environment: environment,
                            autoRenewable: transaction.productType == .autoRenewable,
                            purchased: transaction.ownershipType == .purchased,
                            quantity: transaction.purchasedQuantity) else { return .mismatch }
        guard inFlight.insert(transaction.id).inserted else { return .retry }
        defer { inFlight.remove(transaction.id) }
        var args = offer.scope.bridgeArguments
        args["productId"] = transaction.productID
        args["transactionId"] = String(transaction.id)
        args["storeKitEnvironment"] = environment
        do {
            let reply: NativeCloudStoreKitAcknowledgement = try await store.request(
                "settings.membership.storekit.cloud.verify", args, timeoutNanoseconds: 45_000_000_000)
            guard current(offer.scope), reply.outcome(for: String(transaction.id)) == .active else { return .retry }
            await transaction.finish()
            if current(offer.scope) {
                // A verified delivery ACK is not an effective-plan ACK. Keep
                // the current display on Plus delivery while refreshing once.
                store.updateMembershipPresentation(offer.scope,
                    discardCurrent: transaction.productID != NativeCloudStoreKitProduct.plus.productId
                        && !transaction.isUpgraded && upgrade.evidence == nil)
            }
            return .active
        } catch {
            // Leave unfinished: neither a local verified receipt nor transport failure grants access.
            guard current(offer.scope) else { return .retry }
            switch (error as? NativeFailure)?.code {
            case "transaction_account_mismatch":
                if transaction.productID == NativeCloudStoreKitProduct.plus.productId {
                    downgradeUpgradePresentation(transaction.id, purchasedAt: transaction.purchaseDate)
                }
                return .mismatch
            case "cloud_storekit_disabled":
                self.offer = nil
                products = []
                catalog.reset()
                loadedScope = offer.scope
                return .unavailable
            default: return .retry
            }
        }
    }
}


struct NativeCloudStoreKitSection: View {
    @Environment(\.locale) private var uiLocale
    @ObservedObject var purchase: NativeCloudPurchase
    let scope: NativeAccountScope
    let product: NativeCloudStoreKitProduct
    let activePlan: NativeCloudStoreKitProduct?
    let checkoutAuthorized: Bool
    let upgradePending: Bool
    var renewalStatus: NativeOfficialCloudStorage.SubscriptionRenewalStatus? = nil
    var isOverQuota: Bool = false
    var onRefresh: () -> Void = {}

    var body: some View {
        Section {
            if upgradePending {
                VStack(alignment: .leading, spacing: 4) {
                    Text(L("升级确认中")).accessibilityIdentifier("membership.cloud.upgradePending")
                    Text(L("确认前继续使用当前套餐，无需再次购买。"))
                }
                .font(.footnote).foregroundStyle(.secondary)
            } else {
                if needsSubscriptionManagement {
                    Text(renewalSummary)
                        .font(.footnote)
                        .foregroundStyle(isGracePeriod || isBillingRetry ? NativeTheme.warning : .secondary)
                        .accessibilityIdentifier("membership.cloud.renewalStatus")
                    Button(L("管理订阅")) {
                        Task { await purchase.openManageSubscriptions(for: scope, onDismiss: onRefresh) }
                    }
                    .disabled(purchase.busy)
                    .accessibilityIdentifier("membership.cloud.manage")
                }
                if isOverQuota {
                    Text(L("当前已用空间超出套餐配额，新上传已暂停；仍可下载已有书籍，或在废纸篓彻底删除大文件并同步以释放空间。"))
                        .font(.footnote)
                        .foregroundStyle(NativeTheme.warning)
                        .accessibilityIdentifier("membership.cloud.overQuota")
                }
                let foundProduct = purchase.offer?.scope == scope
                    ? purchase.products.first(where: { $0.id == product.productId })
                    : nil
                let catalogState = NativeCloudCatalogPresentation.resolve(
                    checkoutAuthorized: checkoutAuthorized,
                    hasMatchingProduct: foundProduct != nil,
                    isLoadingCatalog: purchase.isLoadingCatalog(for: scope),
                    hasLoadedCatalog: purchase.hasLoadedCatalog(for: scope),
                    canLoadCatalog: purchase.canLoadCatalog(for: scope)
                )
                switch catalogState {
                case .ready:
                    if let found = foundProduct {
                        if !needsSubscriptionManagement {
                            Button {
                                Task { await purchase.perform(productId: found.id, expected: scope) }
                            } label: {
                                HStack {
                                    Text(L("{0} · {1}/年", product.displayName(locale: uiLocale), found.displayPrice))
                                    Spacer(minLength: 8)
                                    if purchase.activeAction == .subscribe(found.id) {
                                        ProgressView().controlSize(.small)
                                    }
                                }
                            }
                            .disabled(purchase.busy || purchase.isLoadingCatalog(for: scope) || purchase.result == .pending)
                            .accessibilityIdentifier("membership.cloud.subscribe." + found.id)
                        }
                        Button {
                            Task { await purchase.perform(productId: nil, expected: scope) }
                        } label: {
                            HStack {
                                Text(L("恢复购买"))
                                Spacer(minLength: 8)
                                if purchase.activeAction == .restore {
                                    ProgressView().controlSize(.small)
                                }
                            }
                        }
                        .disabled(purchase.busy || purchase.isLoadingCatalog(for: scope))
                        .accessibilityIdentifier("membership.cloud.restore")
                    }
                case .loading:
                    if !needsSubscriptionManagement, !purchase.busy {
                        HStack(spacing: 10) {
                            ProgressView().controlSize(.small)
                            Text(L("正在读取官方云订阅…"))
                                .font(.footnote).foregroundStyle(.secondary)
                        }
                        .accessibilityIdentifier("membership.cloud.loading")
                    }
                case .unavailable:
                    if !needsSubscriptionManagement, !purchase.busy {
                        Text(L("官方云订阅尚未开放。")).font(.footnote).foregroundStyle(.secondary)
                            .accessibilityIdentifier("membership.cloud.unavailable")
                        if checkoutAuthorized {
                            Button(L("刷新权益")) { Task { await purchase.load(scope, force: true) } }
                                .disabled(purchase.busy || purchase.isLoadingCatalog(for: scope))
                        }
                    }
                }
            }
            if !upgradePending, let message {
                Text(message).font(.footnote).foregroundStyle(.secondary)
                    .accessibilityIdentifier("membership.cloud.purchaseStatus")
            }
        } header: {
            Text(L("官方云订阅"))
        }
        .task(id: checkoutAuthorized ? scope : nil) {
            if checkoutAuthorized { await purchase.load(scope) }
        }
    }

    private var isBillingRetry: Bool {
        renewalStatus == .billingRetry || purchase.isLocalBillingRetry(for: scope)
    }

    private var needsSubscriptionManagement: Bool {
        activePlan != nil || isBillingRetry
    }

    private var isGracePeriod: Bool {
        if case .gracePeriod = renewalStatus { return true }
        return false
    }

    private var renewalSummary: String {
        switch renewalStatus {
        case .autoRenewing:
            return L("自动续期中，可随时在 Apple 订阅设置中更改或取消。")
        case .cancelled(let end):
            return L("已取消自动续期，当前权益有效至 {0}。",
                     NativeOfficialCloudStorage.formatExpiry(end, locale: uiLocale))
        case .gracePeriod(let end):
            return L("账单宽限期内，请于 {0} 前更新付款方式，避免云同步中断。",
                     NativeOfficialCloudStorage.formatExpiry(end, locale: uiLocale))
        case .billingRetry:
            return L("自动续费扣款失败，Apple 正在重试扣款；请前往 Apple 订阅设置更新付款方式，无需重新购买。")
        case nil:
            return isBillingRetry
                ? L("自动续费扣款失败，Apple 正在重试扣款；请前往 Apple 订阅设置更新付款方式，无需重新购买。")
                : L("请在 Apple 账号的订阅设置中管理现有订阅。")
        }
    }

    private var message: String? {
        let hasRestore = purchase.restorePresentation(for: scope)
        let result = hasRestore ? purchase.restoreResult : purchase.result
        if NativeCloudUpgradePresentation.supersedesUnconfirmedMessage(activePlan: activePlan, receipt: result) {
            return nil
        }
        if hasRestore, result == .unavailable { return L("暂时无法确认购买。请稍后恢复购买，无需再次付款。") }
        switch result {
        case .active: return L("已核验订阅记录，云空间以当前权益为准。")
        case .pending: return L("等待 Apple 批准，无需重复购买。")
        case .retry: return L("暂时无法确认购买。请稍后恢复购买，无需再次付款。")
        case .mismatch: return L("请登录购买时使用的 Libzora 账号和区域。")
        case .noneFound: return L("未找到可恢复的购买，请检查 Apple 账户。")
        case .revoked, .cancelled, .unavailable, nil: return nil
        }
    }
}

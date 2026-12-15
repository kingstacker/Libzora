import StoreKit
import SwiftUI
import UIKit

/// Separate only the Cloud subscription flow; Pro continues to own its own receipt type and UI.
@MainActor
final class NativeCloudPurchase: ObservableObject {
    @Published private(set) var offer: NativeCloudStoreKitOffer?
    @Published private(set) var products: [Product] = []
    @Published private(set) var busy = false
    @Published private(set) var result: NativeStoreKitOutcome?
    private weak var store: NativeStore?
    private var scope: NativeAccountScope?
    private var listener: Task<Void, Never>?
    private var recovery: Task<Void, Never>?
    private var foreground: NSObjectProtocol?
    private var loadingID = UUID()
    private var inFlight: Set<UInt64> = []

    private var deployment: String? { Bundle.main.object(forInfoDictionaryKey: "LibzoraAccountDeployment") as? String }

    deinit {
        listener?.cancel()
        recovery?.cancel()
        if let foreground { NotificationCenter.default.removeObserver(foreground) }
    }

    func bind(_ store: NativeStore) {
        self.store = store
        let next = store.canRefreshAutomatically && store.account?.requiresDataRestart == false
            ? (store.account?.scope).flatMap { NativeCloudStoreKitOffer.accepts($0, deployment: deployment) ? $0 : nil }
            : nil
        guard next != scope else { return }
        scope = next
        listener?.cancel()
        recovery?.cancel()
        recovery = nil
        if let foreground { NotificationCenter.default.removeObserver(foreground) }
        foreground = nil
        loadingID = UUID()
        offer = nil
        products = []
        result = nil
        busy = false
        guard let next else { return }
        listener = Task { [weak self] in
            for await update in StoreKit.Transaction.updates {
                guard !Task.isCancelled else { break }
                await self?.process(update, scope: next)
            }
        }
        foreground = NotificationCenter.default.addObserver(forName: UIApplication.didBecomeActiveNotification,
                    object: nil, queue: .main) { [weak self] _ in
            Task { @MainActor in self?.retryUnfinished(next) }
        }
        retryUnfinished(next)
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
        return config.offer(for: expected, deployment: deployment)
    }

    // Reject a mislabeled archive before opening the payment sheet, not just after delivery.
    // Do not call AppTransaction.refresh() or prompt for Apple credentials here.
    private static func verifySandboxInstall() async -> Bool {
        guard #available(iOS 16.0, *), let result = try? await AppTransaction.shared,
              case .verified(let app) = result else { return false }
        return NativeCloudStoreKitOffer.isSandboxApp(environment: app.environment.rawValue.lowercased(),
                                                     bundle: app.bundleID, verified: true)
    }

    func load(_ expected: NativeAccountScope) async {
        guard current(expected), !busy else { return }
        let id = UUID()
        loadingID = id
        offer = nil
        products = []
        if result != .pending { result = nil }
        do {
            guard let candidate = try await configuration(expected), loadingID == id, current(expected) else { return }
            let sandbox = await Self.verifySandboxInstall()
            guard loadingID == id, current(expected) else { return }
            guard sandbox else { result = .unavailable; return }
            let found = try await Product.products(for: NativeCloudStoreKitProduct.all.map(\.productId))
            guard loadingID == id, current(expected), !busy else { return }
            let catalog = found.map { product in
                let subscription = product.subscription
                return NativeCloudStoreKitCatalogProduct(id: product.id, group: subscription?.subscriptionGroupID ?? "",
                   autoRenewableAnnual: product.type == .autoRenewable && subscription?.subscriptionPeriod.unit == .year
                        && subscription?.subscriptionPeriod.value == 1)
            }
            guard NativeCloudStoreKitCatalogProduct.validPair(catalog) else { result = .unavailable; return }
            offer = candidate
            products = NativeCloudStoreKitProduct.all.compactMap { p in found.first { $0.id == p.productId } }
        } catch {
            if current(expected), loadingID == id { result = .unavailable }
        }
    }

    func perform(productId: String?, expected: NativeAccountScope) async {
        guard !busy, let offer, expected == offer.scope, current(expected) else { return }
        // A restore can ask Apple to authenticate; only the explicit Restore button calls it.
        if productId != nil, result == .pending { return }
        busy = true
        loadingID = UUID()
        result = nil
        defer { if scope == expected { busy = false } }
        do {
            guard try await configuration(expected) == offer else {
                if current(expected) { self.offer = nil; products = []; result = .unavailable }
                return
            }
            let sandbox = await Self.verifySandboxInstall()
            guard current(expected) else { return }
            guard sandbox else { self.offer = nil; products = []; result = .unavailable; return }
            if productId == nil { try await AppStore.sync() }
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
                result = outcomes.contains(.unavailable) ? .unavailable : outcomes.contains(.retry) ? .retry
                    : outcomes.contains(.active) ? .active : outcomes.contains(.mismatch) ? .mismatch : .noneFound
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
            if current(expected) { result = .cancelled }
        } catch {
            if current(expected) { result = .retry }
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
        guard !busy, current(expected), case .verified(let transaction) = entry,
              transaction.appAccountToken == UUID(uuidString: expected.accountId),
              Self.candidate(entry) != nil, let config = try? await configuration(expected),
              !busy, current(expected) else { return }
        let outcome = await deliver(entry, offer: config)
        if !busy, current(expected), outcome == .active { result = outcome }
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
                            purchased: transaction.ownershipType == .purchased) else { return .mismatch }
        guard inFlight.insert(transaction.id).inserted else { return .retry }
        defer { inFlight.remove(transaction.id) }
        var args = offer.scope.bridgeArguments
        args["productId"] = transaction.productID
        args["transactionId"] = String(transaction.id)
        args["storeKitEnvironment"] = environment
        do {
            let reply: NativeCloudStoreKitAcknowledgement = try await store.request(
                "settings.membership.storekit.cloud.verify", args, timeoutNanoseconds: 45_000_000_000)
            guard current(offer.scope), reply.outcome == .active else { return .retry }
            await transaction.finish()
            if current(offer.scope) { store.accountDevicesRevision += 1 }
            return .active
        } catch {
            // Leave unfinished: neither a local verified receipt nor transport failure grants access.
            guard current(offer.scope) else { return .retry }
            switch (error as? NativeFailure)?.code {
            case "transaction_account_mismatch": return .mismatch
            case "cloud_storekit_disabled":
                self.offer = nil
                products = []
                return .unavailable
            default: return .retry
            }
        }
    }
}

struct NativeCloudStoreKitSection: View {
    @ObservedObject var purchase: NativeCloudPurchase
    let scope: NativeAccountScope
    let activePlan: String?

    var body: some View {
        Section {
            if purchase.offer?.scope == scope, !purchase.products.isEmpty {
                if activePlan == "cloud" || activePlan == "cloud_plus" {
                    Text(L("请在 Apple 账号的订阅设置中管理现有订阅。"))
                        .font(.footnote).foregroundStyle(.secondary)
                } else {
                    ForEach(purchase.products, id: \.id) { product in
                        Button(L("{0} · {1}/年", product.id == NativeCloudStoreKitProduct.basic.productId
                                 ? "Cloud 5 GB" : "Cloud Plus 20 GB", product.displayPrice)) {
                            Task { await purchase.perform(productId: product.id, expected: scope) }
                        }
                        .disabled(purchase.busy || purchase.result == .pending)
                        .accessibilityIdentifier("membership.cloud.subscribe." + product.id)
                    }
                }
                Button(L("恢复购买")) { Task { await purchase.perform(productId: nil, expected: scope) } }
                    .disabled(purchase.busy)
                    .accessibilityIdentifier("membership.cloud.restore")
            } else {
                Text(L("官方云订阅尚未开放。")).font(.footnote).foregroundStyle(.secondary)
                    .accessibilityIdentifier("membership.cloud.unavailable")
                Button(L("刷新权益")) { Task { await purchase.load(scope) } }.disabled(purchase.busy)
            }
            if purchase.busy { ProgressView() }
            if let message {
                Text(message).font(.footnote).foregroundStyle(.secondary)
                    .accessibilityIdentifier("membership.cloud.purchaseStatus")
            }
        } header: {
            Text(L("官方云订阅"))
        } footer: {
            if purchase.offer?.scope == scope {
                Text(L("当前使用 Apple 沙盒测试，不实际收费。订阅绑定当前 Libzora 账号，云空间以后台核验结果为准。"))
            }
        }
        .task(id: scope) { await purchase.load(scope) }
    }

    private var message: String? {
        switch purchase.result {
        case .active: return L("已核验订阅记录，云空间以当前权益为准。")
        case .pending: return L("等待 Apple 批准，无需重复购买。")
        case .retry: return L("暂时无法确认购买。请稍后恢复购买，无需再次付款。")
        case .mismatch: return L("请登录购买时使用的 Libzora 账号和区域。")
        case .noneFound: return L("未找到可恢复的购买，请检查 Apple 账户。")
        case .revoked, .cancelled, .unavailable, nil: return nil
        }
    }
}

import StoreKit
import SwiftUI
import UIKit

/// The account service, not the StoreKit receipt or view state, owns sync rights.
@MainActor
final class NativeSyncPurchase: ObservableObject {
    enum ActiveAction: Equatable {
        case buy
        case restore
    }

    @Published private(set) var offer: NativeStoreKitOffer?
    @Published private(set) var product: Product?
    @Published private(set) var busy = false
    @Published private(set) var activeAction: ActiveAction?
    @Published private(set) var result: NativeStoreKitOutcome?
    private weak var store: NativeStore?
    private var scope: NativeAccountScope?
    private var listener: Task<Void, Never>?
    private var retry: Task<Void, Never>?
    private var retryLease = NativeStoreKitDeliveryLease()
    private var loadingID = UUID()
    private var loading: Task<Void, Never>?
    private var catalog = NativeMembershipCatalogFreshness<NativeAccountScope>()

    deinit {
        listener?.cancel()
        retry?.cancel()
        loading?.cancel()
    }

    func bind(_ store: NativeStore) {
        self.store = store
        let next = store.canRefreshAutomatically && store.syncPurchaseEnabled
            && store.account?.requiresDataRestart == false
            && store.account?.sessionGeneration != nil ? store.account?.scope : nil
        guard next != scope else { return }
        scope = next
        listener?.cancel()
        retry?.cancel()
        retry = nil
        retryLease.reset()
        loadingID = UUID()
        loading?.cancel()
        loading = nil
        catalog.reset()
        offer = nil
        product = nil
        result = nil
        busy = false
        activeAction = nil
        guard let next else { return }
        listener = Task { [weak self] in
            for await update in StoreKit.Transaction.updates {
                guard !Task.isCancelled else { break }
                await self?.processUpdate(update, scope: next)
            }
        }
        retryDelivery(next)
    }

    func resumeDelivery() {
        if let scope { retryDelivery(scope) }
    }

    private func retryDelivery(_ expected: NativeAccountScope) {
        guard scope == expected, !busy, let id = retryLease.begin(expected) else { return }
        retry = Task { [weak self] in
            defer {
                if self?.retryLease.complete(id, scope: expected) == true { self?.retry = nil }
            }
            for await update in StoreKit.Transaction.unfinished {
                guard !Task.isCancelled else { break }
                await self?.processUpdate(update, scope: expected)
            }
        }
    }

    private func current(_ expected: NativeAccountScope) -> Bool {
        !Task.isCancelled && scope == expected && store?.account?.scope == expected
            && store?.syncPurchaseEnabled == true && store?.account?.requiresDataRestart == false
    }

    private func configuration(_ expected: NativeAccountScope) async throws -> NativeStoreKitOffer? {
        guard current(expected), let store else { throw CancellationError() }
        let config: NativeStoreKitConfiguration = try await store.request(
            "settings.membership.storekit.configuration", expected.bridgeArguments, timeoutNanoseconds: 15_000_000_000)
        guard current(expected) else { throw CancellationError() }
        return config.offer(for: expected)
    }

    func load(expected: NativeAccountScope? = nil, force: Bool = false) async {
        guard let scope, expected == nil || expected == scope, current(scope), !busy else { return }
        // Owned here rather than by a List row. A detail disappear or lazy
        // cell reuse no longer cancels/restarts the same provider request.
        if let existing = loading { await existing.value; return }
        guard catalog.shouldLoad(scope, at: .now, force: force) else { return }
        let id = UUID()
        loadingID = id
        let read = Task<Void, Never> { [weak self] in
            await self?.readCatalog(scope, id: id)
        }
        loading = read
        await read.value
        if loadingID == id { loading = nil }
    }

    private func readCatalog(_ expected: NativeAccountScope, id: UUID) async {
        defer { if id == loadingID, current(expected) { catalog.record(expected, at: .now) } }
        do {
            let candidate = try await configuration(expected)
            guard id == loadingID, current(expected), !busy else { return }
            guard let candidate else {
                offer = nil; product = nil
                if result != .pending { result = nil }
                return
            }
            let matches = try await Product.products(for: [candidate.product])
            guard id == loadingID, current(expected), !busy else { return }
            offer = candidate
            product = matches.first { $0.id == candidate.product && $0.type == .nonConsumable }
            if result == nil || result == .unavailable { result = product == nil ? .unavailable : nil }
        } catch {
            if id == loadingID, current(expected), result == nil { result = .unavailable }
        }
    }

    func perform(restore: Bool, expected: NativeAccountScope) async {
        guard !busy, let offer, expected == offer.scope, current(expected), let store else { return }
        busy = true
        activeAction = restore ? .restore : .buy
        loadingID = UUID()
        loading?.cancel()
        loading = nil
        result = nil
        defer {
            if scope == offer.scope {
                busy = false
                activeAction = nil
            }
        }
        do {
            guard try await configuration(offer.scope) == offer else {
                if current(offer.scope) { self.offer = nil; product = nil; catalog.reset(); result = .unavailable }
                return
            }
            if restore {
                // This can present Apple authentication. Only the Restore Purchases button calls it.
                try await AppStore.sync()
            } else {
                let status: DeviceFeatureStatus = try await store.request("settings.membership.get", offer.scope.bridgeArguments, timeoutNanoseconds: 15_000_000_000)
                guard current(offer.scope), status.membership.region == offer.scope.region,
                      UUID(uuidString: status.membership.accountId) == offer.token, status.isCurrentDeviceActive else { return }
                if status.membership.tier == "lifetime" {
                    store.updateMembershipPresentation(offer.scope)
                    result = .active
                    return
                }
            }
            guard current(offer.scope) else { return }
            // Avoid a new payment prompt for a previous purchase or a different Libzora account.
            for await entry in StoreKit.Transaction.currentEntitlements {
                guard current(offer.scope) else { return }
                switch entry {
                case .verified(let value), .unverified(let value, _):
                    guard value.productID == offer.product, offer.acceptsEnvironment(Self.receiptEnvironment(value)) else { continue }
                }
                let outcome = await deliver(entry, offer: offer)
                if current(offer.scope) { result = outcome }
                return
            }
            guard current(offer.scope) else { return }
            if restore {
                // Refunded non-consumables are no longer in currentEntitlements.
                if let latest = await StoreKit.Transaction.latest(for: offer.product),
                   case .verified(let value) = latest, value.revocationDate != nil,
                   value.appAccountToken == offer.token, offer.acceptsEnvironment(Self.receiptEnvironment(value)) {
                    let outcome = await deliver(latest, offer: offer)
                    if current(offer.scope) { result = outcome }
                    return
                }
                guard current(offer.scope) else { return }
                result = .noneFound
                return
            }
            guard let product, product.id == offer.product, product.type == .nonConsumable else {
                result = .unavailable
                return
            }
            let purchase = try await product.purchase(options: [.appAccountToken(offer.token)])
            guard current(offer.scope) else { return }
            let outcome: NativeStoreKitOutcome
            switch purchase {
            case .success(let entry): outcome = await deliver(entry, offer: offer)
            case .pending: outcome = .pending
            case .userCancelled: outcome = .cancelled
            @unknown default: outcome = .retry
            }
            if current(offer.scope) { result = outcome }
        } catch StoreKitError.userCancelled {
            if current(offer.scope) { result = .cancelled }
        } catch {
            if current(offer.scope) { result = .retry }
        }
    }

    private func processUpdate(_ entry: VerificationResult<StoreKit.Transaction>, scope: NativeAccountScope) async {
        guard current(scope), case .verified(let transaction) = entry,
              transaction.appAccountToken == UUID(uuidString: scope.accountId),
              let offer = try? await configuration(scope), transaction.productID == offer.product,
              offer.acceptsEnvironment(Self.receiptEnvironment(transaction)) else { return }
        let outcome = await deliver(entry, offer: offer)
        if current(scope) { result = outcome }
    }

    private static func receiptEnvironment(_ transaction: StoreKit.Transaction) -> String {
        if #available(iOS 16.0, *) { return transaction.environment.rawValue.lowercased() }
        return transaction.environmentStringRepresentation.lowercased()
    }

    private func deliver(_ entry: VerificationResult<StoreKit.Transaction>,
                         offer: NativeStoreKitOffer) async -> NativeStoreKitOutcome {
        guard current(offer.scope), let store, case .verified(let transaction) = entry else { return .retry }
        let environment = Self.receiptEnvironment(transaction)
        guard offer.acceptsEnvironment(environment),
              offer.accepts(productId: transaction.productID, token: transaction.appAccountToken,
                            nonConsumable: transaction.productType == .nonConsumable,
                            purchased: transaction.ownershipType == .purchased) else { return .mismatch }
        var args = offer.scope.bridgeArguments
        args["productId"] = offer.product
        args["transactionId"] = String(transaction.id)
        args["storeKitEnvironment"] = environment
        do {
            let member: AccountMembership = try await store.request(
                "settings.membership.storekit.verify", args, timeoutNanoseconds: 45_000_000_000)
            guard current(offer.scope) else { return .retry }
            let outcome = offer.acknowledgement(account: member.accountId, region: member.region, tier: member.tier,
                                                appleLifetime: member.appleStoreKitLifetime == true,
                                                revoked: transaction.revocationDate != nil,
                                                verifiedRevoked: member.storeKitTransactionId == String(transaction.id)
                                                    ? member.storeKitTransactionRevoked : nil)
            // AccountService has already notified the local entitlement
            // monitor with the server proof; do not reload the device list.
            guard outcome != .retry else { return .retry }
            if outcome == .active || outcome == .revoked {
                store.updateMembershipPresentation(offer.scope)
            }
            await transaction.finish()
            return outcome
        } catch {
            // No grant, finish or local receipt cache. StoreKit will redeliver unfinished transactions.
            return .retry
        }
    }
}


struct NativeStoreKitSection: View {
    @ObservedObject var purchase: NativeSyncPurchase
    let scope: NativeAccountScope
    let member: AccountMembership?
    let username: String
    let region: String
    let refresh: () -> Void

    var body: some View {
        Section {
            if purchase.offer?.scope == scope {
                if member?.tier != "lifetime", let product = purchase.product {
                    Button {
                        Task { await purchase.perform(restore: false, expected: scope) }
                    } label: {
                        HStack {
                            Text(L("购买并永久解锁 · {0}", product.displayPrice))
                            Spacer(minLength: 8)
                            if purchase.activeAction == .buy {
                                ProgressView().controlSize(.small)
                            }
                        }
                    }
                    .disabled(member == nil || purchase.busy || purchase.result == .pending)
                    .accessibilityIdentifier("membership.buy.sync")
                }
                Button {
                    Task { await purchase.perform(restore: true, expected: scope) }
                } label: {
                    HStack {
                        Text(L("恢复购买"))
                        Spacer(minLength: 8)
                        if purchase.activeAction == .restore {
                            ProgressView().controlSize(.small)
                        }
                    }
                }
                .disabled(purchase.busy)
                .accessibilityIdentifier("membership.restore")
            }
            if let message {
                Text(message).font(.footnote).foregroundStyle(.secondary)
                    .accessibilityIdentifier("membership.purchase.status")
            }
            Button(L("刷新权益")) {
                refresh()
                Task { await purchase.load(expected: scope, force: true) }
            }
            .disabled(purchase.busy)
            .accessibilityIdentifier("membership.rights.refresh")
        } footer: {
            if purchase.offer?.scope == scope {
                Text(L("一次购买，永久解锁会员权益。同步需自备存储，不含存储空间。")
                     + "\n" + L("购买绑定当前 Libzora 账号（{0} · {1}）。换机请登录原账号，并使用购买时的 Apple 账户恢复。", region, username))
            }
        }
    }

    private var message: String? {
        switch purchase.result {
        case .pending: return L("等待 Apple 批准，无需重复购买。")
        case .retry: return L("暂时无法确认购买。请稍后恢复购买，无需再次付款。")
        case .mismatch: return L("请登录购买时使用的 Libzora 账号和区域。")
        case .noneFound: return L("未找到可恢复的购买，请检查 Apple 账户。")
        case .revoked: return L("购买已撤销，本地书库和备份不受影响。")
        case .unavailable: return L("购买暂不可用，请稍后重试。")
        case .active: return L("Libzora 多端同步已解锁")
        case .cancelled, nil: return nil
        }
    }
}

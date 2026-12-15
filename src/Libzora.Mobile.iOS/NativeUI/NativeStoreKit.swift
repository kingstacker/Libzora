import StoreKit
import SwiftUI
import UIKit

/// The account service, not the StoreKit receipt or view state, owns sync rights.
@MainActor
final class NativeSyncPurchase: ObservableObject {
    @Published private(set) var offer: NativeStoreKitOffer?
    @Published private(set) var product: Product?
    @Published private(set) var busy = false
    @Published private(set) var result: NativeStoreKitOutcome?
    private weak var store: NativeStore?
    private var scope: NativeAccountScope?
    private var listener: Task<Void, Never>?
    private var retry: Task<Void, Never>?
    private var foreground: NSObjectProtocol?
    private var loadingID = UUID()

    deinit {
        listener?.cancel()
        retry?.cancel()
        if let foreground { NotificationCenter.default.removeObserver(foreground) }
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
        if let foreground { NotificationCenter.default.removeObserver(foreground) }
        foreground = nil
        loadingID = UUID()
        offer = nil
        product = nil
        result = nil
        busy = false
        guard let next else { return }
        listener = Task { [weak self] in
            for await update in StoreKit.Transaction.updates {
                guard !Task.isCancelled else { break }
                await self?.processUpdate(update, scope: next)
            }
        }
        foreground = NotificationCenter.default.addObserver(forName: UIApplication.didBecomeActiveNotification,
                                                            object: nil, queue: .main) { [weak self] _ in
            Task { @MainActor in self?.retryDelivery(next) }
        }
        retryDelivery(next)
    }

    private func retryDelivery(_ expected: NativeAccountScope) {
        guard scope == expected, !busy, retry == nil else { return }
        retry = Task { [weak self] in
            defer { if self?.scope == expected { self?.retry = nil } }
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

    func load() async {
        guard let scope, current(scope), !busy else { return }
        let id = UUID()
        loadingID = id
        product = nil
        offer = nil
        if result != .pending { result = nil }
        do {
            let candidate = try await configuration(scope)
            guard id == loadingID, current(scope), let candidate else { return }
            offer = candidate
            let products = try await Product.products(for: [candidate.product])
            guard id == loadingID, current(scope) else { return }
            product = products.first { $0.id == candidate.product && $0.type == .nonConsumable }
            if product == nil { result = .unavailable }
        } catch {
            if id == loadingID && current(scope) { result = .unavailable }
        }
    }

    func perform(restore: Bool, expected: NativeAccountScope) async {
        guard !busy, let offer, expected == offer.scope, current(expected), let store else { return }
        busy = true
        result = nil
        defer { if scope == offer.scope { busy = false } }
        do {
            guard try await configuration(offer.scope) == offer else {
                if current(offer.scope) { self.offer = nil; product = nil; result = .unavailable }
                return
            }
            if restore {
                // This can present Apple authentication. Only the Restore Purchases button calls it.
                try await AppStore.sync()
            } else {
                let status: DeviceFeatureStatus = try await store.request("settings.membership.get", timeoutNanoseconds: 15_000_000_000)
                guard current(offer.scope), status.membership.region == offer.scope.region,
                      UUID(uuidString: status.membership.accountId) == offer.token, status.isCurrentDeviceActive else { return }
                if status.membership.tier == "lifetime" {
                    result = .active
                    store.accountDevicesRevision += 1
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
                store.accountDevicesRevision += 1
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
                                                revoked: transaction.revocationDate != nil)
            // Also inform the device access layer on refunds, even with no account view on screen.
            let _: DeviceFeatureStatus? = try? await store.request("settings.membership.get", timeoutNanoseconds: 15_000_000_000)
            guard current(offer.scope) else { return .retry }
            store.accountDevicesRevision += 1
            guard outcome != .retry else { return .retry }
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
                    Button(L("购买并永久解锁 · {0}", product.displayPrice)) {
                        Task { await purchase.perform(restore: false, expected: scope) }
                    }
                    .disabled(member == nil || purchase.busy || purchase.result == .pending)
                    .accessibilityIdentifier("membership.buy.sync")
                }
                Button(L("恢复购买")) { Task { await purchase.perform(restore: true, expected: scope) } }
                    .disabled(purchase.busy)
                    .accessibilityIdentifier("membership.restore")
                if purchase.busy { ProgressView() }
            }
            if let message {
                Text(message).font(.footnote).foregroundStyle(.secondary)
                    .accessibilityIdentifier("membership.purchase.status")
            }
            Button(L("刷新权益")) {
                refresh()
                Task { await purchase.load() }
            }
            .disabled(purchase.busy)
            .accessibilityIdentifier("membership.rights.refresh")
        } footer: {
            if purchase.offer?.scope == scope {
                Text(L("一次购买，永久解锁会员权益。同步需自备存储，不含存储空间。")
                     + "\n" + L("购买绑定当前 Libzora 账号（{0} · {1}）。换机请登录原账号，并使用购买时的 Apple 账户恢复。", region, username))
            }
        }
        .task(id: scope) { await purchase.load() }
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

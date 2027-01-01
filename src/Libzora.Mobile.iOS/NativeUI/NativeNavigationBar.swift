import ObjectiveC
import SwiftUI
import UIKit

/// Trailing button description for an in-page navigation bar.
struct NativePageBarAction {
    enum Label: Equatable {
        case title(String)
        case symbol(String)
    }

    let label: Label
    let accessibilityLabel: String?
    let accessibilityIdentifier: String?
    let isDestructive: Bool
    let isDisabled: Bool
    let action: () -> Void

    static func title(_ title: String,
                      destructive: Bool = false,
                      disabled: Bool = false,
                      accessibilityLabel: String? = nil,
                      identifier: String? = nil,
                      action: @escaping () -> Void) -> NativePageBarAction {
        NativePageBarAction(
            label: .title(title),
            accessibilityLabel: accessibilityLabel,
            accessibilityIdentifier: identifier,
            isDestructive: destructive,
            isDisabled: disabled,
            action: action
        )
    }

    static func symbol(_ systemName: String,
                       disabled: Bool = false,
                       accessibilityLabel: String,
                       identifier: String? = nil,
                       action: @escaping () -> Void) -> NativePageBarAction {
        NativePageBarAction(
            label: .symbol(systemName),
            accessibilityLabel: accessibilityLabel,
            accessibilityIdentifier: identifier,
            isDestructive: false,
            isDisabled: disabled,
            action: action
        )
    }
}

/// Hosts a real `UINavigationBar` inside each pushed page's own view hierarchy
/// while keeping the enclosing `UINavigationController`'s shared bar hidden.
/// Because the bar moves as a child of the page itself, interactive swipe-back
/// keeps the back button, title, and trailing actions rigidly aligned with the
/// sliding page on both Level 1 -> Root and Level N -> Level N-1 transitions.
struct NativePageBarModifier: ViewModifier {
    let title: String
    var backIdentifier: String? = nil
    var onBack: (() -> Void)? = nil
    var trailing: NativePageBarAction? = nil

    @Environment(\.dismiss) private var dismiss
    @Environment(\.nativeUiFont) private var uiFont
    @Environment(\.locale) private var uiLocale

    func body(content: Content) -> some View {
        let _ = uiFont
        let _ = uiLocale
        let backAction = onBack ?? { dismiss() }
        return content
            .navigationBarHidden(true)
            .navigationBarBackButtonHidden(true)
            .modifier(NativeHideTabBar())
            .background(NativeInteractivePopEnabler().frame(width: 0, height: 0))
            .safeAreaInset(edge: .top, spacing: 0) {
                NativeInPageUINavigationBar(
                    title: title,
                    backLabel: L("返回"),
                    backIdentifier: backIdentifier,
                    useSystemFont: NativeTheme.useSystemFont,
                    onBack: backAction,
                    trailing: trailing
                )
                .frame(height: 44)
            }
    }
}

private struct NativeInPageUINavigationBar: UIViewRepresentable {
    let title: String
    let backLabel: String
    let backIdentifier: String?
    let useSystemFont: Bool
    let onBack: () -> Void
    let trailing: NativePageBarAction?

    func makeCoordinator() -> Coordinator {
        Coordinator(onBack: onBack, onTrailing: trailing?.action)
    }

    func makeUIView(context: Context) -> UINavigationBar {
        let bar = UINavigationBar()
        applyAppearance(to: bar, context: context)
        let item = UINavigationItem(title: title)
        let backItem = UIBarButtonItem(
            image: UIImage(systemName: "chevron.left"),
            style: .plain,
            target: context.coordinator,
            action: #selector(Coordinator.backTapped)
        )
        backItem.accessibilityLabel = backLabel
        backItem.accessibilityIdentifier = backIdentifier
        item.leftBarButtonItem = backItem
        context.coordinator.backItem = backItem
        bar.setItems([item], animated: false)
        syncTrailingItem(on: item, context: context)
        return bar
    }

    func updateUIView(_ bar: UINavigationBar, context: Context) {
        context.coordinator.onBack = onBack
        context.coordinator.onTrailing = trailing?.action
        if context.coordinator.appliedSystemFont != useSystemFont {
            applyAppearance(to: bar, context: context)
        }
        guard let item = bar.topItem else { return }
        if item.title != title {
            item.title = title
        }
        if let backItem = context.coordinator.backItem {
            if backItem.accessibilityLabel != backLabel {
                backItem.accessibilityLabel = backLabel
            }
            if backItem.accessibilityIdentifier != backIdentifier {
                backItem.accessibilityIdentifier = backIdentifier
            }
        }
        syncTrailingItem(on: item, context: context)
    }

    private func applyAppearance(to bar: UINavigationBar, context: Context) {
        let appearance = NativeTheme.makeNavigationBarAppearance()
        bar.standardAppearance = appearance
        bar.scrollEdgeAppearance = appearance
        bar.compactAppearance = appearance
        bar.tintColor = .label
        context.coordinator.appliedSystemFont = useSystemFont
        if let rightItem = context.coordinator.rightItem, let trailing {
            applyTrailingStyle(to: rightItem, destructive: trailing.isDestructive)
        }
    }

    private func syncTrailingItem(on item: UINavigationItem, context: Context) {
        guard let trailing else {
            if item.rightBarButtonItem != nil {
                item.rightBarButtonItem = nil
                context.coordinator.rightItem = nil
                context.coordinator.trailingKind = nil
            }
            return
        }

        let targetKind: Coordinator.TrailingKind
        switch trailing.label {
        case .title: targetKind = .title
        case .symbol: targetKind = .symbol
        }

        let button: UIBarButtonItem
        if let existing = context.coordinator.rightItem, context.coordinator.trailingKind == targetKind {
            button = existing
            switch trailing.label {
            case .title(let text):
                if button.title != text { button.title = text }
            case .symbol(let name):
                if context.coordinator.lastSymbolName != name {
                    button.image = UIImage(systemName: name)
                    context.coordinator.lastSymbolName = name
                }
            }
        } else {
            switch trailing.label {
            case .title(let text):
                button = UIBarButtonItem(
                    title: text,
                    style: .plain,
                    target: context.coordinator,
                    action: #selector(Coordinator.trailingTapped)
                )
                context.coordinator.lastSymbolName = nil
            case .symbol(let name):
                button = UIBarButtonItem(
                    image: UIImage(systemName: name),
                    style: .plain,
                    target: context.coordinator,
                    action: #selector(Coordinator.trailingTapped)
                )
                context.coordinator.lastSymbolName = name
            }
            context.coordinator.rightItem = button
            context.coordinator.trailingKind = targetKind
            item.rightBarButtonItem = button
        }

        button.isEnabled = !trailing.isDisabled
        button.accessibilityLabel = trailing.accessibilityLabel
        button.accessibilityIdentifier = trailing.accessibilityIdentifier
        if targetKind == .title {
            applyTrailingStyle(to: button, destructive: trailing.isDestructive)
        } else {
            button.tintColor = trailing.isDestructive ? .systemRed : nil
        }
    }

    private func applyTrailingStyle(to item: UIBarButtonItem, destructive: Bool) {
        let font = NativeTheme.uiKitFont(15)
        if destructive {
            item.tintColor = .systemRed
            item.setTitleTextAttributes([.font: font, .foregroundColor: UIColor.systemRed], for: .normal)
            item.setTitleTextAttributes([.font: font, .foregroundColor: UIColor.systemRed.withAlphaComponent(0.45)], for: .highlighted)
            item.setTitleTextAttributes([.font: font, .foregroundColor: UIColor.tertiaryLabel], for: .disabled)
        } else {
            item.tintColor = nil
            item.setTitleTextAttributes([.font: font], for: .normal)
            item.setTitleTextAttributes([.font: font], for: .disabled)
        }
    }

    final class Coordinator: NSObject {
        enum TrailingKind { case title, symbol }

        var onBack: () -> Void
        var onTrailing: (() -> Void)?
        var backItem: UIBarButtonItem?
        var rightItem: UIBarButtonItem?
        var trailingKind: TrailingKind?
        var lastSymbolName: String?
        var appliedSystemFont: Bool?

        init(onBack: @escaping () -> Void, onTrailing: (() -> Void)?) {
            self.onBack = onBack
            self.onTrailing = onTrailing
        }

        @objc func backTapped() { onBack() }
        @objc func trailingTapped() { onTrailing?() }
    }
}

private var interactivePopDelegateKey: UInt8 = 0
private var hidesBottomTabBarKey: UInt8 = 0

@MainActor
enum NativeTabBarVisibility {
    static func markWantsHidden(_ controller: UIViewController) {
        objc_setAssociatedObject(controller, &hidesBottomTabBarKey, true, .OBJC_ASSOCIATION_RETAIN_NONATOMIC)
    }

    static func wantsHidden(_ controller: UIViewController?) -> Bool {
        guard let controller else { return false }
        return (objc_getAssociatedObject(controller, &hidesBottomTabBarKey) as? Bool) == true
    }

    static func stackController(for child: UIViewController, in navigation: UINavigationController) -> UIViewController? {
        var current: UIViewController? = child
        while let candidate = current {
            if candidate.parent === navigation { return candidate }
            current = candidate.parent
        }
        return nil
    }

    static func isSelectedTab(_ navigation: UINavigationController, in tabs: UITabBarController) -> Bool {
        guard let selected = tabs.selectedViewController else { return true }
        if selected === navigation { return true }
        var current: UIViewController? = navigation
        while let parent = current?.parent {
            if parent === selected { return true }
            if parent === tabs { return false }
            current = parent
        }
        return false
    }

    @available(iOS 18.0, *)
    static func apply(hidden: Bool, to tabs: UITabBarController, animated: Bool) {
        guard tabs.isTabBarHidden != hidden else { return }
        tabs.setTabBarHidden(hidden, animated: animated)
    }

    @available(iOS 18.0, *)
    static func reconcile(navigation: UINavigationController,
                          in tabs: UITabBarController? = nil,
                          targetController: UIViewController? = nil,
                          animated: Bool) {
        guard let tabs = tabs ?? navigation.tabBarController,
              isSelectedTab(navigation, in: tabs) else { return }
        let activeController = targetController ?? navigation.topViewController
        let shouldHide = NativeTabBarVisibilityPolicy.shouldHideTabBar(
            isRegularHorizontalSizeClass: tabs.traitCollection.horizontalSizeClass == .regular,
            topControllerRequestsHidden: wantsHidden(activeController)
        )
        apply(hidden: shouldHide, to: tabs, animated: animated)
    }

    @available(iOS 18.0, *)
    static func reconcileActiveWindow(animated: Bool = false) {
        let windows = UIApplication.shared.connectedScenes
            .compactMap { $0 as? UIWindowScene }
            .flatMap(\.windows)
        for window in windows {
            guard let root = window.rootViewController,
                  let tabs = findTabBarController(in: root),
                  let selected = tabs.selectedViewController else { continue }
            let topNav = findNavigationController(in: selected)
            let shouldHide = NativeTabBarVisibilityPolicy.shouldHideTabBar(
                isRegularHorizontalSizeClass: tabs.traitCollection.horizontalSizeClass == .regular,
                topControllerRequestsHidden: wantsHidden(topNav?.topViewController)
            )
            apply(hidden: shouldHide, to: tabs, animated: animated)
        }
    }

    private static func findTabBarController(in controller: UIViewController) -> UITabBarController? {
        if let tabs = controller as? UITabBarController { return tabs }
        for child in controller.children {
            if let found = findTabBarController(in: child) { return found }
        }
        return nil
    }

    private static func findNavigationController(in controller: UIViewController) -> UINavigationController? {
        if let nav = controller as? UINavigationController { return nav }
        for child in controller.children {
            if let found = findNavigationController(in: child) { return found }
        }
        return nil
    }
}

/// Drives `UITabBarController.setTabBarHidden` directly during navigation
/// lifecycle transitions on iOS 18+ so pushed subpages hide the compact bottom
/// dock immediately and popping back to a root tab starts revealing the dock
/// at the start of the pop transition instead of waiting for SwiftUI's
/// post-pop `.toolbar(.hidden, for: .tabBar)` teardown.
@available(iOS 18.0, *)
struct NativeTabBarHider: UIViewControllerRepresentable {
    let horizontalSizeClass: UserInterfaceSizeClass?

    func makeUIViewController(context: Context) -> HiderController { HiderController() }
    func updateUIViewController(_ controller: HiderController, context: Context) {
        controller.syncVisibility(animated: false)
    }

    final class HiderController: UIViewController {
        override func didMove(toParent parent: UIViewController?) {
            super.didMove(toParent: parent)
            if parent != nil {
                syncVisibility(animated: navigationController?.transitionCoordinator?.isAnimated ?? false)
            }
        }

        override func viewWillAppear(_ animated: Bool) {
            super.viewWillAppear(animated)
            syncVisibility(animated: animated)
        }

        override func viewDidAppear(_ animated: Bool) {
            super.viewDidAppear(animated)
            syncVisibility(animated: false)
        }

        override func viewWillDisappear(_ animated: Bool) {
            super.viewWillDisappear(animated)
            guard let nav = navigationController,
                  let tabs = nav.tabBarController ?? tabBarController,
                  let stackVC = NativeTabBarVisibility.stackController(for: self, in: nav) else { return }
            let coordinator = nav.transitionCoordinator
            let destinationVC = coordinator?.viewController(forKey: .to) ?? nav.topViewController
            guard let targetHidden = NativeTabBarVisibilityPolicy.targetHiddenOnDisappear(
                isSelectedTab: NativeTabBarVisibility.isSelectedTab(nav, in: tabs),
                isRegularHorizontalSizeClass: tabs.traitCollection.horizontalSizeClass == .regular,
                stackContainsLeavingController: nav.viewControllers.contains(where: { $0 === stackVC }),
                destinationRequestsHidden: NativeTabBarVisibility.wantsHidden(destinationVC)
            ) else { return }

            NativeTabBarVisibility.apply(hidden: targetHidden, to: tabs, animated: animated)

            if let coordinator {
                if coordinator.isInteractive {
                    coordinator.notifyWhenInteractionChanges { [weak nav, weak tabs] context in
                        guard let nav, let tabs, context.isCancelled else { return }
                        let restored = context.viewController(forKey: .from) ?? nav.topViewController
                        NativeTabBarVisibility.reconcile(
                            navigation: nav,
                            in: tabs,
                            targetController: restored,
                            animated: true
                        )
                    }
                }
                coordinator.animate(alongsideTransition: nil) { [weak nav, weak tabs] context in
                    guard let nav, let tabs else { return }
                    let finalController = context.isCancelled
                        ? (context.viewController(forKey: .from) ?? nav.topViewController)
                        : (context.viewController(forKey: .to) ?? nav.topViewController)
                    NativeTabBarVisibility.reconcile(
                        navigation: nav,
                        in: tabs,
                        targetController: finalController,
                        animated: false
                    )
                }
            }
        }

        override func traitCollectionDidChange(_ previousTraitCollection: UITraitCollection?) {
            super.traitCollectionDidChange(previousTraitCollection)
            if previousTraitCollection?.horizontalSizeClass != traitCollection.horizontalSizeClass {
                syncVisibility(animated: false)
            }
        }

        func syncVisibility(animated: Bool) {
            guard let nav = navigationController,
                  let stackVC = NativeTabBarVisibility.stackController(for: self, in: nav) else { return }
            NativeTabBarVisibility.markWantsHidden(stackVC)
            guard let tabs = nav.tabBarController ?? tabBarController,
                  NativeTabBarVisibility.isSelectedTab(nav, in: tabs),
                  nav.topViewController === stackVC else { return }
            let shouldHide = NativeTabBarVisibilityPolicy.shouldHideTabBar(
                isRegularHorizontalSizeClass: tabs.traitCollection.horizontalSizeClass == .regular,
                topControllerRequestsHidden: true
            )
            NativeTabBarVisibility.apply(hidden: shouldHide, to: tabs, animated: animated)
        }
    }
}

/// Persistent delegate attached per `UINavigationController` so popping a
/// deeper page never leaves `interactivePopGestureRecognizer.delegate` nil.
private final class NativeInteractivePopDelegate: NSObject, UIGestureRecognizerDelegate {
    weak var navigationController: UINavigationController?

    init(navigationController: UINavigationController) {
        self.navigationController = navigationController
    }

    func gestureRecognizer(_ gestureRecognizer: UIGestureRecognizer, shouldReceive touch: UITouch) -> Bool {
        guard !(gestureRecognizer is UIScreenEdgePanGestureRecognizer) else { return true }
        var view = touch.view
        while let current = view {
            if current is UISlider || current is UISwitch { return false }
            view = current.superview
        }
        return true
    }

    func gestureRecognizerShouldBegin(_ gestureRecognizer: UIGestureRecognizer) -> Bool {
        guard let navigation = navigationController,
              navigation.viewControllers.count > 1,
              navigation.transitionCoordinator == nil else { return false }
        if !(gestureRecognizer is UIScreenEdgePanGestureRecognizer),
           let pan = gestureRecognizer as? UIPanGestureRecognizer {
            let velocity = pan.velocity(in: navigation.view)
            guard velocity.x > 0, abs(velocity.x) > abs(velocity.y) else { return false }
        }
        return true
    }

    func gestureRecognizer(_ gestureRecognizer: UIGestureRecognizer,
                           shouldBeRequiredToFailBy otherGestureRecognizer: UIGestureRecognizer) -> Bool {
        gestureRecognizer is UIScreenEdgePanGestureRecognizer
    }
}

/// Re-enables the leading-edge swipe-back gesture when the enclosing
/// `UINavigationController` hides its shared navigation bar or back button.
struct NativeInteractivePopEnabler: UIViewControllerRepresentable {
    func makeUIViewController(context: Context) -> EnablerController { EnablerController() }
    func updateUIViewController(_ uiViewController: EnablerController, context: Context) {
        uiViewController.install()
    }

    final class EnablerController: UIViewController {
        override func didMove(toParent parent: UIViewController?) {
            super.didMove(toParent: parent)
            install()
        }

        override func viewWillAppear(_ animated: Bool) {
            super.viewWillAppear(animated)
            install()
        }

        override func viewDidAppear(_ animated: Bool) {
            super.viewDidAppear(animated)
            install()
        }

        func install() {
            guard let navigation = navigationController else { return }
            let delegate: NativeInteractivePopDelegate
            if let existing = objc_getAssociatedObject(navigation, &interactivePopDelegateKey) as? NativeInteractivePopDelegate {
                delegate = existing
            } else {
                delegate = NativeInteractivePopDelegate(navigationController: navigation)
                objc_setAssociatedObject(navigation, &interactivePopDelegateKey, delegate, .OBJC_ASSOCIATION_RETAIN_NONATOMIC)
            }
            if let edge = navigation.interactivePopGestureRecognizer {
                if edge.delegate !== delegate {
                    edge.delegate = delegate
                }
                edge.isEnabled = true
            }
            if #available(iOS 26.0, *), let content = navigation.interactiveContentPopGestureRecognizer {
                if content.delegate !== delegate {
                    content.delegate = delegate
                }
                content.isEnabled = true
            }
        }
    }
}

extension View {
    func nativePageBar(title: String,
                       backIdentifier: String? = nil,
                       onBack: (() -> Void)? = nil,
                       trailing: NativePageBarAction? = nil) -> some View {
        modifier(NativePageBarModifier(
            title: title,
            backIdentifier: backIdentifier,
            onBack: onBack,
            trailing: trailing
        ))
    }
}

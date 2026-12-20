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

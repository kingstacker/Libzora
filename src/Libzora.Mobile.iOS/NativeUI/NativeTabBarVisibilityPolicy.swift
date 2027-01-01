import Foundation

/// The raw values are also used by deep links and NativeStore.requestedTab.
enum NativeRootTab: Int, CaseIterable {
    case library = 0, materials = 1, statistics = 2, profile = 3

    func symbol(selection: Int) -> String {
        let base: String
        switch self {
        case .library: base = "book"
        case .materials:
            // note.text has no fill variant. Use a matching pair on both sides of the switch.
            if #available(iOS 26, *) { base = "text.rectangle" }
            else { base = "list.bullet.rectangle" }
        case .statistics: base = "chart.bar"
        case .profile: base = "person"
        }
        return rawValue == selection ? base + ".fill" : base
    }
}

/// Pure visibility rules for hiding the compact bottom tab bar on pushed
/// subpages without breaking iPadOS regular-width top tab bars or causing
/// flicker on nested pushes, modal presentations, or tab switches.
enum NativeTabBarVisibilityPolicy {
    static func shouldHideTabBar(isRegularHorizontalSizeClass: Bool,
                                 topControllerRequestsHidden: Bool) -> Bool {
        !isRegularHorizontalSizeClass && topControllerRequestsHidden
    }

    /// Computes the target hidden state when a tab-bar-hiding page begins to
    /// disappear. Returns `nil` when the page is still in the navigation stack
    /// (for example, covered by a deeper push, modal presentation, or tab
    /// switch) or belongs to an unselected tab so the caller makes no change.
    static func targetHiddenOnDisappear(isSelectedTab: Bool,
                                        isRegularHorizontalSizeClass: Bool,
                                        stackContainsLeavingController: Bool,
                                        destinationRequestsHidden: Bool) -> Bool? {
        guard isSelectedTab else { return nil }
        guard !stackContainsLeavingController else { return nil }
        return shouldHideTabBar(
            isRegularHorizontalSizeClass: isRegularHorizontalSizeClass,
            topControllerRequestsHidden: destinationRequestsHidden
        )
    }
}

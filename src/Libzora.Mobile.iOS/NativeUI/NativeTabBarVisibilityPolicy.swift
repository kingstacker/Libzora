import Foundation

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

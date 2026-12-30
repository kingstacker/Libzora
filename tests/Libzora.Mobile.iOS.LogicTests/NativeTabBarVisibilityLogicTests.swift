import Foundation

@main
struct NativeTabBarVisibilityLogicTests {
    private static var assertions = 0

    private static func expect(_ condition: @autoclosure () -> Bool, _ message: String) {
        assertions += 1
        guard condition() else {
            fputs("FAIL: \(message)\n", stderr)
            exit(1)
        }
    }

    static func main() {
        let tabs = NativeRootTab.allCases
        expect(tabs.map(\.rawValue) == [0, 1, 2, 3], "Keep the four existing navigation tags.")
        for selection in [0, 1, 2, 3, 0] {
            for tab in tabs {
                let outline = tab.symbol(selection: -1)
                let symbol = tab.symbol(selection: selection)
                expect(!outline.hasSuffix(".fill") && symbol == (tab.rawValue == selection ? outline + ".fill" : outline),
                       "Only the current tab should be filled, including on return to the shelf.")
            }
        }
        expect(NativeRootTab.materials.symbol(selection: 1) != "note.text.fill", "There is no filled note.text symbol.")

        // Compact width hides the bottom dock only when the top page requests it.
        expect(
            NativeTabBarVisibilityPolicy.shouldHideTabBar(
                isRegularHorizontalSizeClass: false,
                topControllerRequestsHidden: true
            ) == true,
            "Compact pushed subpages should hide the bottom tab bar."
        )
        expect(
            NativeTabBarVisibilityPolicy.shouldHideTabBar(
                isRegularHorizontalSizeClass: false,
                topControllerRequestsHidden: false
            ) == false,
            "Compact root tabs should show the bottom tab bar."
        )

        // Regular width (iPadOS top tab bar) must never hide the bar.
        expect(
            NativeTabBarVisibilityPolicy.shouldHideTabBar(
                isRegularHorizontalSizeClass: true,
                topControllerRequestsHidden: true
            ) == false,
            "Regular-width layouts must keep the iPad top tab bar visible."
        )
        expect(
            NativeTabBarVisibilityPolicy.shouldHideTabBar(
                isRegularHorizontalSizeClass: true,
                topControllerRequestsHidden: false
            ) == false,
            "Regular-width root tabs keep the tab bar visible."
        )

        // Popping Level 1 -> Root on the selected compact tab immediately reveals the dock.
        expect(
            NativeTabBarVisibilityPolicy.targetHiddenOnDisappear(
                isSelectedTab: true,
                isRegularHorizontalSizeClass: false,
                stackContainsLeavingController: false,
                destinationRequestsHidden: false
            ) == false,
            "Popping back to a root tab should reveal the bottom dock immediately."
        )

        // Popping Level 2 -> Level 1 keeps the dock hidden with no flash.
        expect(
            NativeTabBarVisibilityPolicy.targetHiddenOnDisappear(
                isSelectedTab: true,
                isRegularHorizontalSizeClass: false,
                stackContainsLeavingController: false,
                destinationRequestsHidden: true
            ) == true,
            "Popping from a nested subpage to another hiding subpage must keep the dock hidden."
        )

        // Pushing Level 1 -> Level 2, presenting a modal, or switching tabs leaves stack intact -> nil (no change).
        expect(
            NativeTabBarVisibilityPolicy.targetHiddenOnDisappear(
                isSelectedTab: true,
                isRegularHorizontalSizeClass: false,
                stackContainsLeavingController: true,
                destinationRequestsHidden: false
            ) == nil,
            "Covering a hiding page (deeper push or modal) must not flash the dock visible."
        )
        expect(
            NativeTabBarVisibilityPolicy.targetHiddenOnDisappear(
                isSelectedTab: true,
                isRegularHorizontalSizeClass: false,
                stackContainsLeavingController: true,
                destinationRequestsHidden: true
            ) == nil,
            "Pushing onto another hiding page must return nil so no redundant toggle fires."
        )

        // Disappearance from an unselected tab must never touch the active tab's bar.
        expect(
            NativeTabBarVisibilityPolicy.targetHiddenOnDisappear(
                isSelectedTab: false,
                isRegularHorizontalSizeClass: false,
                stackContainsLeavingController: false,
                destinationRequestsHidden: false
            ) == nil,
            "Background tabs must not mutate the selected tab's bar visibility."
        )

        // Regular-width pop still resolves to visible (never hidden).
        expect(
            NativeTabBarVisibilityPolicy.targetHiddenOnDisappear(
                isSelectedTab: true,
                isRegularHorizontalSizeClass: true,
                stackContainsLeavingController: false,
                destinationRequestsHidden: true
            ) == false,
            "Regular-width layouts must resolve to visible even between nested pages."
        )

        print("Native tab bar visibility policy: \(assertions) assertions passed")
    }
}

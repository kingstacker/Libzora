import CoreGraphics
import Foundation

@main
struct NativePageTabLayoutTests {
    static func main() throws {
        var assertions = 0
        func check(_ condition: Bool, _ message: String) {
            assertions += 1
            if !condition { fatalError(message) }
        }
        func layout(_ count: Int, mode: Int = 0, collapsed: Bool = false, margin: CGFloat = 24,
                    width: CGFloat = 390, height: CGFloat = 800) -> NativePageTabLayout? {
            NativePageTabLayout(count: count, in: CGSize(width: width, height: height),
                                mode: mode, collapsed: collapsed, margin: margin, top: 44, bottom: 76)
        }
        func countdown(mode: Int = 0, chrome: Bool = false, touching: Bool = false, scrolling: Bool = false,
                       assisted: Bool = false, revision: Int = 0, margin: CGFloat = 24) -> NativePageTabAutoCollapse? {
            NativePageTabAutoCollapse(mode: mode, chrome: chrome, touching: touching, scrolling: scrolling,
                                      assisted: assisted, revision: revision, margin: margin)
        }
        check(countdown(margin: 30)?.delayNanoseconds == 4_000_000_000
              && countdown()?.delayNanoseconds == 1_500_000_000,
              "Retract sooner only if a title cannot fit inside the margin")
        for margin: CGFloat in [16, 20, 24, 36] {
            for mode in [0, 2] {
                let strip = layout(2, mode: mode, collapsed: true, margin: margin)!
                check(strip.paperWidth > 0 && strip.tipWidth(current: true) > 0
                      && strip.paperWidth + strip.tipWidth(current: true) <= margin - 4
                      && strip.frame == layout(2, margin: margin)?.frame,
                      "The strip and marker fit without moving the touch target")
            }
        }
        check(countdown(chrome: true) == nil && countdown(assisted: true) == nil,
              "Chrome and assistive controls pause the timer, not the current folded state")
        for mode in [0, 1, 2] {
            let folded = layout(4, mode: mode, collapsed: true)!
            check(folded.tapExpands == (mode == 0), "Only a retracted smart rail consumes the first tap")
            check(!layout(4, mode: mode, collapsed: false)!.tapExpands, "A visible title or fixed strip jumps directly")
        }
        let withToolbar = NativePageTabLayout(count: 4, in: CGSize(width: 390, height: 844), mode: 0,
                                             collapsed: true, margin: 24, top: 119, bottom: 174)!
        check(!withToolbar.showsTitle && withToolbar.tapExpands,
              "Showing reader chrome cannot turn a collapsed strip into a jump target")
        check(countdown(touching: true) == nil && countdown(scrolling: true) == nil,
              "A touch or continued scrolling suspends retraction")
        check(countdown() == countdown() && countdown() != countdown(revision: 1),
              "A new tab or quick interaction restarts the timer, ordinary redraws do not")
        check([1, 2, 3].allSatisfy { countdown(mode: $0) == nil }, "Fixed modes never schedule retraction")

        let json = """
        [{"id":"z","title":"伏笔","color":"#FBE6A8","quote":"原文"},
         {"id":"a","title":"Later","color":"#DFD0F1","quote":"Another chapter"}]
        """
        let tabs = try JSONDecoder().decode([NativePageTab].self, from: Data(json.utf8))
        check(tabs.map(\.id) == ["z", "a"] && tabs[0].quote == "原文",
              "The bridge supplies book order and editing data without screen coordinates")
        let added = NativePageTab(id: "new", title: "伏笔", color: "#FBE6A8", quote: "原文")
        for index in 0...tabs.count {
            var updated = tabs
            updated.insert(added, at: index)
            check(NativePageTab.insertedID(from: tabs, to: updated) == added.id,
                  "Follow insertions anywhere in book order, even with identical captions and quotes")
        }
        let edited = NativePageTab(id: "z", title: "Edited", color: "#FBE6A8", quote: "原文")
        check(NativePageTab.insertedID(from: [], to: [added]) == nil
              && NativePageTab.insertedID(from: tabs, to: [edited, tabs[1]]) == nil
              && NativePageTab.insertedID(from: tabs, to: tabs.reversed()) == nil
              && NativePageTab.insertedID(from: tabs, to: []) == nil,
              "Initial load, edit, reorder and reset must not redirect scrolling")

        check(layout(0) == nil && layout(1, mode: 3) == nil && layout(12, mode: 3, collapsed: true) == nil,
              "Empty or hidden rails cannot take gestures")
        for mode in [0, 1] {
            let rail = layout(2, mode: mode)!
            check(rail.showsTitle && rail.paperWidth == 28 && rail.hitWidth == 44
                  && rail.frame == CGRect(x: 346, y: 44, width: 44, height: 150),
                  "Two larger labels only occupy their rows and gap")
            check(rail.tipWidth(current: false) == 0 && rail.tipWidth(current: true) == 12,
                  "Only current labels point into the page")
        }
        check(layout(2, mode: 1, collapsed: true)?.showsTitle == true, "Expanded overrides a previous timeout")
        let bars = layout(1, mode: 2)!
        check(!bars.showsTitle && bars.paperWidth == 12 && bars.hitWidth == 44
              && bars.frame.height == 72 && bars.tipWidth(current: true) == 8,
              "Strips retain a full touch target and current marker")
        check(layout(1, margin: 16)?.hitWidth == 44 && layout(1, width: 17)?.hitWidth == 17
              && layout(1, mode: 2, margin: 8)?.hitWidth == 44,
              "Keep a finger-sized target within the viewport")
        check(layout(2, margin: 180, width: 1024)?.frame == CGRect(x: 976, y: 44, width: 48, height: 150),
              "A wide iPad gutter must not become one large hit target")
        check(layout(2, height: 163) == nil && layout(2, height: 164)?.rowHeight == 44,
              "In tight landscape bounds keep one touchable row if possible, never cover reserved controls")
        check(layout(1, width: 0) == nil && layout(1, width: .infinity) == nil && layout(1, height: .nan) == nil
              && layout(1, margin: .nan) == nil, "Transient invalid geometry must not create a rail")

        for height: CGFloat in [164, 172, 227, 228, 357, 650, 1024] {
            for count in [1, 3, 10, 32, 10_000] {
                let rail = layout(count, height: height)!
                let retracted = layout(count, collapsed: true, height: height)!
                check(!retracted.showsTitle && retracted.paperWidth == 12 && retracted.frame == rail.frame
                      && retracted.hitWidth == rail.hitWidth && retracted.rowHeight == rail.rowHeight,
                      "Automatic strips preserve every row, hit target and scroll viewport at any density")
                let content = CGFloat(count) * rail.rowHeight + CGFloat(count - 1) * NativePageTabLayout.spacing
                check(rail.frame.minY == 44 && rail.frame.maxY <= height - 76 && rail.frame.maxX == 390,
                      "The rail respects the top, bottom and trailing safe bounds")
                check(rail.frame.height == min(content, height - 120),
                      "Overflow scrolls in the available viewport rather than squeezing rows or grouping tabs")
            }
        }

        check(NativePageTabLayout.bottomInset(safeBottom: 34, chromeVisible: false, footerVisible: true,
                                              footerHeight: 24, speechPresented: false, speechBarVisible: false) == 58,
              "Normal reading reserves only safe area and footer")
        check(NativePageTabLayout.bottomInset(safeBottom: 34, chromeVisible: false, footerVisible: false,
                                              footerHeight: 24, speechPresented: false, speechBarVisible: false) == 38,
              "Hidden footer keeps minimal bottom margin")
        let dockedBottom = NativePageTabLayout.bottomInset(safeBottom: 34, chromeVisible: false, footerVisible: true,
                                                           footerHeight: 24, speechPresented: false,
                                                           speechBarVisible: true, speechControlsHeight: 56)
        check(dockedBottom == 130,
              "Right-docked speech button reserves its height plus breathing room above footer")
        let dynamicBarBottom = NativePageTabLayout.bottomInset(safeBottom: 34, chromeVisible: true, footerVisible: true,
                                                               footerHeight: 24, speechPresented: false,
                                                               speechBarVisible: true, speechControlsHeight: 72)
        check(dynamicBarBottom == 262,
              "Active speech with visible chrome clears both bottom toolbar and measured speech bar")
        let playerBottom = NativePageTabLayout.bottomInset(safeBottom: 34, chromeVisible: false, footerVisible: true,
                                                           footerHeight: 24, speechPresented: true,
                                                           speechBarVisible: true, speechControlsHeight: 292)
        check(playerBottom == 346,
              "Expanded speech player keeps overflowing page tabs strictly above the player card")
        let overflowing = NativePageTabLayout(count: 40, in: CGSize(width: 390, height: 844), mode: 0,
                                              collapsed: false, margin: 24, top: 63, bottom: dockedBottom)!
        check(overflowing.frame.maxY <= 844 - dockedBottom && overflowing.frame.maxX == 390,
              "Overflowing page tabs on the trailing edge stop above the right-docked speech control")
        check(NativePageTabLayout.bottomInset(safeBottom: .nan, chromeVisible: false, footerVisible: true,
                                              footerHeight: -5, speechPresented: false,
                                              speechBarVisible: true, speechControlsHeight: .infinity) == 72,
              "Non-finite or negative inset values fall back safely")
        print("Native page tab layout passed \(assertions) assertions")
    }
}

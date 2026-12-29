import Foundation

// Geometry-only stand-in for the reader bridge, which imports the SwiftUI shell.
struct NativePageTab: Equatable {
    let id: String
    let x: Double
    let y: Double
    let left: Bool
}

@main
struct NativePageTabLayoutTests {
    static func main() {
        var assertions = 0
        func check(_ condition: Bool, _ message: String) {
            assertions += 1
            if !condition { fatalError(message) }
        }
        func tab(_ id: String, _ y: Double, left: Bool = false) -> NativePageTab {
            NativePageTab(id: id, x: left ? 12 : 378, y: y, left: left)
        }
        func layout(_ tabs: [NativePageTab], expanded: Bool = true, margin: CGFloat = 30,
                    height: CGFloat = 800) -> [NativePageTabLayout.Placement] {
            NativePageTabLayout.placements(tabs, in: CGSize(width: 390, height: height),
                                           expanded: expanded, margin: margin, top: 44, bottom: 76)
        }

        let spread = [tab("right", 198.5), tab("left", 198.5, left: true)]
        let open = layout(spread)
        let closed = layout(spread, expanded: false)
        check(open.count == 2 && open[0].hitFrame.minX == 12 && open[1].hitFrame.maxX == 378,
              "Left and right sheets use their own outer edge, including insets")
        check(open.allSatisfy { $0.hitFrame.midY == 198.5 && $0.hitFrame.height == 52 && $0.paperWidth == 22 },
              "Separate margins do not displace tabs on the same line")
        check(closed.allSatisfy { $0.paperWidth == 4 && $0.hitFrame.width == 20 && $0.hitFrame.midY == 198.5 },
              "Retraction keeps the line anchor and only a small local hit area")
        check(layout(spread, expanded: false, margin: 8).allSatisfy { $0.hitFrame.width == 8 },
              "A collapsed touch target must not extend across a narrow margin")
        check(layout(spread, margin: 20).allSatisfy { $0.paperWidth == 18 && $0.hitFrame.width == 20 },
              "An expanded paper leaves space before text where possible")

        let edges = layout([tab("top", 1), tab("bottom", 798)])
        check(edges.first?.hitFrame.minY == 44 && edges.last?.hitFrame.maxY == 724,
              "Top and bottom are reserved heights, not absolute coordinates")
        let tinySpread = [tab("right", 70), tab("left", 70, left: true)]
        check(layout(tinySpread, height: 171).isEmpty && layout(tinySpread, height: 172).count == 2,
              "Do not cover reserved areas when one sheet no longer fits")
        let invalid = [tab("above", -1), tab("below", 801), tab("nan", .nan),
                       NativePageTab(id: "badX", x: .infinity, y: 150, left: false)]
        check(layout(invalid).isEmpty, "Offscreen lines and invalid geometry do not stick to a screen edge")

        let neighbors = [tab("b", 300), tab("a", 290), tab("c", 520)]
        let packed = layout(neighbors)
        check(packed.map(\.id) == ["a", "b", "c"] && packed.map(\.hitFrame.midY) == [267, 323, 520],
              "Share collision displacement equally and preserve isolated anchors")
        let scrolled = layout(neighbors.map { tab($0.id, $0.y - 12.25) })
        check(scrolled.map(\.hitFrame.midY) == packed.map { $0.hitFrame.midY - 12.25 },
              "Scroll by exactly the subpoint delta, including packed runs")
        let pile = (0..<12).map { tab("item-\($0)", 250) }
        let crowded = layout(pile + [tab("isolated", 560)])
        check(crowded.contains { $0.tabs.count > 1 } && crowded.last?.hitFrame.midY == 560,
              "Group a locally dense paragraph before it can displace distant tabs")
        check(crowded.flatMap(\.tabs).dropLast() == layout(pile.reversed()).flatMap(\.tabs)[...],
              "Equal anchors retain stable selection order across unordered bridge updates")
        let singleSlot = layout(pile.map { tab($0.id, 70) }, height: 172)
        check(singleSlot.count == 1 && singleSlot[0].tabs.count == pile.count,
              "Every item remains selectable in a single available slot")

        for height in [172, 227, 228, 357, 650, 1024] {
            for count in [1, 3, 10, 32, 128] {
                let input = (0..<count).map { index in tab(String(index), Double(index * 73 % height)) }
                let result = layout(input, height: CGFloat(height))
                let ordered = result.flatMap(\.tabs)
                check(ordered.count == count && Set(ordered.map(\.id)) == Set(input.map(\.id)),
                      "Packing cannot duplicate or drop any visible tab")
                check(ordered.map(\.y) == input.map(\.y).sorted(), "Groups preserve reading order")
                check(result.allSatisfy { $0.hitFrame.minY >= 44 && $0.hitFrame.maxY <= CGFloat(height - 76) },
                      "Every tap target avoids reader chrome")
                for (before, after) in zip(result, result.dropFirst()) {
                    check(before.hitFrame.maxY + 4 <= after.hitFrame.minY, "Tap targets must not collide")
                }
            }
        }
        print("Native page tab layout passed \(assertions) assertions")
    }
}

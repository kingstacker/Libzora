import CoreGraphics

/// All coordinates are reader points. A tab's anchor is the outer edge of
/// its page and the centre of the source line, not the centre of the paper.
enum NativePageTabLayout {
    static let height: CGFloat = 52
    static let spacing: CGFloat = 4

    struct Placement: Identifiable {
        let tabs: [NativePageTab]
        let hitFrame: CGRect
        let paperWidth: CGFloat

        var id: String { tabs[0].id }
    }

    static func placements(_ tabs: [NativePageTab], in size: CGSize, expanded: Bool,
                           margin: CGFloat, top: CGFloat, bottom: CGFloat) -> [Placement] {
        let first = max(0, top) + height / 2
        let last = size.height - max(0, bottom) - height / 2
        guard first <= last, size.width > 0, size.width.isFinite, size.height.isFinite else { return [] }

        let paperWidth = min(size.width, expanded ? min(22, max(15, margin - 2)) : 4)
        let hitWidth = min(size.width, max(paperWidth, min(margin, expanded ? 32 : 20)))
        let visible = tabs.filter {
            $0.x.isFinite && $0.y.isFinite && $0.y >= 0 && $0.y <= size.height
        }
        var result: [Placement] = []
        for left in [true, false] {
            let ordered = visible.filter { $0.left == left }.sorted {
                $0.y == $1.y ? $0.id < $1.id : $0.y < $1.y
            }
            let groups = group(ordered, first: first, last: last)
            let centers = pack(groups, first: first, last: last)
            for (group, y) in zip(groups, centers) {
                let edge = CGFloat(group.tabs[0].x)
                let x = min(size.width - hitWidth, max(0, left ? edge : edge - hitWidth))
                let frame = CGRect(x: x, y: y - height / 2, width: hitWidth, height: height)
                result.append(Placement(tabs: group.tabs, hitFrame: frame, paperWidth: paperWidth))
            }
        }
        return result
    }

    private struct Group {
        var tabs: [NativePageTab]
        let anchor: CGFloat
    }

    /// Reserve the earliest feasible slot on this edge. If adding another
    /// paper would push it too far from its line, share the adjacent slot.
    /// This also keeps a dense paragraph from moving distant, isolated tabs.
    private static func group(_ tabs: [NativePageTab], first: CGFloat, last: CGFloat) -> [Group] {
        let step = height + spacing
        var next = first
        var groups: [Group] = []
        for tab in tabs {
            let y = min(last, max(first, CGFloat(tab.y)))
            let earliest = max(next, y - step / 2)
            if earliest <= min(last, y + step / 2) {
                groups.append(Group(tabs: [tab], anchor: y))
                next = earliest + step
            } else {
                groups[groups.count - 1].tabs.append(tab)
            }
        }
        return groups
    }

    /// Subtract one pitch per slot. Non-overlap now means nondecreasing
    /// values, so pooling adjacent violations centres each colliding run
    /// around its source lines without a directional bias or frame history.
    private static func pack(_ groups: [Group], first: CGFloat, last: CGFloat) -> [CGFloat] {
        let step = height + spacing
        var runs: [(mean: CGFloat, count: Int)] = []
        for (index, group) in groups.enumerated() {
            var mean = group.anchor - CGFloat(index) * step
            var count = 1
            while let previous = runs.last, previous.mean > mean {
                runs.removeLast()
                count += previous.count
                mean += (previous.mean - mean) * CGFloat(previous.count) / CGFloat(count)
            }
            runs.append((mean, count))
        }
        let limit = last - CGFloat(groups.count - 1) * step
        var centers: [CGFloat] = []
        for run in runs {
            let base = min(limit, max(first, run.mean))
            for _ in 0..<run.count { centers.append(base + CGFloat(centers.count) * step) }
        }
        return centers
    }
}

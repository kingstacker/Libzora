import CoreGraphics

/// Require a deliberate one-finger pull, not a fast flick or the tail of a pinch.
struct ReaderImageDismissGesture {
    private var eligible = false

    mutating func track(first: Bool, fitted: Bool, touches: Int) {
        eligible = (first || eligible) && fitted && touches == 1
    }

    mutating func cancel() { eligible = false }

    mutating func finish(_ delta: CGPoint, height: CGFloat, fitted: Bool) -> Bool {
        defer { cancel() }
        let distance = min(150, max(88, height * 0.14))
        return eligible && fitted && height > 0 && -delta.y >= distance && -delta.y > abs(delta.x) * 1.5
    }
}

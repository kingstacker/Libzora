import CoreGraphics

@main
struct ReaderImageDismissGestureTests {
    static func main() {
        var swipe = ReaderImageDismissGesture()
        func test(_ y: CGFloat, x: CGFloat = 0, height: CGFloat = 800, fitted: Bool = true,
                  endFitted: Bool = true, touches: Int = 1, cancelled: Bool = false) -> Bool {
            swipe.track(first: true, fitted: fitted, touches: 1)
            if cancelled { swipe.cancel() }
            swipe.track(first: false, fitted: endFitted, touches: touches)
            return swipe.finish(CGPoint(x: x, y: y), height: height, fitted: endFitted)
        }
        precondition(test(-120) && test(-90, height: 390) && test(-150, height: 1366))
        precondition(!test(-80) && !test(200) && !test(-130, x: 100))
        precondition(!test(-220, fitted: false) && !test(-220, endFitted: false))
        precondition(!test(-220, touches: 2) && !test(-220, cancelled: true))
        precondition(!swipe.finish(CGPoint(x: 0, y: -200), height: 800, fitted: true))
        print("Reader image dismissal checks passed")
    }
}

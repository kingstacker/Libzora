import Foundation

struct ReaderFontTransfer {
    let key: String
    let channel = UUID().uuidString
    private(set) var progress: Double = 0

    // A canceled task can still have events queued on the main thread, even
    // when another attempt for the same catalog entry has already started.
    mutating func receive(channel: String, progress: Double) {
        guard channel == self.channel, progress.isFinite else { return }
        self.progress = min(1, max(self.progress, progress))
    }
}

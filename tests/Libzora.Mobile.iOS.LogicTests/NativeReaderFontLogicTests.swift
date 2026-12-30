import Foundation

@main
struct NativeReaderFontLogicTests {
    static func main() throws {
        let canceled = ReaderFontTransfer(key: "catalog:example")
        var retry = ReaderFontTransfer(key: canceled.key)
        retry.receive(channel: canceled.channel, progress: 1)
        precondition(retry.progress == 0, "Late events from a canceled attempt must not complete a retry")
        retry.receive(channel: retry.channel, progress: 0.6)
        retry.receive(channel: retry.channel, progress: 0.4)
        retry.receive(channel: retry.channel, progress: .infinity)
        precondition(retry.progress == 0.6)
        retry.receive(channel: retry.channel, progress: 1.1)
        precondition(retry.progress == 1)
        print("Native reader font transfer tests passed")
    }
}

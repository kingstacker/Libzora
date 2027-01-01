import Combine
import Foundation
import SwiftUI

struct NativeEvent: Decodable {
    let type: String
    let message: String?
    let reader: ReaderSnapshot?
    let pageTabs: [NativePageTab]?
    let currentPageTabIds: [String]?
    let prompt: NativePrompt?
    let preferences: MobilePreferences?
    let language: String?
    let id: Int64?
    let dialog: ReaderDialog?
    let media: ReaderMedia?
    let footnote: ReaderFootnote?
    let search: ReaderSearchBatch?
    let txtImport: TxtReview?
    let busy: Bool?
    let operationTitle: String?
    let operationDetail: String?
    let progress: Double?
    let completedFiles: Int?
    let totalFiles: Int?
    let completedBytes: Int64?
    let totalBytes: Int64?
    let uploadBytesPerSecond: Int64?
    let historyEntry: String?
    let indeterminate: Bool?
    let channel: String?
    let sessionId: String?
    let providerId: String?
    let text: String?
    let reasoning: String?
    let status: String?
    let sources: [AiSource]?
    let enabled: Bool?
    let china: Bool?
    let international: Bool?
    let bookId: String?
    let missingBookIds: [String]?
    let direction: String?
    let tab: Int?
    let account: AccountStatus?
    let appleUserIdentifier: String?
}

/// Reader state changes on page turns and speech progress. Only the reader
/// observes it, so the library tabs below are not re-rendered.
@MainActor
final class NativeReaderSession: ObservableObject {
    @Published var state = ReaderSnapshot()
    let pageTabs = NativePageTabStream()
    @Published var dialog: ReaderDialog?
    @Published var media: ReaderMedia?
    @Published var footnote: ReaderFootnote?
    @Published var searchBatch: ReaderSearchBatch?
    /// Delivers every progressive search batch synchronously on the main actor
    /// so back-to-back incremental deltas are never coalesced away.
    let searchBatches = PassthroughSubject<ReaderSearchBatch, Never>()
    private var aiChats: [String: NativeAiChatModel] = [:]
    var appearanceSessionId = ""
    /// Monotonic per reading session. SwiftUI may recreate the reader view
    /// (resetting @State) while the renderer keeps the last revision, so an
    /// older-looking counter would make the renderer ignore appearance changes.
    var appearanceRevision = 0
    var appearanceColorScheme: ColorScheme?

    func aiChat(for bookId: String) -> NativeAiChatModel {
        if let existing = aiChats[bookId] { return existing }
        let created = NativeAiChatModel(bookId: bookId)
        aiChats[bookId] = created
        return created
    }

    func receiveAiStream(
        sessionId: String,
        text: String,
        reasoning: String,
        status: String,
        sources: [AiSource]
    ) {
        for chat in aiChats.values where chat.activeStreamId == sessionId {
            chat.applyStreamUpdate(text: text, reasoning: reasoning, status: status, sources: sources)
        }
    }

    func reset() {
        state = ReaderSnapshot()
        pageTabs.reset()
        dialog = nil
        media = nil
        footnote = nil
        searchBatch = nil
        for chat in aiChats.values { chat.cancelAndDispose() }
        aiChats.removeAll()
        appearanceSessionId = ""
        appearanceRevision = 0
        appearanceColorScheme = nil
    }
}

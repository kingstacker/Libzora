// Isolated staged-writer proof. These operations are never called by the
// signed product; they share the scoped conditional transport, not V1 storage.
import Foundation

struct LZV2StagedImport: Codable {
    let bookId: String
    let book: LZV2Book
    var posted: [String] = []
    var cancelling = false
}

extension LZCloudKitV2TrashOperator {
    func beginStaged(generation: UInt64, revision: UInt64, bookID: String, book: LZV2Book,
                     authorizeLocalIntent: () async throws -> Bool) async throws {
        guard cipher.scope.writeProtocol == .stagedV1, LZCloudKitV2Scope.isHex(bookID, 32),
              let writeID = book.importWriteId, LZCloudKitV2Scope.isHex(writeID, 32),
              (1...16).contains(book.assets.count), Set(book.assets).count == book.assets.count else {
            throw LZCloudKitV2Error.boundary
        }
        var (control, state) = try await at(generation, revision)
        guard state.books[bookID] == nil, state.trash[bookID] == nil, !state.terminal.contains(bookID),
              state.cancelledImports?[writeID] == nil else { throw LZCloudKitV2Error.conflict }
        var pending = state.stagedImports ?? [:]
        if let stored = pending[writeID] {
            guard stored.bookId == bookID, stored.book == book, !stored.cancelling else { throw LZCloudKitV2Error.conflict }
            return
        }
        let previous = Set(state.books.values.flatMap(\.assets) + state.trash.values.flatMap { $0.book.assets }
                            + state.jobs.values.flatMap(\.candidates))
        guard pending.count < 8, !pending.values.contains(where: { $0.bookId == bookID }),
              state.reservedAssets.isDisjoint(with: book.assets), previous.isDisjoint(with: book.assets) else {
            throw LZCloudKitV2Error.conflict
        }
        let ids = try book.assets.map(cipher.scope.assetID)
        guard try await database.exactPresent(ids).isEmpty else { throw LZCloudKitV2Error.conflict }
        pending[writeID] = LZV2StagedImport(bookId: bookID, book: book)
        state.stagedImports = pending
        try state.advance()
        guard try await authorizeLocalIntent() else { throw LZCloudKitV2Error.boundary }
        try await control.change(cipher.seal(state)) // First durable reference; no asset mutation.
    }

    func stageBatch(generation: UInt64, revision: UInt64, writeID: String,
                    ciphertexts: [String: Data], authorizeLocalIntent: () async throws -> Bool) async throws {
        guard cipher.scope.writeProtocol == .stagedV1, (1...2).contains(ciphertexts.count),
              ciphertexts.values.allSatisfy({ (1...Self.maxAssetBytes).contains($0.count) }),
              ciphertexts.values.reduce(0, { $0 + $1.count }) <= 4 * 1024 * 1024 else {
            throw LZCloudKitV2Error.boundary
        }
        var (control, state) = try await at(generation, revision)
        guard var item = state.stagedImports?[writeID], !item.cancelling,
              Set(ciphertexts.keys).isSubset(of: Set(item.book.assets)),
              Set(ciphertexts.keys).isDisjoint(with: item.posted) else { throw LZCloudKitV2Error.conflict }
        let inserting = try ciphertexts.map { key, bytes in
            guard key == Self.ciphertextKey(bytes) else { throw LZCloudKitV2Error.invalidSelection }
            return LZV2AssetInsert(id: try cipher.scope.assetID(key), ciphertext: bytes)
        }
        // If this check sees an unexpected object, we do not adopt or delete it.
        guard try await database.exactPresent(inserting.map(\.id)).isEmpty else {
            throw LZCloudKitV2Error.conflict
        }
        item.posted = (item.posted + Array(ciphertexts.keys)).sorted()
        state.stagedImports?[writeID] = item
        try state.advance()
        // A failed or ambiguously acknowledged batch never writes assets
        // without its exact signed control record receipt.
        guard try await authorizeLocalIntent() else { throw LZCloudKitV2Error.boundary }
        try await control.change(cipher.seal(state), inserting: inserting)
    }

    func finishStaged(generation: UInt64, revision: UInt64, writeID: String,
                      authorizeLocalIntent: () async throws -> Bool) async throws {
        guard cipher.scope.writeProtocol == .stagedV1 else { throw LZCloudKitV2Error.boundary }
        var (control, state) = try await at(generation, revision)
        guard let item = state.stagedImports?[writeID], !item.cancelling,
              Set(item.posted) == Set(item.book.assets), !state.terminal.contains(item.bookId) else {
            throw LZCloudKitV2Error.conflict
        }
        for key in item.book.assets {
            let exact = try await database.exactCiphertext(cipher.scope.assetID(key))
            guard Self.ciphertextKey(exact) == key else { throw LZCloudKitV2Error.invalidSelection }
        }
        state.stagedImports?.removeValue(forKey: writeID)
        state.books[item.bookId] = item.book
        try state.advance()
        guard try await authorizeLocalIntent() else { throw LZCloudKitV2Error.boundary }
        try await control.change(cipher.seal(state)) // At this point only, the book is visible.
    }

    // Explicit caller action, never inferred from age or a missing local file.
    func cancelStaged(generation: UInt64, revision: UInt64, writeID: String) async throws {
        guard cipher.scope.writeProtocol == .stagedV1 else { throw LZCloudKitV2Error.boundary }
        var (control, state) = try await at(generation, revision)
        if state.cancelledImports?[writeID] != nil { return }
        guard var item = state.stagedImports?[writeID] else { throw LZCloudKitV2Error.conflict }
        if !item.cancelling {
            item.cancelling = true
            state.stagedImports?[writeID] = item
            try state.advance()
            try await control.change(cipher.seal(state)) // Fence stale stage/finish before any delete.
            (control, state) = try await at(generation, state.revision)
        }
        guard state.stagedImports?[writeID]?.cancelling == true else { throw LZCloudKitV2Error.conflict }
        let posted = try item.posted.map(cipher.scope.assetID)
        let unposted = try item.book.assets.filter { !item.posted.contains($0) }.map(cipher.scope.assetID)
        guard try await database.exactPresent(unposted).isEmpty else {
            throw LZCloudKitV2Error.unverifiedDeletion // never touch an object we did not post
        }
        let present = try await database.exactPresent(posted)
        guard present.isSubset(of: Set(posted)) else { throw LZCloudKitV2Error.boundary }
        if !present.isEmpty {
            try state.advance()
            try await control.change(cipher.seal(state), posted.filter { present.contains($0) })
            (control, state) = try await at(generation, state.revision)
        }
        guard try await database.exactPresent(posted).isEmpty else { throw LZCloudKitV2Error.unverifiedDeletion }
        state.stagedImports?.removeValue(forKey: writeID)
        state.terminal.insert(item.bookId)
        var receipts = state.cancelledImports ?? [:]
        receipts[writeID] = item.bookId
        state.cancelledImports = receipts
        try state.advance()
        try await control.change(cipher.seal(state))
    }
}

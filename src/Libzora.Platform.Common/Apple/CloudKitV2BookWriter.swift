// Offline-gated writer contract; ordinary Apple builds do not link this file.
// The plaintext bridge input goes only from the local checked SQLite book reader
// to this layer. CloudKit receives only immutable encrypted bytes and masked IDs.
import CryptoKit
import Foundation

struct LZCloudKitV2LocalImport: Codable {
    struct Edition: Codable {
        let fileId: String
        let format: String
        let sha256: String
        let bytes: Data
    }

    let version: Int
    let bookId: String
    let title: String
    let authors: String
    let bookRevision: Int64
    let editions: [Edition]
    let cover: Data?
}

struct LZCloudKitV2BookManifest: Codable, Equatable {
    struct Chunk: Codable, Equatable {
        let key: String
        let length: Int
    }
    struct Component: Codable, Equatable {
        let id: String
        let role: String
        let digest: String
        let length: Int
        let chunks: [Chunk]
    }
    let version: Int
    let bookId: String
    let title: String
    let authors: String
    // An import-time book-only metadata snapshot, not a device SQL or V1 snapshot.
    let localBookRevision: Int64
    let editions: [Component]
    let cover: Component?
}

struct LZCloudKitV2PreparedImport: Codable {
    let bookId: String
    let writeId: String
    let originalFingerprint: String
    let nativeBook: LZV2Book
    let zoneName: String
    let needsStagedUpload: Bool?
    fileprivate let assets: [String: Data]
}

struct LZCloudKitV2BookWriter {
    static let chunkBytes = 1_500_000
    static let maxPlainBytes = 3_900_000
    static let stagedMaxPlainBytes = 12_000_000
    static let coverLimit = 1_000_000
    static let manifestLimit = 64 * 1024
    private static let formats: Set<String> = ["epub", "pdf", "txt", "cbz"]
    let operatorAPI: LZCloudKitV2TrashOperator

    private var zone: String { operatorAPI.cipher.scope.zone.zoneName }
    private var isStagedScope: Bool { operatorAPI.cipher.scope.writeProtocol == .stagedV1 }
    private var plainLimit: Int { isStagedScope ? Self.stagedMaxPlainBytes : Self.maxPlainBytes }
    private func secret(_ purpose: String) -> SymmetricKey {
        HKDF<SHA256>.deriveKey(inputKeyMaterial: operatorAPI.cipher.key, salt: Data(zone.utf8),
                               info: Data(("libzora-cloudkit-v2-book-" + purpose).utf8), outputByteCount: 32)
    }

    private func aad(_ fields: [String]) -> Data { Data(([zone] + fields).joined(separator: "\n").utf8) }
    private func digest(_ data: Data) -> String { LZCloudKitV2TrashOperator.ciphertextKey(data) }

    func prepare(wire: Data, expectedBookId: String) throws -> LZCloudKitV2PreparedImport {
        guard wire.count <= (isStagedScope ? 16_200_000 : 5_400_000) else { throw LZCloudKitV2Error.invalidSelection } // bounded Base64 handoff
        let input = try JSONDecoder().decode(LZCloudKitV2LocalImport.self, from: wire)
        guard input.version == 1, input.bookId == expectedBookId, LZCloudKitV2Scope.isHex(input.bookId, 32),
              !input.title.isEmpty, input.title.utf8.count <= 4096, input.authors.utf8.count <= 4096,
              input.bookRevision > 0, (1...6).contains(input.editions.count),
              Set(input.editions.map(\.fileId)).count == input.editions.count,
              input.editions.allSatisfy({ LZCloudKitV2Scope.isHex($0.fileId, 32) && Self.formats.contains($0.format)
                && LZCloudKitV2Scope.isHex($0.sha256, 64) && !$0.bytes.isEmpty && $0.bytes.count <= plainLimit }),
              input.cover.map({ !$0.isEmpty && $0.count <= Self.coverLimit }) ?? true,
              input.editions.reduce(input.cover?.count ?? 0, { $0 + $1.bytes.count }) <= plainLimit else {
            throw LZCloudKitV2Error.invalidSelection
        }
        let bodyKey = secret("components")
        var assets: [String: Data] = [:]
        func component(id: String, role: String, data: Data, expected: String? = nil) throws -> LZCloudKitV2BookManifest.Component {
            let hash = digest(data)
            guard expected == nil || expected == hash else { throw LZCloudKitV2Error.invalidSelection }
            var chunks: [LZCloudKitV2BookManifest.Chunk] = []
            for start in stride(from: 0, to: data.count, by: Self.chunkBytes) {
                let part = data.subdata(in: start..<min(start + Self.chunkBytes, data.count))
                // Random nonces; no deterministic encryption shared between
                // independently imported books. Every object is authenticated
                // to its scope, stable book, component role and chunk index.
                let binding = aad(["component", input.bookId, id, role, String(chunks.count)])
                guard let sealed = try AES.GCM.seal(part, using: bodyKey, authenticating: binding).combined else {
                    throw LZCloudKitV2Error.invalidLedger
                }
                let key = digest(sealed)
                guard assets.updateValue(sealed, forKey: key) == nil else { throw LZCloudKitV2Error.invalidLedger }
                chunks.append(.init(key: key, length: part.count))
            }
            return .init(id: id, role: role, digest: hash, length: data.count, chunks: chunks)
        }

        let editions = try input.editions.sorted(by: { $0.fileId < $1.fileId }).map {
            try component(id: $0.fileId, role: $0.format, data: $0.bytes, expected: $0.sha256)
        }
        let cover = try input.cover.map { try component(id: "cover", role: "cover", data: $0) }
        let manifest = LZCloudKitV2BookManifest(version: 1, bookId: input.bookId, title: input.title, authors: input.authors,
            localBookRevision: input.bookRevision, editions: editions, cover: cover)
        let encoded = try JSONEncoder().encode(manifest)
        let wireBytes = assets.values.reduce(0, { $0 + $1.count })
        let needsStaging = assets.count > 8 || wireBytes > (4 * 1024 * 1024)
        guard encoded.count <= Self.manifestLimit, (!needsStaging || isStagedScope), assets.count <= 16,
              wireBytes <= plainLimit + 16 * 28,
              let sealed = try AES.GCM.seal(encoded, using: secret("manifest"), authenticating: aad(["manifest", input.bookId])).combined else {
            throw LZCloudKitV2Error.invalidSelection
        }
        let writeId = UUID().uuidString.lowercased().replacingOccurrences(of: "-", with: "")
        return LZCloudKitV2PreparedImport(bookId: input.bookId, writeId: writeId, originalFingerprint: digest(wire),
            nativeBook: LZV2Book(sealedBookManifest: sealed, assets: assets.keys.sorted(), importWriteId: writeId),
            zoneName: zone, needsStagedUpload: needsStaging, assets: assets)
    }

    func validate(_ prepared: LZCloudKitV2PreparedImport) throws -> LZCloudKitV2BookManifest {
        guard prepared.zoneName == zone, LZCloudKitV2Scope.isHex(prepared.writeId, 32),
              LZCloudKitV2Scope.isHex(prepared.originalFingerprint, 64),
              prepared.nativeBook.importWriteId == prepared.writeId,
              prepared.needsStagedUpload != true || isStagedScope,
              prepared.assets.keys.sorted() == prepared.nativeBook.assets.sorted(),
              prepared.assets.allSatisfy({ digest($0.value) == $0.key }) else { throw LZCloudKitV2Error.boundary }
        return try decode(prepared.nativeBook, expectedBookId: prepared.bookId)
    }

    func publish(prepared: LZCloudKitV2PreparedImport, generation: UInt64, revision: UInt64,
                 authorizeLocalIntent: () async throws -> Bool) async throws {
        _ = try validate(prepared)
        // Reuse prepared ciphertext on retry. If a commit response was lost,
        // reconcile the exact manifest and assets, without any second write.
        let state = try await operatorAPI.read()
        guard state.generation == generation else { throw LZCloudKitV2Error.conflict }
        if let saved = state.books[prepared.bookId] {
            guard saved == prepared.nativeBook else { throw LZCloudKitV2Error.conflict }
            _ = try decode(saved, expectedBookId: prepared.bookId)
            for asset in saved.assets {
                let exact = try await operatorAPI.database.exactCiphertext(operatorAPI.cipher.scope.assetID(asset))
                guard prepared.assets[asset] == exact else { throw LZCloudKitV2Error.unverifiedDeletion }
            }
            return
        }
        guard state.revision == revision, state.trash[prepared.bookId] == nil, !state.terminal.contains(prepared.bookId)
            else { throw LZCloudKitV2Error.conflict }
        if prepared.needsStagedUpload == true {
            try await publishStaged(prepared, generation: generation, firstRevision: revision, authorize: authorizeLocalIntent)
        } else {
            try await operatorAPI.publishNew(generation: generation, revision: revision, bookID: prepared.bookId,
                                             book: prepared.nativeBook, stagedCiphertexts: prepared.assets,
                                             authorizeLocalIntent: authorizeLocalIntent)
        }
    }

    private func publishStaged(_ prepared: LZCloudKitV2PreparedImport, generation: UInt64,
                               firstRevision: UInt64, authorize: () async throws -> Bool) async throws {
        let id = prepared.writeId
        try await operatorAPI.beginStaged(generation: generation, revision: firstRevision, bookID: prepared.bookId,
                                           book: prepared.nativeBook, authorizeLocalIntent: authorize)
        for _ in 0...prepared.assets.count {
            let current = try await operatorAPI.read()
            guard current.generation == generation,
                  let item = current.stagedImports?[id], !item.cancelling,
                  item.bookId == prepared.bookId, item.book == prepared.nativeBook else {
                throw LZCloudKitV2Error.conflict
            }
            let remaining = prepared.nativeBook.assets.filter { !item.posted.contains($0) }
            if remaining.isEmpty {
                try await operatorAPI.finishStaged(generation: generation, revision: current.revision, writeID: id,
                                                  authorizeLocalIntent: authorize)
                return
            }
            let keys = Array(remaining.prefix(2))
            let packet = prepared.assets.filter { keys.contains($0.key) }
            guard packet.count == keys.count else { throw LZCloudKitV2Error.invalidLedger }
            try await operatorAPI.stageBatch(generation: generation, revision: current.revision, writeID: id,
                                              ciphertexts: packet, authorizeLocalIntent: authorize)
        }
        throw LZCloudKitV2Error.conflict
    }

    func decode(_ book: LZV2Book, expectedBookId: String) throws -> LZCloudKitV2BookManifest {
        guard LZCloudKitV2Scope.isHex(expectedBookId, 32), book.sealedBookManifest.count <= Self.manifestLimit + 28 else {
            throw LZCloudKitV2Error.invalidLedger
        }
        let box = try AES.GCM.SealedBox(combined: book.sealedBookManifest)
        let decoded = try AES.GCM.open(box, using: secret("manifest"), authenticating: aad(["manifest", expectedBookId]))
        let manifest = try JSONDecoder().decode(LZCloudKitV2BookManifest.self, from: decoded)
        let components = manifest.editions + [manifest.cover].compactMap { $0 }
        let keys = components.flatMap(\.chunks).map(\.key)
        guard manifest.version == 1, manifest.bookId == expectedBookId, manifest.localBookRevision > 0,
              (1...6).contains(manifest.editions.count), Set(manifest.editions.map(\.id)).count == manifest.editions.count,
              !manifest.title.isEmpty, manifest.title.utf8.count <= 4096, manifest.authors.utf8.count <= 4096,
              manifest.editions.allSatisfy({ Self.formats.contains($0.role) && LZCloudKitV2Scope.isHex($0.id, 32) }),
              manifest.cover.map({ $0.id == "cover" && $0.role == "cover" && $0.length <= Self.coverLimit }) ?? true,
              keys.count <= (isStagedScope ? 16 : 8), Set(keys).count == keys.count, keys.sorted() == book.assets.sorted(),
              components.allSatisfy({ (1...plainLimit).contains($0.length)
                 && LZCloudKitV2Scope.isHex($0.digest, 64) && (1...16).contains($0.chunks.count)
                 && $0.chunks.allSatisfy({ (1...Self.chunkBytes).contains($0.length) && LZCloudKitV2Scope.isHex($0.key, 64) })
                 && $0.chunks.reduce(0, { $0 + $1.length }) == $0.length
              }), components.reduce(0, { $0 + $1.length }) <= plainLimit else { throw LZCloudKitV2Error.invalidLedger }
        return manifest
    }

    /// Recovers bytes only for a book still active in this exact scoped
    /// ledger. A remembered manifest is not a restore grant: an old device
    /// must not adopt a book while its retired assets are still being cleaned.
    /// The caller must keep its account/local-data lease through installation.
    func readActiveComponent(generation: UInt64, bookId: String, componentId: String,
                             authorizeLocalDelivery: () async throws -> Bool) async throws -> Data {
        guard LZCloudKitV2Scope.isHex(bookId, 32), try await authorizeLocalDelivery()
            else { throw LZCloudKitV2Error.boundary }
        let original = try await operatorAPI.read()
        guard original.generation == generation, let book = original.books[bookId]
            else { throw LZCloudKitV2Error.notRestorable }
        let restored = try await restore(book, expectedBookId: bookId, componentId: componentId) { asset in
            try await operatorAPI.database.exactCiphertext(operatorAPI.cipher.scope.assetID(asset))
        }
        guard try await authorizeLocalDelivery() else { throw LZCloudKitV2Error.boundary }
        let current = try await operatorAPI.read()
        guard current.generation == generation, current.books[bookId] == book,
              try await authorizeLocalDelivery() else { throw LZCloudKitV2Error.notRestorable }
        return restored
    }

    // On cold installation all formats and cover must come from the same
    // control record. This short-lived plaintext DTO stays inside the
    // isolated installer (only tests may write its synthetic version).
    func readActiveInstallPayload(generation: UInt64, bookId: String,
                                  authorizeLocalDelivery: () async throws -> Bool) async throws -> Data {
        guard LZCloudKitV2Scope.isHex(bookId, 32), try await authorizeLocalDelivery()
            else { throw LZCloudKitV2Error.boundary }
        let original = try await operatorAPI.read()
        guard original.generation == generation, let book = original.books[bookId]
            else { throw LZCloudKitV2Error.notRestorable }
        let manifest = try decode(book, expectedBookId: bookId)
        func body(_ component: String) async throws -> Data {
            try await restore(book, expectedBookId: bookId, componentId: component) { asset in
                try await operatorAPI.database.exactCiphertext(operatorAPI.cipher.scope.assetID(asset))
            }
        }
        var editions: [LZCloudKitV2LocalImport.Edition] = []
        for item in manifest.editions {
            editions.append(.init(fileId: item.id, format: item.role, sha256: item.digest, bytes: try await body(item.id)))
        }
        let cover: Data?
        if let item = manifest.cover { cover = try await body(item.id) }
        else { cover = nil }
        guard try await authorizeLocalDelivery() else { throw LZCloudKitV2Error.boundary }
        let current = try await operatorAPI.read()
        guard current.generation == generation, current.books[bookId] == book,
              try await authorizeLocalDelivery() else { throw LZCloudKitV2Error.notRestorable }
        return try JSONEncoder().encode(LZCloudKitV2LocalImport(version: manifest.version, bookId: bookId,
            title: manifest.title, authors: manifest.authors, bookRevision: manifest.localBookRevision, editions: editions, cover: cover))
    }

    private func restore(_ book: LZV2Book, expectedBookId: String, componentId: String,
                 readExact: (String) async throws -> Data) async throws -> Data {
        let manifest = try decode(book, expectedBookId: expectedBookId)
        guard let component = (manifest.editions + [manifest.cover].compactMap { $0 }).first(where: { $0.id == componentId })
            else { throw LZCloudKitV2Error.invalidSelection }
        var result = Data(capacity: component.length)
        for (index, part) in component.chunks.enumerated() {
            let ciphertext = try await readExact(part.key)
            guard ciphertext.count == part.length + 28, digest(ciphertext) == part.key else {
                throw LZCloudKitV2Error.invalidLedger
            }
            let box = try AES.GCM.SealedBox(combined: ciphertext)
            let bytes = try AES.GCM.open(box, using: secret("components"),
                authenticating: aad(["component", expectedBookId, component.id, component.role, String(index)]))
            result.append(bytes)
        }
        guard result.count == component.length, digest(result) == component.digest else {
            throw LZCloudKitV2Error.invalidLedger
        }
        return result
    }
}

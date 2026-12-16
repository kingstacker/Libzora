import CloudKit
import CryptoKit
import Foundation

private actor FakeV2Database: LZCloudKitV2Database, LZV2EnrollmentPort {
    let controlID: CKRecord.ID
    var cipherBytes: Data?
    var assets: Set<CKRecord.ID>
    var encryptedAssets: [CKRecord.ID: Data] = [:]
    var insertionCounts: [CKRecord.ID: Int] = [:]
    var dropNextPublishReply = false
    var version = 0
    var presenceReads = 0
    var nextDeletionConflict = false
    var simulateUnconfirmedDelete = false
    init(_ scope: LZCloudKitV2Scope, initial: Data?, assets: [CKRecord.ID]) {
        controlID = scope.controlID()
        cipherBytes = initial
        self.assets = Set(assets)
    }
    func exactCiphertext(_ id: CKRecord.ID) async throws -> Data { try readCiphertext(id) }
    func alterCiphertext(_ id: CKRecord.ID, to body: Data) { encryptedAssets[id] = body }
    func presenceReadCount() -> Int { presenceReads }
    func injectConflict() { nextDeletionConflict = true }
    func loseNextPublishReply() { dropNextPublishReply = true }
    func insertionCount(for id: CKRecord.ID) -> Int { insertionCounts[id, default: 0] }
    func seedUnmanagedTestObject(_ id: CKRecord.ID) { assets.insert(id) }
    func removeUnmanagedTestObject(_ id: CKRecord.ID) { assets.remove(id) }
    func readCiphertext(_ id: CKRecord.ID) throws -> Data {
        guard id.zoneID == controlID.zoneID, let body = encryptedAssets[id] else {
            throw LZCloudKitV2Error.invalidSelection
        }
        return body
    }
    func leaveObjectsForNextAttempt() { simulateUnconfirmedDelete = true }
    func corruptControl() { cipherBytes?.append(0) }
    func fetchExactControl(_ id: CKRecord.ID) async throws -> Data? {
        guard id == controlID else { throw LZCloudKitV2Error.boundary }
        return cipherBytes
    }
    func createExactNewZoneAndControl(_ id: CKRecord.ID, initial: Data) async throws {
        guard id == controlID, cipherBytes == nil, assets.isEmpty else { throw LZCloudKitV2Error.conflict }
        cipherBytes = initial
    }

    func loadControl(_ id: CKRecord.ID) async throws -> LZCloudKitV2Commit {
        guard id == controlID, let cipherBytes else { throw LZCloudKitV2Error.boundary }
        let revision = version
        return LZCloudKitV2Commit(envelope: cipherBytes) { next, inserting, deleting in
            try self.apply(next, inserting, deleting, expected: revision)
        }
    }
    private func apply(_ next: Data, _ inserting: [LZV2AssetInsert], _ deleting: [CKRecord.ID], expected: Int) throws {
        let newIDs = inserting.map(\.id)
        guard expected == version, (deleting + newIDs).allSatisfy({ $0.zoneID == controlID.zoneID && $0 != controlID }),
              Set(newIDs).isDisjoint(with: assets) else {
            throw LZCloudKitV2Error.conflict
        }
        if (!deleting.isEmpty || !inserting.isEmpty), nextDeletionConflict {
            nextDeletionConflict = false
            throw LZCloudKitV2Error.conflict
        }
        if simulateUnconfirmedDelete && !deleting.isEmpty {
            simulateUnconfirmedDelete = false
        } else {
            for id in deleting { assets.remove(id); encryptedAssets[id] = nil }
        }
        assets.formUnion(newIDs)
        for item in inserting {
            encryptedAssets[item.id] = item.ciphertext
            insertionCounts[item.id, default: 0] += 1
        }
        cipherBytes = next
        version += 1
        if !inserting.isEmpty, dropNextPublishReply {
            dropNextPublishReply = false
            throw LZCloudKitV2Error.unverifiedDeletion
        }
    }
    func exactPresent(_ ids: [CKRecord.ID]) async throws -> Set<CKRecord.ID> {
        guard ids.allSatisfy({ $0.zoneID == controlID.zoneID && $0 != controlID }) else {
            throw LZCloudKitV2Error.boundary
        }
        presenceReads += 1
        return assets.intersection(ids)
    }
}

private actor FakeV2EnrollmentPort: LZV2EnrollmentPort {
    let address: CKRecord.ID
    var control: Data?
    var creations = 0
    var loseNextResponse = false

    init(_ address: CKRecord.ID) { self.address = address }
    func fetchExactControl(_ id: CKRecord.ID) async throws -> Data? {
        guard id == address else { throw LZCloudKitV2Error.boundary }
        return control
    }
    func createExactNewZoneAndControl(_ id: CKRecord.ID, initial: Data) async throws {
        guard address == id, control == nil else { throw LZCloudKitV2Error.conflict }
        control = initial
        creations += 1
        if loseNextResponse { loseNextResponse = false; throw LZCloudKitV2Error.unverifiedDeletion }
    }
    func loseCreationReply() { loseNextResponse = true }
    func confirmedCreations() -> Int { creations }
    func removeOnlyFixture() { control = nil }
}

private struct SyntheticColdInstallReceipt: Codable {
    let accountId: String
    let accountGeneration: UInt64
    let zone: String
    let zoneGeneration: UInt64
    let enrollmentId: String
    let packetDigest: String
}

@main enum V2TransportFakeRunner {
    static let a = String(repeating: "1", count: 32)
    static let b = String(repeating: "2", count: 32)
    static let job = String(repeating: "3", count: 32)
    static let shared = String(repeating: "a", count: 64)
    static let unique = String(repeating: "b", count: 64)
    static let account = UUID(uuidString: "c0000000-0000-0000-0000-000000000001")!
    static let secondAccount = UUID(uuidString: "c0000000-0000-0000-0000-000000000002")!
    static let apple = String(repeating: "d", count: 64)
    static let encryptedBook = Data("synthetic encrypted book manifest placeholder".utf8)

    static func ensure(_ condition: Bool) throws {
        if !condition { throw LZCloudKitV2Error.unverifiedDeletion }
    }
    static func reject(_ execute: () async throws -> Void) async throws {
        var rejected = false
        do { try await execute() }
        catch { rejected = true }
        try ensure(rejected)
    }
    static func makeScope(_ account: UUID, _ env: LZCloudKitV2Scope.Environment,
                          _ protocolVersion: LZCloudKitV2Scope.WriteProtocol = .atomicV1,
                          freshNonce: String? = nil) throws -> LZCloudKitV2Scope {
        try LZCloudKitV2Scope(signedContainer: "iCloud.com.example.libzora-v2-offline", environment: env,
                              appleIdentityDigest: apple, libzoraAccount: account, international: true,
                              writeProtocol: protocolVersion, freshNamespaceNonce: freshNonce)
    }
    private static func fixture(_ protocolVersion: LZCloudKitV2Scope.WriteProtocol = .atomicV1) throws -> (LZCloudKitV2TrashOperator, FakeV2Database) {
        let scope = try makeScope(account, .development, protocolVersion)
        let cipher = LZCloudKitV2LedgerCipher(scope: scope, key: SymmetricKey(size: .bits256))
        let state = LZV2Ledger(zoneName: scope.zone.zoneName, generation: 1, revision: 0, books: [
            a: LZV2Book(sealedBookManifest: encryptedBook, assets: [shared, unique]),
            b: LZV2Book(sealedBookManifest: encryptedBook, assets: [shared])
        ])
        let fake = try FakeV2Database(scope, initial: cipher.seal(state), assets: [scope.assetID(unique), scope.assetID(shared)])
        return (LZCloudKitV2TrashOperator(cipher: cipher, database: fake), fake)
    }
    static func main() async throws {
        do {
            let (op, fake) = try fixture()
            let prior = try await op.moveToTrash(generation: 1, revision: 0, bookID: a)
            let reinstalled = LZCloudKitV2TrashOperator(cipher: op.cipher, database: fake)
            let seen = try await reinstalled.read()
            try ensure(seen.books[a] == nil && seen.trash[a]?.selection == prior &&
                seen.trash[a]?.book.sealedBookManifest == encryptedBook && seen.terminal.isEmpty)
            try await reinstalled.restore(generation: 1, revision: 1, item: prior)
            let restored = try await op.read()
            try ensure(restored.books[a]?.assets == [shared, unique] && restored.trash[a] == nil)
            let latest = try await op.moveToTrash(generation: 1, revision: 2, bookID: a)
            try await reject { try await op.retire(generation: 1, revision: 3, jobID: job, confirmed: [prior]) }
            try await op.retire(generation: 1, revision: 3, jobID: job, confirmed: [latest])
            try await reject { try await reinstalled.restore(generation: 1, revision: 4, item: latest) }
            try await reject {
                try await op.updateExisting(generation: 1, revision: 4, bookID: a,
                    book: LZV2Book(sealedBookManifest: encryptedBook, assets: [unique]))
            }
            try ensure(try await op.collect(generation: 1, revision: 4, jobID: job) == [unique])
            let ids = try [op.cipher.scope.assetID(unique), op.cipher.scope.assetID(shared)]
            try ensure(try await fake.exactPresent(ids) == [ids[1]])
            let result = try await reinstalled.read()
            try ensure(result.terminal == [a] && result.jobs[job]?.physicallyConfirmed == [unique])
        }
        do {
            let (op, fake) = try fixture()
            let key = try await op.moveToTrash(generation: 1, revision: 0, bookID: a)
            let other = try await op.moveToTrash(generation: 1, revision: 1, bookID: b)
            try await op.retire(generation: 1, revision: 2, jobID: job, confirmed: [key])
            await fake.injectConflict()
            try await reject { _ = try await op.collect(generation: 1, revision: 3, jobID: job) }
            let afterConflict = try await op.read()
            try ensure(afterConflict.revision == 3 && afterConflict.jobs[job]?.physicallyConfirmed.isEmpty == true)
            await fake.leaveObjectsForNextAttempt()
            try await reject { _ = try await op.collect(generation: 1, revision: 3, jobID: job) }
            let afterUnconfirmed = try await op.read()
            try ensure(afterUnconfirmed.revision == 4 && afterUnconfirmed.jobs[job]?.physicallyConfirmed.isEmpty == true)
            try ensure(try await op.collect(generation: 1, revision: 4, jobID: job) == [unique])
            let latest = try await op.read()
            try ensure(latest.trash[b]?.selection == other && latest.trash[b]?.book.assets == [shared])
        }
        do {
            let (op, fake) = try fixture()
            let otherScope = try makeScope(secondAccount, .development)
            let prodScope = try makeScope(account, .production)
            try ensure(op.cipher.scope.zone != otherScope.zone && op.cipher.scope.zone != prodScope.zone)
            let defaultZone = CKRecordZone.ID(zoneName: "_defaultZone", ownerName: CKCurrentUserDefaultName)
            try await reject { _ = try await fake.loadControl(CKRecord.ID(recordName: "control", zoneID: defaultZone)) }
            try await reject { _ = try await fake.loadControl(otherScope.controlID()) }
            try await reject { _ = try await op.moveToTrash(generation: 0, revision: 0, bookID: a) }
            await fake.corruptControl()
            try await reject { _ = try await op.read() }
        }
        do {
            let (op, fake) = try fixture()
            let copy = Data("separate synthetic sealed ciphertext".utf8)
            let key = LZCloudKitV2TrashOperator.ciphertextKey(copy)
            let newTitle = String(repeating: "8", count: 32)
            let newBook = LZV2Book(sealedBookManifest: encryptedBook, assets: [shared, key])
            let id = try op.cipher.scope.assetID(key)
            try await reject { try await op.publishNew(generation: 1, revision: 0, bookID: newTitle,
                book: newBook, stagedCiphertexts: [key: Data([0, 1])]) { true } }
            await fake.injectConflict()
            try await reject { try await op.publishNew(generation: 1, revision: 0, bookID: newTitle,
                book: newBook, stagedCiphertexts: [key: copy]) { true } }
            try ensure(try await fake.exactPresent([id]).isEmpty)
            try ensure(try await op.read().books[newTitle] == nil)
            try await op.publishNew(generation: 1, revision: 0, bookID: newTitle, book: newBook,
                                    stagedCiphertexts: [key: copy]) { true }
            try ensure(try await fake.exactPresent([id]) == [id])
            try await reject { try await op.updateExisting(generation: 1, revision: 1, bookID: newTitle,
                book: LZV2Book(sealedBookManifest: encryptedBook, assets: [shared])) }
            let gone = try await op.moveToTrash(generation: 1, revision: 1, bookID: newTitle)
            try await op.retire(generation: 1, revision: 2, jobID: job, confirmed: [gone])
            try ensure(try await op.collect(generation: 1, revision: 3, jobID: job) == [key])
            try ensure(try await fake.exactPresent([id]).isEmpty)
            try await reject { try await op.publishNew(generation: 1, revision: 5, bookID: newTitle,
                book: newBook, stagedCiphertexts: [key: copy]) { true } }
        }
        let importId = String(repeating: "8", count: 32)
        let file = String(repeating: "9", count: 32)
        let fakeBook = Data(repeating: 0x21, count: LZCloudKitV2BookWriter.chunkBytes + 47)
        let syntheticCover = Data("test-only cover".utf8)
        let local = LZCloudKitV2LocalImport(version: 1, bookId: importId, title: "Synthetic book",
            authors: "Fixture", bookRevision: 1, editions: [.init(fileId: file, format: "pdf",
                sha256: LZCloudKitV2TrashOperator.ciphertextKey(fakeBook), bytes: fakeBook)], cover: syntheticCover)
        do {
            let (op, fake) = try fixture()
            let writer = LZCloudKitV2BookWriter(operatorAPI: op)
            let packet = try writer.prepare(wire: JSONEncoder().encode(local), expectedBookId: importId)
            try ensure(packet.nativeBook.assets.count == 3) // two contiguous body blocks plus cover
            let scope = op.cipher.scope
            let plan = try writer.decode(packet.nativeBook, expectedBookId: importId)
            try ensure(plan.editions.first?.chunks.count == 2 && plan.localBookRevision == 1)
            try await reject { _ = try writer.decode(packet.nativeBook, expectedBookId: a) }
            let other = try makeScope(secondAccount, .development)
            let otherOperator = LZCloudKitV2TrashOperator(cipher: .init(scope: other, key: op.cipher.key), database: fake)
            try await reject { try await LZCloudKitV2BookWriter(operatorAPI: otherOperator).publish(
                prepared: packet, generation: 1, revision: 0) { true } }

            // The normal small-book path must recheck after all remote existence
            // probes.  An account/device switch in that window cannot upload.
            let presenceBefore = await fake.presenceReadCount()
            var checkedAfterRemote = false
            try await reject { try await writer.publish(prepared: packet, generation: 1, revision: 0) {
                checkedAfterRemote = await fake.presenceReadCount() > presenceBefore
                return false
            } }
            try ensure(checkedAfterRemote)
            try ensure((try await op.read()).books[importId] == nil)
            try ensure(try await fake.exactPresent(packet.nativeBook.assets.map(scope.assetID)).isEmpty)

            await fake.injectConflict()
            try await reject { try await writer.publish(prepared: packet, generation: 1, revision: 0) { true } }
            try ensure(try await fake.exactPresent(packet.nativeBook.assets.map(scope.assetID)).isEmpty)
            await fake.loseNextPublishReply()
            try await reject { try await writer.publish(prepared: packet, generation: 1, revision: 0) { true } }
            try await writer.publish(prepared: packet, generation: 1, revision: 0) { false } // exact lost ACK is read-only
            try ensure(try await op.read().revision == 1)
            let saved = try await op.read().books[importId]!
            let exact = try scope.assetID(saved.assets[0])
            let originalCiphertext = try await fake.readCiphertext(exact)
            await fake.alterCiphertext(exact, to: Data([1, 2, 3]))
            // Existing record name plus matching write ID is insufficient.
            try await reject { try await writer.publish(prepared: packet, generation: 1, revision: 0) { false } }
            let newReader = LZCloudKitV2BookWriter(operatorAPI: op)
            let affectedComponent = (plan.cover?.chunks.contains { $0.key == saved.assets[0] } == true) ? "cover" : file
            try await reject {
                _ = try await newReader.readActiveComponent(generation: 1, bookId: importId, componentId: affectedComponent) { true }
            }
            await fake.alterCiphertext(exact, to: originalCiphertext)
            try ensure(await fake.insertionCount(for: exact) == 1)
            try ensure(try await newReader.readActiveComponent(generation: 1, bookId: importId, componentId: file) { true } == fakeBook)
            try ensure(try await newReader.readActiveComponent(generation: 1, bookId: importId, componentId: "cover") { true } == syntheticCover)
            let trashed = try await op.moveToTrash(generation: 1, revision: 1, bookID: importId)
            try await op.retire(generation: 1, revision: 2, jobID: job, confirmed: [trashed])
            try ensure(try await op.collect(generation: 1, revision: 3, jobID: job).count == 3)
            try await reject { try await writer.publish(prepared: packet, generation: 1, revision: 5) { true } }
        }
        do {
            let (op, fake) = try fixture()
            let writer = LZCloudKitV2BookWriter(operatorAPI: op)
            let packet = try writer.prepare(wire: JSONEncoder().encode(local), expectedBookId: importId)
            try await writer.publish(prepared: packet, generation: 1, revision: 0) { true }
            try ensure(try await writer.readActiveComponent(generation: 1, bookId: importId, componentId: file) { true } == fakeBook)
            var calls = 0
            // Device A clears the book while B is recovering exact bytes.
            // The assets deliberately remain until the separate GC receipt.
            try await reject {
                _ = try await writer.readActiveComponent(generation: 1, bookId: importId, componentId: file) {
                    calls += 1
                    if calls == 2 {
                        let selected = try await op.moveToTrash(generation: 1, revision: 1, bookID: importId)
                        try await op.retire(generation: 1, revision: 2, jobID: job, confirmed: [selected])
                    }
                    return true
                }
            }
            try ensure(calls == 2)
            let ids = try packet.nativeBook.assets.map(op.cipher.scope.assetID)
            try ensure(try await fake.exactPresent(ids) == Set(ids))
            try await reject {
                _ = try await writer.readActiveComponent(generation: 1, bookId: importId, componentId: file) { true }
            }
            try ensure(try await op.collect(generation: 1, revision: 3, jobID: job).count == ids.count)
            try ensure(try await fake.exactPresent(ids).isEmpty)
        }
        do {
            let (op, _) = try fixture()
            let writer = LZCloudKitV2BookWriter(operatorAPI: op)
            try await reject { _ = try writer.prepare(wire: JSONEncoder().encode(local), expectedBookId: a) }
            let bad = LZCloudKitV2LocalImport(version: 1, bookId: importId, title: local.title,
                authors: local.authors, bookRevision: 1,
                editions: [.init(fileId: file, format: "pdf", sha256: String(repeating: "1", count: 64), bytes: fakeBook)], cover: nil)
            try await reject { _ = try writer.prepare(wire: JSONEncoder().encode(bad), expectedBookId: importId) }
            try await reject { _ = try writer.prepare(wire: Data(repeating: 1, count: 5_400_001), expectedBookId: importId) }
        }
        if let input = ProcessInfo.processInfo.environment["LIBZORA_TEST_ICLOUDV2_LOCAL_IMPORT_FIXTURE"] {
            let wire = try Data(contentsOf: URL(fileURLWithPath: input))
            let local = try JSONDecoder().decode(LZCloudKitV2LocalImport.self, from: wire)
            let (op, _) = try fixture()
            let writer = LZCloudKitV2BookWriter(operatorAPI: op)
            let staged = try writer.prepare(wire: wire, expectedBookId: local.bookId)
            try await writer.publish(prepared: staged, generation: 1, revision: 0) { true }
            try ensure(try await writer.readActiveComponent(generation: 1, bookId: local.bookId,
                                                            componentId: local.editions[0].fileId) { true } == local.editions[0].bytes)
            try ensure(try await writer.readActiveComponent(generation: 1, bookId: local.bookId, componentId: "cover") { true } == local.cover)
            print("v2_checked_sqlite_to_swift_to_fake_cloud_roundtrip=pass")
        }
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("lz-v2-outbox-fixture-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: false)
        defer { try? FileManager.default.removeItem(at: folder) }
        func preparedFor(_ writer: LZCloudKitV2BookWriter, _ id: String) throws -> LZCloudKitV2PreparedImport {
            let synthetic = Data("Synthetic encrypted-queue body.".utf8)
            let local = LZCloudKitV2LocalImport(version: 1, bookId: id, title: "Synthetic encrypted-queue title",
                authors: "Offline fixture", bookRevision: 1, editions: [.init(fileId: file, format: "epub",
                    sha256: LZCloudKitV2TrashOperator.ciphertextKey(synthetic), bytes: synthetic)], cover: nil)
            return try writer.prepare(wire: JSONEncoder().encode(local), expectedBookId: id)
        }
        do {
            let (op, fake) = try fixture()
            let writer = LZCloudKitV2BookWriter(operatorAPI: op)
            let packet = try preparedFor(writer, importId)
            let queue = try LZCloudKitV2ImportOutbox(inside: folder, writer: writer, capacity: 2)
            let id = try queue.enqueue(packet, generation: 1)
            try ensure(try queue.enqueue(packet, generation: 1) == id)
            let file = queue.directory.appendingPathComponent("pending-v1.bin")
            let encrypted = try Data(contentsOf: file)
            try ensure(encrypted.range(of: Data("Synthetic encrypted-queue title".utf8)) == nil)
            try ensure(encrypted.range(of: Data(id.utf8)) == nil)
            let restarted = try LZCloudKitV2ImportOutbox(inside: folder, writer: writer, capacity: 2)
            try ensure(try restarted.pendingIds() == [id])
            // Changed local source or a stale denial retains pending work
            // without creating the book or a single asset.
            try await reject { try await restarted.send(id) { _, _, _ in false } }
            try ensure(try await op.read().books[importId] == nil)
            await fake.injectConflict()
            let local: (String, Int64, String) async throws -> Bool = {
                $0 == importId && $1 == 1 && $2 == packet.originalFingerprint
            }
            try await reject { try await restarted.send(id, authorizeLocalIntent: local) }
            try ensure(try restarted.pendingIds() == [id])
            await fake.loseNextPublishReply()
            try await reject { try await restarted.send(id, authorizeLocalIntent: local) }
            try ensure(try restarted.pendingIds() == [id])
            let afterLoss = try await op.read()
            try ensure(afterLoss.books[importId]?.importWriteId == id && afterLoss.revision == 1)

            let afterRestart = try LZCloudKitV2ImportOutbox(inside: folder, writer: writer, capacity: 2)
            try await afterRestart.send(id) { _, _, _ in throw LZCloudKitV2OutboxError.ambiguousLocalIntent }
            try ensure(try afterRestart.pendingIds().isEmpty)
            try ensure(try await op.read().revision == 1) // no network write after the lost response
        }
        do {
            let (op, fake) = try fixture()
            let writer = LZCloudKitV2BookWriter(operatorAPI: op)
            // New key produces a different encrypted journal even at the same
            // fixture path; run this case in a separate synthetic directory.
            let root = folder.appendingPathComponent("backlog-fixture")
            try FileManager.default.createDirectory(at: root, withIntermediateDirectories: false)
            let queue = try LZCloudKitV2ImportOutbox(inside: root, writer: writer, capacity: 2)
            let packetA = try preparedFor(writer, importId)
            let secondBook = String(repeating: "7", count: 32)
            let packetB = try preparedFor(writer, secondBook)
            let thirdBook = String(repeating: "6", count: 32)
            let first = try queue.enqueue(packetA, generation: 1)
            let next = try queue.enqueue(packetB, generation: 1)
            try await reject { _ = try queue.enqueue(preparedFor(writer, importId), generation: 1) }
            try await reject { _ = try queue.enqueue(preparedFor(writer, thirdBook), generation: 1) }
            try ensure(try queue.pendingIds() == [first, next])

            let otherScope = try makeScope(secondAccount, .development)
            let otherOperator = LZCloudKitV2TrashOperator(cipher: .init(scope: otherScope, key: op.cipher.key),
                                                           database: fake)
            let other = try LZCloudKitV2ImportOutbox(inside: root, writer: .init(operatorAPI: otherOperator), capacity: 2)
            try ensure(try other.pendingIds().isEmpty)
            try await reject { try await other.send(first) { _, _, _ in true } }
            let originalFile = queue.directory.appendingPathComponent("pending-v1.bin")
            let otherFile = other.directory.appendingPathComponent("pending-v1.bin")
            try FileManager.default.copyItem(at: originalFile, to: otherFile)
            try await reject { _ = try other.pendingIds() } // cannot replay A’s encrypted outbox under B
            try ensure(try queue.pendingIds() == [first, next])

            let wrongKey = LZCloudKitV2TrashOperator(cipher: .init(scope: op.cipher.scope, key: SymmetricKey(size: .bits256)),
                                                    database: fake)
            let noKey = try LZCloudKitV2ImportOutbox(inside: root, writer: .init(operatorAPI: wrongKey), capacity: 2)
            try await reject { _ = try noKey.pendingIds() }
            try await queue.send(first) { $0 == importId && $1 == 1 && $2 == packetA.originalFingerprint }
            try ensure(try queue.pendingIds() == [next])
            try await queue.send(next) { $0 == secondBook && $1 == 1 && $2 == packetB.originalFingerprint }
            let published = try await op.read()
            try ensure(published.books[secondBook]?.importWriteId == next
                && published.books[importId]?.importWriteId == first && published.revision == 2)
            let stale = try queue.enqueue(preparedFor(writer, thirdBook), generation: 2)
            try await reject { try await queue.send(stale) { _, _, _ in true } }
            try ensure(try queue.pendingIds() == [stale] && published.books[thirdBook] == nil)
        }
        let wire: Data
        if let actual = ProcessInfo.processInfo.environment["LIBZORA_TEST_ICLOUDV2_LARGE_FIXTURE"] {
            wire = try Data(contentsOf: URL(fileURLWithPath: actual))
        } else {
            let body = Data(repeating: 0x5a, count: 6_200_000)
            let input = LZCloudKitV2LocalImport(version: 1, bookId: importId, title: "Synthetic staging fixture",
                authors: "Offline tests", bookRevision: 2,
                editions: [.init(fileId: file, format: "epub", sha256: LZCloudKitV2TrashOperator.ciphertextKey(body), bytes: body)],
                cover: syntheticCover)
            wire = try JSONEncoder().encode(input)
        }
        let large = try JSONDecoder().decode(LZCloudKitV2LocalImport.self, from: wire)
        try ensure(large.editions[0].bytes.count > LZCloudKitV2BookWriter.maxPlainBytes)
        do {
            let (old, _) = try fixture()
            let (op, fake) = try fixture(.stagedV1)
            let writer = LZCloudKitV2BookWriter(operatorAPI: op)
            try ensure(old.cipher.scope.zone != op.cipher.scope.zone)
            try await reject {
                _ = try LZCloudKitV2BookWriter(operatorAPI: old).prepare(wire: wire, expectedBookId: large.bookId)
            }
            let prepared = try writer.prepare(wire: wire, expectedBookId: large.bookId)
            try ensure(prepared.needsStagedUpload == true && prepared.nativeBook.assets.count > 2)
            let root = folder.appendingPathComponent("staged-file-recovery")
            try FileManager.default.createDirectory(at: root, withIntermediateDirectories: false)
            let queue = try LZCloudKitV2ImportOutbox(inside: root, writer: writer, capacity: 2)
            let operation = try queue.enqueue(prepared, generation: 1)
            await fake.injectConflict()
            try await reject { try await queue.send(operation) { _, _, _ in true } }
            let afterConflict = try await op.read()
            try ensure(afterConflict.stagedImports?[operation]?.posted.isEmpty == true)
            try ensure(try await fake.exactPresent(prepared.nativeBook.assets.map(op.cipher.scope.assetID)).isEmpty)
            await fake.loseNextPublishReply()
            try await reject { try await queue.send(operation) { _, _, _ in true } }
            let afterLoss = try await op.read()
            let pending = afterLoss.stagedImports![operation]!
            try ensure(pending.posted.count == 2 && afterLoss.books[large.bookId] == nil)
            try ensure(try await fake.exactPresent(pending.posted.map(op.cipher.scope.assetID)).count == 2)
            let stolen = LZV2Book(sealedBookManifest: encryptedBook, assets: [pending.posted[0]])
            try await reject { try await op.publishNew(generation: 1, revision: afterLoss.revision,
                                                       bookID: String(repeating: "6", count: 32), book: stolen,
                                                       stagedCiphertexts: [:]) { true } }
            let reopened = try LZCloudKitV2ImportOutbox(inside: root, writer: writer, capacity: 2)
            try ensure(try reopened.pendingIds() == [operation])
            // A partial commit may have a record name but a bad body. It
            // cannot become a visible book on a cold retry until fixed.
            let previouslyPosted = try op.cipher.scope.assetID(pending.posted[0])
            let exactPreviouslyPosted = try await fake.readCiphertext(previouslyPosted)
            await fake.alterCiphertext(previouslyPosted, to: Data([0x32]))
            try await reject { try await reopened.send(operation) { _, _, _ in true } }
            try ensure((try await op.read()).books[large.bookId] == nil)
            try ensure(try reopened.pendingIds() == [operation])
            await fake.alterCiphertext(previouslyPosted, to: exactPreviouslyPosted)
            try await reopened.send(operation) { $0 == large.bookId && $1 == large.bookRevision && $2 == prepared.originalFingerprint }
            try ensure(try reopened.pendingIds().isEmpty)
            let after = try await op.read()
            try ensure(after.stagedImports?[operation] == nil && after.books[large.bookId]?.importWriteId == operation)
            let live = after.books[large.bookId]!
            let bytes = try await writer.readActiveComponent(generation: 1, bookId: large.bookId,
                                                               componentId: large.editions[0].fileId) { true }
            try ensure(bytes == large.editions[0].bytes)
            let installation = try await writer.readActiveInstallPayload(generation: 1, bookId: large.bookId) { true }
            let restoredPacket = try JSONDecoder().decode(LZCloudKitV2LocalImport.self, from: installation)
            try ensure(restoredPacket.bookId == large.bookId && restoredPacket.bookRevision == large.bookRevision
                && restoredPacket.editions[0].fileId == large.editions[0].fileId
                && restoredPacket.editions[0].bytes == large.editions[0].bytes)
            for key in live.assets {
                try ensure(try await fake.insertionCount(for: op.cipher.scope.assetID(key)) == 1)
            }

            let trashed = try await op.moveToTrash(generation: 1, revision: after.revision, bookID: large.bookId)
            let trashRevision = try await op.read().revision
            try await op.retire(generation: 1, revision: trashRevision, jobID: job, confirmed: [trashed])
            let retiredRevision = try await op.read().revision
            try ensure(try await op.collect(generation: 1, revision: retiredRevision, jobID: job).count == live.assets.count)
            let end = try await op.read()
            try await reject { try await writer.publish(prepared: prepared, generation: 1, revision: end.revision) { true } }
            try ensure(try await fake.exactPresent(live.assets.map(op.cipher.scope.assetID)).isEmpty)
            try ensure(try await fake.exactPresent([op.cipher.scope.assetID(shared)]).count == 1)
            if ProcessInfo.processInfo.environment["LIBZORA_TEST_ICLOUDV2_LARGE_FIXTURE"] != nil {
                print("v2_staged_ordinary_sqlite_epub_gt_3_9mb_roundtrip=pass")
            }
        }
        do {
            let (op, fake) = try fixture(.stagedV1)
            let writer = LZCloudKitV2BookWriter(operatorAPI: op)
            let prepared = try writer.prepare(wire: wire, expectedBookId: large.bookId)
            let root = folder.appendingPathComponent("staged-cancellation")
            try FileManager.default.createDirectory(at: root, withIntermediateDirectories: false)
            let queue = try LZCloudKitV2ImportOutbox(inside: root, writer: writer, capacity: 1)
            let localTicket = try queue.enqueue(prepared, generation: 1)
            try await reject { try await queue.acknowledgeStagedCancellation(localTicket) }
            var calls = 0
            try await reject { try await writer.publish(prepared: prepared, generation: 1, revision: 0) {
                calls += 1
                return calls < 3
            } }
            let staged = try await op.read()
            let draft = staged.stagedImports![prepared.writeId]!
            try ensure(draft.posted.count == 2 && staged.books[large.bookId] == nil)
            let unknownKey = draft.book.assets.first { !draft.posted.contains($0) }!
            let unknownId = try op.cipher.scope.assetID(unknownKey)
            await fake.seedUnmanagedTestObject(unknownId)
            try await reject { try await op.cancelStaged(generation: 1, revision: staged.revision, writeID: prepared.writeId) }
            let fenced = try await op.read()
            try ensure(fenced.stagedImports?[prepared.writeId]?.cancelling == true)
            try ensure(try await fake.exactPresent([unknownId]).count == 1)
            try await reject { try await op.finishStaged(generation: 1, revision: fenced.revision, writeID: prepared.writeId) { true } }
            await fake.removeUnmanagedTestObject(unknownId)
            await fake.leaveObjectsForNextAttempt()
            try await reject { try await op.cancelStaged(generation: 1, revision: fenced.revision, writeID: prepared.writeId) }
            let unresolved = try await op.read()
            try ensure(unresolved.stagedImports?[prepared.writeId]?.cancelling == true)
            try await op.cancelStaged(generation: 1, revision: unresolved.revision, writeID: prepared.writeId)
            let end = try await op.read()
            try ensure(end.stagedImports?[prepared.writeId] == nil && end.terminal.contains(large.bookId)
                && end.cancelledImports?[prepared.writeId] == large.bookId)
            try ensure(try await fake.exactPresent(draft.posted.map(op.cipher.scope.assetID)).isEmpty)
            try ensure(try await fake.exactPresent([op.cipher.scope.assetID(shared)]).count == 1)
            try await queue.acknowledgeStagedCancellation(localTicket)
            try ensure(try queue.pendingIds().isEmpty)
            try await reject { try await writer.publish(prepared: prepared, generation: 1, revision: end.revision) { true } }
        }
        do {
            let scope = try makeScope(account, .development, .stagedV1)
            let cipher = LZCloudKitV2LedgerCipher(scope: scope, key: SymmetricKey(size: .bits256))
            let port = FakeV2EnrollmentPort(scope.controlID())
            let setup = LZCloudKitV2Enrollment(cipher: cipher, port: port)
            let old = LZV2EnrollmentIdentity(zone: scope.zone, accountGeneration: 17, isolatedProfile: false)
            let fresh = LZV2EnrollmentIdentity(zone: scope.zone, accountGeneration: 17, isolatedProfile: true)
            let switched = LZV2EnrollmentIdentity(zone: scope.zone, accountGeneration: 18, isolatedProfile: true)
            try await reject { _ = try await setup.prepare(observed: old, confirmation: job) }
            let plan = try await setup.prepare(observed: fresh, confirmation: job)
            try ensure(await port.confirmedCreations() == 0)
            try await reject { try await setup.enable(plan) { switched } }
            try ensure(await port.confirmedCreations() == 0)
            await port.loseCreationReply()
            try await reject { try await setup.enable(plan) { fresh } }
            try ensure(await port.confirmedCreations() == 1)
            try ensure(!(await setup.isActive(plan)))
            try await setup.enable(plan) { fresh }
            try ensure(await setup.isActive(plan))
            try ensure(await port.confirmedCreations() == 1)
            await setup.rollback()
            try ensure(!(await setup.isActive(plan)))
            try ensure(try await port.fetchExactControl(scope.controlID()) != nil)

            let wrong = try await setup.prepare(observed: fresh, confirmation: a)
            try await reject { try await setup.enable(wrong) { fresh } }
            try ensure(!(await setup.isActive(wrong)))
            try ensure(await port.confirmedCreations() == 1)
            await setup.rollback()
            let cancelled = try await setup.prepare(observed: fresh, confirmation: job)
            try await reject { try await setup.enable(cancelled) {
                await setup.rollback()
                return fresh
            } }
            try ensure(!(await setup.isActive(cancelled)))
            await port.removeOnlyFixture()
            let missing = try await setup.prepare(observed: fresh, confirmation: job)
            try await reject { try await setup.enable(missing) { fresh } }
            try ensure(await port.confirmedCreations() == 1)

            let afterWritePort = FakeV2EnrollmentPort(scope.controlID())
            let afterWrite = LZCloudKitV2Enrollment(cipher: cipher, port: afterWritePort)
            let written = try await afterWrite.prepare(observed: fresh, confirmation: b)
            var verifications = 0
            try await reject { try await afterWrite.enable(written) {
                verifications += 1
                if verifications == 3 { await afterWrite.rollback() }
                return fresh
            } }
            try ensure(verifications == 3)
            try ensure(!(await afterWrite.isActive(written)))
            try ensure(await afterWritePort.confirmedCreations() == 1)
            try ensure(try await afterWritePort.fetchExactControl(scope.controlID()) != nil)
            let explicitRetry = try await afterWrite.prepare(observed: fresh, confirmation: b)
            try await afterWrite.enable(explicitRetry) { fresh }
            try ensure(await afterWrite.isActive(explicitRetry))
            try ensure(await afterWritePort.confirmedCreations() == 1)
        }
        do {
            let scope = try makeScope(account, .development, .stagedV1, freshNonce: job)
            let sameDevicePeer = try makeScope(account, .development, .stagedV1, freshNonce: job)
            let legacyZone = try makeScope(account, .development, .stagedV1)
            let anotherRun = try makeScope(account, .development, .stagedV1, freshNonce: a)
            let otherAccount = try makeScope(secondAccount, .development, .stagedV1, freshNonce: job)
            try ensure(scope.zone == sameDevicePeer.zone && scope.zone != legacyZone.zone
                && scope.zone != anotherRun.zone && scope.zone != otherAccount.zone)
            try await reject { _ = try makeScope(account, .production, .stagedV1, freshNonce: job) }
            try await reject { _ = try makeScope(account, .development, .atomicV1, freshNonce: job) }
            let cipher = LZCloudKitV2LedgerCipher(scope: scope, key: SymmetricKey(size: .bits256))
            let cloud = FakeV2Database(scope, initial: nil, assets: [])
            let op = LZCloudKitV2TrashOperator(cipher: cipher, database: cloud)
            let owner = LZV2EnrollmentIdentity(zone: scope.zone, accountGeneration: 17, isolatedProfile: true)
            let activation = LZCloudKitV2Enrollment(cipher: cipher, port: cloud)
            let ticket = try await activation.prepare(observed: owner, confirmation: job)
            try await reject { _ = try await op.read() } // preflight did not enable anything
            try await activation.enable(ticket) { owner }
            let producer = LZCloudKitV2BookWriter(operatorAPI: op)
            let body = try producer.prepare(wire: wire, expectedBookId: large.bookId)
            try await producer.publish(prepared: body, generation: 1, revision: 0) { await activation.isActive(ticket) }
            let coldReader = LZCloudKitV2BookWriter(operatorAPI: .init(cipher: cipher, database: cloud))
            let downloaded = try await coldReader.readActiveInstallPayload(generation: 1, bookId: large.bookId) {
                await activation.isActive(ticket)
            }
            let cold = try JSONDecoder().decode(LZCloudKitV2LocalImport.self, from: downloaded)
            try ensure(cold.editions[0].bytes == large.editions[0].bytes && cold.bookId == large.bookId)
            if let output = ProcessInfo.processInfo.environment["LIBZORA_TEST_ICLOUDV2_INSTALL_WIRE"] {
                let current = try await op.read()
                let proof = SyntheticColdInstallReceipt(accountId: account.uuidString.lowercased(),
                    accountGeneration: ticket.identity.accountGeneration, zone: current.zoneName,
                    zoneGeneration: current.generation, enrollmentId: current.enrollmentID!,
                    packetDigest: LZCloudKitV2TrashOperator.ciphertextKey(downloaded))
                try downloaded.write(to: URL(fileURLWithPath: output), options: .atomic)
                try JSONEncoder().encode(proof).write(to: URL(fileURLWithPath: output + ".receipt"), options: .atomic)
                print("v2_explicit_enrollment_to_verified_cold_install_packet=pass")
            }
            await activation.rollback()
            try await reject {
                _ = try await coldReader.readActiveInstallPayload(generation: 1, bookId: large.bookId) {
                    await activation.isActive(ticket)
                }
            }
            try ensure((try await op.read()).enrollmentID == ticket.enrollmentID) // no remote cleanup on rollback
        }
        print("native_v2_cas_fake=pass suites=13 cloudkit_requests=0")
    }
}

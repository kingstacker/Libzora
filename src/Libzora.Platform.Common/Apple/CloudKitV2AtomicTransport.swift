// V2 candidate: not linked by the legacy build script. Bootstrap/migration must
// supply a verified private custom zone and authenticated initial ledger first.
import CloudKit
import CryptoKit
import Foundation

enum LZCloudKitV2Error: Error { case boundary, invalidLedger, conflict, notRestorable, invalidSelection, unverifiedDeletion }

struct LZCloudKitV2Scope {
    enum Environment: String { case development, production }
    enum WriteProtocol: String { case atomicV1, stagedV1 }
    let writeProtocol: WriteProtocol
    let environment: Environment
    let freshNamespaceNonce: String?
    let zone: CKRecordZone.ID
    let containerIdentifier: String
    let appleIdentityDigest: String
    let libzoraAccount: UUID
    let international: Bool
    init(signedContainer: String, environment: Environment, appleIdentityDigest: String,
         libzoraAccount: UUID, international: Bool, writeProtocol: WriteProtocol = .atomicV1,
         freshNamespaceNonce: String? = nil) throws {
        guard signedContainer.hasPrefix("iCloud."), !signedContainer.contains("\n"),
              Self.isHex(appleIdentityDigest, 64), libzoraAccount != UUID(uuidString: "00000000-0000-0000-0000-000000000000"),
              freshNamespaceNonce.map({ Self.isHex($0, 32) && environment == .development && writeProtocol == .stagedV1 }) ?? true else {
            throw LZCloudKitV2Error.boundary
        }
        self.containerIdentifier = signedContainer
        self.appleIdentityDigest = appleIdentityDigest
        self.libzoraAccount = libzoraAccount
        self.international = international
        self.writeProtocol = writeProtocol
        self.environment = environment
        self.freshNamespaceNonce = freshNamespaceNonce
        // A separately derived zone prevents previously built clients that
        // understand only one-step V2 from writing around staged reservations.
        let protocolNamespace = writeProtocol == .stagedV1 ? "libzora-cloudkit-v2-staged-1" : "libzora-cloudkit-v2"
        var parts = [protocolNamespace, signedContainer, environment.rawValue, appleIdentityDigest,
                     libzoraAccount.uuidString.lowercased(), international ? "international" : "china"]
        if let freshNamespaceNonce { parts += ["explicit-beta-enrollment-v1", freshNamespaceNonce] }
        let bound = parts.joined(separator: "\n")
        let scope = SHA256.hash(data: Data(bound.utf8)).map { String(format: "%02x", Int($0)) }.joined()
        zone = CKRecordZone.ID(zoneName: "lz-sync-v2-" + scope, ownerName: CKCurrentUserDefaultName)
    }
    func controlID() -> CKRecord.ID { CKRecord.ID(recordName: "control", zoneID: zone) }
    func assetID(_ key: String) throws -> CKRecord.ID {
        guard Self.isHex(key, 64) else { throw LZCloudKitV2Error.boundary }
        return CKRecord.ID(recordName: "asset-" + key, zoneID: zone)
    }
    static func isHex(_ value: String, _ size: Int) -> Bool {
        value.utf8.count == size && value.utf8.allSatisfy { (48...57).contains($0) || (97...102).contains($0) }
    }
}

struct LZV2Book: Codable, Equatable {
    var sealedBookManifest: Data
    var assets: [String]
    var importWriteId: String? = nil
}
struct LZV2Selection: Codable, Hashable {
    let bookID: String
    let trashRevision: UInt64
}
struct LZV2TrashEntry: Codable {
    let selection: LZV2Selection
    let book: LZV2Book
}
struct LZV2RetireJob: Codable {
    let selection: [LZV2Selection]
    let candidates: [String]
    var physicallyConfirmed: [String]
}
struct LZV2Ledger: Codable {
    var zoneName: String
    var generation: UInt64
    var revision: UInt64
    var books: [String: LZV2Book] = [:]
    var trash: [String: LZV2TrashEntry] = [:]
    var terminal: Set<String> = []
    var jobs: [String: LZV2RetireJob] = [:]
    var stagedImports: [String: LZV2StagedImport]? = nil
    var cancelledImports: [String: String]? = nil // immutable write ID → retired book ID
    var enrollmentID: String? = nil // bound only by explicit V2 enrollment
    var reservedAssets: Set<String> { Set((stagedImports ?? [:]).values.flatMap { $0.book.assets }) }
    mutating func advance() throws {
        guard revision < UInt64.max else { throw LZCloudKitV2Error.invalidLedger }
        revision += 1
    }
    func validate(_ scope: LZCloudKitV2Scope) throws {
        let live = Set(books.keys), restorable = Set(trash.keys)
        guard zoneName == scope.zone.zoneName, generation > 0, revision < UInt64.max,
              enrollmentID.map({ LZCloudKitV2Scope.isHex($0, 32) }) ?? true,
              live.isDisjoint(with: restorable), live.isDisjoint(with: terminal), restorable.isDisjoint(with: terminal),
              live.union(restorable).union(terminal).allSatisfy({ LZCloudKitV2Scope.isHex($0, 32) }),
              trash.allSatisfy({ $0.key == $0.value.selection.bookID && $0.value.selection.trashRevision <= revision }),
              Set(jobs.keys).allSatisfy({ LZCloudKitV2Scope.isHex($0, 32) }) else { throw LZCloudKitV2Error.invalidLedger }
        let refs = Array(books.values) + trash.values.map(\.book)
        let writeIds = refs.compactMap(\.importWriteId)
        let staging = stagedImports ?? [:], cancelled = cancelledImports ?? [:]
        let allStaged = staging.values.flatMap { $0.book.assets }
        let previousAssets = Set(refs.flatMap(\.assets) + jobs.values.flatMap(\.candidates))
        let stagedBookIds = staging.values.map(\.bookId)
        guard (scope.writeProtocol == .stagedV1 || (staging.isEmpty && cancelled.isEmpty)),
              staging.count <= 8, Set(stagedBookIds).count == stagedBookIds.count,
              Set(stagedBookIds).isDisjoint(with: live.union(restorable).union(terminal)),
              allStaged.count == Set(allStaged).count, previousAssets.isDisjoint(with: allStaged),
              Set(staging.keys).isDisjoint(with: writeIds), Set(staging.keys).isDisjoint(with: cancelled.keys),
              Set(cancelled.keys).isDisjoint(with: writeIds),
              cancelled.allSatisfy({ LZCloudKitV2Scope.isHex($0.key, 32) && terminal.contains($0.value) }),
              staging.allSatisfy({ id, item in
                  LZCloudKitV2Scope.isHex(id, 32) && LZCloudKitV2Scope.isHex(item.bookId, 32)
                  && item.book.importWriteId == id && (1...16).contains(item.book.assets.count)
                  && !item.book.sealedBookManifest.isEmpty && item.book.sealedBookManifest.count <= 65564
                  && item.book.assets.allSatisfy({ LZCloudKitV2Scope.isHex($0, 64) })
                  && Set(item.posted).count == item.posted.count && Set(item.posted).isSubset(of: Set(item.book.assets))
              }),
              writeIds.count == Set(writeIds).count,
              refs.allSatisfy({ !$0.sealedBookManifest.isEmpty && $0.assets.count <= 32 &&
            Set($0.assets).count == $0.assets.count && $0.assets.allSatisfy({ LZCloudKitV2Scope.isHex($0, 64) })
            && ($0.importWriteId.map { LZCloudKitV2Scope.isHex($0, 32) } ?? true) }),
            jobs.values.allSatisfy({ job in
                !job.selection.isEmpty && job.selection.count <= 16 && job.candidates.count <= 32 &&
                allTerminal(job.selection) && Set(job.candidates).count == job.candidates.count &&
                Set(job.physicallyConfirmed).count == job.physicallyConfirmed.count &&
                Set(job.physicallyConfirmed).isSubset(of: Set(job.candidates)) &&
                job.candidates.allSatisfy({ LZCloudKitV2Scope.isHex($0, 64) })
            }) else { throw LZCloudKitV2Error.invalidLedger }
    }
    private func allTerminal(_ selection: [LZV2Selection]) -> Bool {
        Set(selection.map(\.bookID)).count == selection.count &&
            selection.allSatisfy { terminal.contains($0.bookID) && $0.trashRevision <= revision }
    }
}

struct LZCloudKitV2LedgerCipher {
    static let maxEnvelope = 4_194_304
    let scope: LZCloudKitV2Scope
    let key: SymmetricKey // dedicated derived key, never a persisted passphrase.
    private var binding: Data { Data(("libzora-cloudkit-trash-v2:" + scope.zone.zoneName).utf8) }
    func seal(_ state: LZV2Ledger) throws -> Data {
        try state.validate(scope)
        guard let envelope = try AES.GCM.seal(JSONEncoder().encode(state), using: key,
                                              authenticating: binding).combined,
              envelope.count <= Self.maxEnvelope else { throw LZCloudKitV2Error.invalidLedger }
        return envelope
    }
    func open(_ bytes: Data) throws -> LZV2Ledger {
        guard bytes.count <= Self.maxEnvelope else { throw LZCloudKitV2Error.invalidLedger }
        let box = try AES.GCM.SealedBox(combined: bytes)
        let state = try JSONDecoder().decode(LZV2Ledger.self, from: AES.GCM.open(box, using: key, authenticating: binding))
        try state.validate(scope)
        return state
    }
}

struct LZV2AssetInsert {
    let id: CKRecord.ID
    let ciphertext: Data
}

struct LZCloudKitV2Commit {
    let envelope: Data
    // Actual CK implementation captures the FETCHED control with its Apple
    // recordChangeTag; never creates/replaces a lost control without a CAS.
    let mutation: (Data, [LZV2AssetInsert], [CKRecord.ID]) async throws -> Void
    func change(_ envelope: Data, _ deleting: [CKRecord.ID] = [],
                inserting: [LZV2AssetInsert] = []) async throws {
        try await mutation(envelope, inserting, deleting)
    }
}

protocol LZCloudKitV2Database {
    func loadControl(_ id: CKRecord.ID) async throws -> LZCloudKitV2Commit
    func exactPresent(_ ids: [CKRecord.ID]) async throws -> Set<CKRecord.ID>
    func exactCiphertext(_ id: CKRecord.ID) async throws -> Data
}

// Real native operator. It only accepts the private CloudKit database of the
// supplied signed container, and never creates/lists zones or scans records.
struct LZCloudKitV2NativeDatabase: LZCloudKitV2Database {
    let scope: LZCloudKitV2Scope
    let container: CKContainer
    private static let recordType = "LibzoraObject" // use existing field types
    private var database: CKDatabase { container.privateCloudDatabase }

    private func authorize() async throws {
        guard container.containerIdentifier == scope.containerIdentifier else { throw LZCloudKitV2Error.boundary }
        let user = try await container.userRecordID()
        let digest = SHA256.hash(data: Data(user.recordName.utf8)).map { String(format: "%02x", Int($0)) }.joined()
        guard digest == scope.appleIdentityDigest else { throw LZCloudKitV2Error.boundary }
    }
    private func check(_ r: CKRecord, id: CKRecord.ID) throws {
        guard r.recordID == id, id.zoneID == scope.zone, r.recordType == Self.recordType,
              r["spaceKey"] as? String == scope.zone.zoneName, r["objectKey"] as? String == id.recordName else {
            throw LZCloudKitV2Error.boundary
        }
    }
    private func validAssetIDs(_ ids: [CKRecord.ID]) -> Bool {
        ids.count <= 32 && Set(ids).count == ids.count && ids.allSatisfy {
            $0.zoneID == scope.zone && $0.recordName.hasPrefix("asset-") &&
                LZCloudKitV2Scope.isHex(String($0.recordName.dropFirst(6)), 64)
        }
    }
    func loadControl(_ id: CKRecord.ID) async throws -> LZCloudKitV2Commit {
        guard id == scope.controlID() else { throw LZCloudKitV2Error.boundary }
        try await authorize()
        let zone = try await database.recordZone(for: scope.zone)
        guard zone.zoneID == scope.zone, zone.capabilities.contains(.atomic) else { throw LZCloudKitV2Error.boundary }
        let record = try await database.record(for: id)
        try await authorize()
        try check(record, id: id)
        guard let tag = record.recordChangeTag, !tag.isEmpty,
              let url = (record["payload"] as? CKAsset)?.fileURL,
              let size = try url.resourceValues(forKeys: [.fileSizeKey]).fileSize,
              try url.resourceValues(forKeys: [.isRegularFileKey]).isRegularFile == true,
              size <= LZCloudKitV2LedgerCipher.maxEnvelope else { throw LZCloudKitV2Error.invalidLedger }
        return LZCloudKitV2Commit(envelope: try Data(contentsOf: url)) { changed, inserting, deleting in
            let insertedIDs = inserting.map(\.id)
            // No generic publish object API. Every new bounded asset is staged
            // and submitted atomically with a conditional control-record update.
            guard self.validAssetIDs(deleting), self.validAssetIDs(insertedIDs),
                  Set(insertedIDs).isDisjoint(with: deleting), record.recordChangeTag == tag,
                  changed.count <= LZCloudKitV2LedgerCipher.maxEnvelope else { throw LZCloudKitV2Error.boundary }
            let directory = FileManager.default.temporaryDirectory.appendingPathComponent("lz-trash-v2-" + UUID().uuidString)
            try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: false)
            defer { try? FileManager.default.removeItem(at: directory) }
            let staged = directory.appendingPathComponent("control")
            try changed.write(to: staged, options: [.atomic])
            record["payload"] = CKAsset(fileURL: staged)
            let additions = try inserting.map { asset in
                guard asset.id == (try self.scope.assetID(LZCloudKitV2TrashOperator.ciphertextKey(asset.ciphertext))),
                      (1...LZCloudKitV2TrashOperator.maxAssetBytes).contains(asset.ciphertext.count) else {
                    throw LZCloudKitV2Error.boundary
                }
                let path = directory.appendingPathComponent(asset.id.recordName)
                try asset.ciphertext.write(to: path, options: [.atomic])
                let newRecord = CKRecord(recordType: Self.recordType, recordID: asset.id)
                newRecord["objectKey"] = asset.id.recordName as CKRecordValue
                newRecord["spaceKey"] = self.scope.zone.zoneName as CKRecordValue
                newRecord["payload"] = CKAsset(fileURL: path)
                return newRecord
            }
            try await self.authorize()
            let currentZone = try await self.database.recordZone(for: self.scope.zone)
            guard currentZone.zoneID == self.scope.zone, currentZone.capabilities.contains(.atomic) else {
                throw LZCloudKitV2Error.boundary
            }
            try await self.authorize()
            let saved = try await self.database.modifyRecords(saving: [record] + additions, deleting: deleting,
                                                                 savePolicy: .ifServerRecordUnchanged, atomically: true)
            guard Set(saved.saveResults.keys) == Set(insertedIDs + [id]),
                  Set(saved.deleteResults.keys) == Set(deleting) else {
                throw LZCloudKitV2Error.unverifiedDeletion
            }
            for (savedID, result) in saved.saveResults { try self.check(result.get(), id: savedID) }
            for result in saved.deleteResults.values { try result.get() }
            try await self.authorize()
        }
    }
    func exactCiphertext(_ id: CKRecord.ID) async throws -> Data {
        guard validAssetIDs([id]) else { throw LZCloudKitV2Error.boundary }
        try await authorize()
        let record = try await database.record(for: id)
        try await authorize()
        try check(record, id: id)
        guard let url = (record["payload"] as? CKAsset)?.fileURL else { throw LZCloudKitV2Error.invalidLedger }
        let resource = try url.resourceValues(forKeys: [.fileSizeKey, .isRegularFileKey])
        guard resource.isRegularFile == true, let size = resource.fileSize,
              (1...LZCloudKitV2TrashOperator.maxAssetBytes).contains(size) else {
            throw LZCloudKitV2Error.invalidLedger
        }
        let bytes = try Data(contentsOf: url)
        guard bytes.count == size, id == (try scope.assetID(LZCloudKitV2TrashOperator.ciphertextKey(bytes)))
            else { throw LZCloudKitV2Error.invalidLedger }
        return bytes
    }
    func exactPresent(_ ids: [CKRecord.ID]) async throws -> Set<CKRecord.ID> {
        guard validAssetIDs(ids) else { throw LZCloudKitV2Error.boundary }
        guard !ids.isEmpty else { return [] }
        try await authorize()
        let results = try await database.records(for: ids, desiredKeys: ["spaceKey", "objectKey"])
        try await authorize()
        guard Set(results.keys) == Set(ids) else { throw LZCloudKitV2Error.unverifiedDeletion }
        var present: Set<CKRecord.ID> = []
        for (id, result) in results {
            do {
                try check(result.get(), id: id)
                present.insert(id)
            } catch let e as CKError where e.code == .unknownItem {
                // Exact, confirmed missing object, never a partial-list guess.
            }
        }
        return present
    }
}

struct LZCloudKitV2TrashOperator {
    let cipher: LZCloudKitV2LedgerCipher
    let database: any LZCloudKitV2Database

    func read() async throws -> LZV2Ledger {
        try cipher.open(await database.loadControl(cipher.scope.controlID()).envelope)
    }
    func at(_ generation: UInt64, _ revision: UInt64) async throws -> (LZCloudKitV2Commit, LZV2Ledger) {
        let current = try await database.loadControl(cipher.scope.controlID())
        let state = try cipher.open(current.envelope)
        guard state.generation == generation, state.revision == revision else { throw LZCloudKitV2Error.conflict }
        return (current, state)
    }

    func moveToTrash(generation: UInt64, revision: UInt64, bookID: String) async throws -> LZV2Selection {
        var (control, state) = try await at(generation, revision)
        guard !state.terminal.contains(bookID), let book = state.books.removeValue(forKey: bookID) else {
            throw LZCloudKitV2Error.notRestorable
        }
        try state.advance()
        let selection = LZV2Selection(bookID: bookID, trashRevision: state.revision)
        state.trash[bookID] = LZV2TrashEntry(selection: selection, book: book)
        try await control.change(cipher.seal(state), [])
        return selection
    }
    func restore(generation: UInt64, revision: UInt64, item: LZV2Selection) async throws {
        var (control, state) = try await at(generation, revision)
        guard let entry = state.trash[item.bookID], entry.selection == item, !state.terminal.contains(item.bookID) else {
            throw LZCloudKitV2Error.notRestorable
        }
        state.books[item.bookID] = entry.book
        state.trash.removeValue(forKey: item.bookID)
        try state.advance()
        try await control.change(cipher.seal(state), [])
    }
    func retire(generation: UInt64, revision: UInt64, jobID: String, confirmed: [LZV2Selection]) async throws {
        var (control, state) = try await at(generation, revision)
        let exact = Set(confirmed).sorted { $0.bookID < $1.bookID }
        guard LZCloudKitV2Scope.isHex(jobID, 32), (1...16).contains(exact.count),
              Set(exact.map(\.bookID)).count == exact.count else { throw LZCloudKitV2Error.invalidSelection }
        if let previous = state.jobs[jobID] {
            guard previous.selection == exact else { throw LZCloudKitV2Error.invalidSelection }
            return
        }
        guard exact.allSatisfy({ state.trash[$0.bookID]?.selection == $0 }) else { throw LZCloudKitV2Error.invalidSelection }
        let assets = Set(exact.flatMap { state.trash[$0.bookID]!.book.assets }).sorted()
        guard assets.count <= 32 else { throw LZCloudKitV2Error.invalidSelection }
        for item in exact {
            state.trash.removeValue(forKey: item.bookID)
            state.terminal.insert(item.bookID)
        }
        state.jobs[jobID] = LZV2RetireJob(selection: exact, candidates: assets, physicallyConfirmed: [])
        try state.advance()
        try await control.change(cipher.seal(state), []) // First durable terminal state, no asset removal.
    }
    // Size cap is conservative for the first in-memory prototype. Larger
    // or more complex imports remain unavailable until child CAS is proven.
    static let maxAssetBytes = 2 * 1024 * 1024
    static func ciphertextKey(_ bytes: Data) -> String {
        SHA256.hash(data: bytes).map { String(format: "%02x", Int($0)) }.joined()
    }

    func publishNew(generation: UInt64, revision: UInt64, bookID: String,
                    book: LZV2Book, stagedCiphertexts: [String: Data],
                    authorizeLocalIntent: () async throws -> Bool) async throws {
        var (control, state) = try await at(generation, revision)
        guard LZCloudKitV2Scope.isHex(bookID, 32), state.books[bookID] == nil,
              state.trash[bookID] == nil, !state.terminal.contains(bookID),
              !(state.stagedImports ?? [:]).values.contains(where: { $0.bookId == bookID }),
              book.importWriteId.map({ state.stagedImports?[$0] == nil && state.cancelledImports?[$0] == nil }) ?? true,
              state.reservedAssets.isDisjoint(with: book.assets),
              !book.assets.isEmpty, book.assets.count <= 8,
              Set(book.assets).count == book.assets.count,
              stagedCiphertexts.count <= book.assets.count, stagedCiphertexts.values.allSatisfy({
                  (1...Self.maxAssetBytes).contains($0.count)
              }), stagedCiphertexts.values.reduce(0, { $0 + $1.count }) <= 4 * 1024 * 1024 else {
            throw LZCloudKitV2Error.invalidSelection
        }
        let ids = try book.assets.map(cipher.scope.assetID)
        let present = try await database.exactPresent(ids)
        guard present.isSubset(of: Set(ids)) else { throw LZCloudKitV2Error.boundary }
        let missingKeys = Set(zip(book.assets, ids).compactMap { present.contains($0.1) ? nil : $0.0 })
        guard missingKeys == Set(stagedCiphertexts.keys) else { throw LZCloudKitV2Error.invalidSelection }
        let inserting = try stagedCiphertexts.map { key, bytes in
            guard key == Self.ciphertextKey(bytes) else { throw LZCloudKitV2Error.invalidSelection }
            return LZV2AssetInsert(id: try cipher.scope.assetID(key), ciphertext: bytes)
        }
        state.books[bookID] = book
        try state.advance()
        guard try await authorizeLocalIntent() else { throw LZCloudKitV2Error.boundary }
        try await control.change(cipher.seal(state), inserting: inserting)
    }

    // A book can update its metadata but not silently drop an asset reference.
    // A future replacement/split flow needs its own tracked GC transaction.
    func updateExisting(generation: UInt64, revision: UInt64, bookID: String, book: LZV2Book) async throws {
        var (control, state) = try await at(generation, revision)
        guard let previous = state.books[bookID], !state.terminal.contains(bookID), book.assets.count <= 32,
              Set(previous.assets) == Set(book.assets), previous.importWriteId == book.importWriteId else {
            throw LZCloudKitV2Error.notRestorable
        }
        let ids = try book.assets.map(cipher.scope.assetID)
        guard try await database.exactPresent(ids) == Set(ids) else { throw LZCloudKitV2Error.invalidSelection }
        state.books[bookID] = book
        try state.advance()
        try await control.change(cipher.seal(state), [])
    }
    func collect(generation: UInt64, revision: UInt64, jobID: String) async throws -> [String] {
        var (control, state) = try await at(generation, revision)
        guard var job = state.jobs[jobID] else { throw LZCloudKitV2Error.invalidSelection }
        let otherReferences = Set(state.books.values.flatMap(\.assets) + state.trash.values.flatMap { $0.book.assets })
            .union(state.reservedAssets)
        let confirmed = Set(job.physicallyConfirmed)
        let keys = job.candidates.filter { !otherReferences.contains($0) && !confirmed.contains($0) }
        let ids = try keys.map(cipher.scope.assetID)
        guard !ids.isEmpty else { return [] }
        let present = try await database.exactPresent(ids)
        guard present.isSubset(of: Set(ids)) else { throw LZCloudKitV2Error.boundary }
        try state.advance()
        // Apple transaction uses the control record CAS and exact asset delete
        // IDs in one custom-zone operation; do not publish a receipt yet.
        try await control.change(cipher.seal(state), ids.filter { present.contains($0) })
        guard try await database.exactPresent(ids).isEmpty else { throw LZCloudKitV2Error.unverifiedDeletion }
        // Only an exact post-read may seal a receipt. A crash/conflict before
        // this CAS leaves a retriable job rather than false physical success.
        var (receipt, after) = try await at(generation, state.revision)
        guard after.jobs[jobID]?.selection == job.selection else { throw LZCloudKitV2Error.conflict }
        job.physicallyConfirmed = confirmed.union(keys).sorted()
        after.jobs[jobID] = job
        try after.advance()
        try await receipt.change(cipher.seal(after), [])
        return keys
    }
}

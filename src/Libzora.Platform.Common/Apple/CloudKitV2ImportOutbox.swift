// Offline-gated. Owns only one V2 account/zone, does no background work and
// must not be instantiated in a production provider until rollout gates pass.
import CryptoKit
import Darwin
import Foundation

enum LZCloudKitV2OutboxError: Error {
    case unsafeLocation, busy, capacity, wrongScope, ambiguousLocalIntent, noPendingWrite
}

struct LZCloudKitV2ImportOutbox {
    private struct Pending: Codable {
        let generation: UInt64
        let prepared: LZCloudKitV2PreparedImport
    }
    private struct Journal: Codable {
        let version: Int
        let scope: String
        var entries: [Pending]
    }
    let directory: URL
    let writer: LZCloudKitV2BookWriter
    let capacity: Int
    private static let maxBytes = 24 * 1024 * 1024
    private var scope: String { writer.operatorAPI.cipher.scope.zone.zoneName }

    init(inside root: URL, writer: LZCloudKitV2BookWriter, capacity: Int = 16) throws {
        let scope = writer.operatorAPI.cipher.scope.zone.zoneName
        guard root.isFileURL, scope.hasPrefix("lz-sync-v2-"),
              LZCloudKitV2Scope.isHex(String(scope.dropFirst("lz-sync-v2-".count)), 64),
              (1...16).contains(capacity) else { throw LZCloudKitV2OutboxError.unsafeLocation }
        let location = root.appendingPathComponent(scope, isDirectory: true)
        guard (try root.resourceValues(forKeys: [.isDirectoryKey, .isSymbolicLinkKey])).isDirectory == true,
              (try root.resourceValues(forKeys: [.isSymbolicLinkKey])).isSymbolicLink == false
        else { throw LZCloudKitV2OutboxError.unsafeLocation }
        do {
            try FileManager.default.createDirectory(at: location, withIntermediateDirectories: false,
                                                     attributes: [.posixPermissions: 0o700])
        } catch let error as CocoaError where error.code == .fileWriteFileExists {}
        let status = try location.resourceValues(forKeys: [.isDirectoryKey, .isSymbolicLinkKey])
        guard status.isDirectory == true, status.isSymbolicLink == false else { throw LZCloudKitV2OutboxError.unsafeLocation }
        self.directory = location
        self.writer = writer
        self.capacity = capacity
    }

    private var target: URL { directory.appendingPathComponent("pending-v1.bin", isDirectory: false) }
    private var key: SymmetricKey {
        HKDF<SHA256>.deriveKey(inputKeyMaterial: writer.operatorAPI.cipher.key, salt: Data(scope.utf8),
            info: Data("libzora-cloudkit-v2-persistent-outbox".utf8), outputByteCount: 32)
    }
    private var binding: Data { Data(("libzora-cloudkit-v2-outbox-v1\n" + scope).utf8) }

    private func withJournal<T>(_ block: (inout Journal) throws -> (T, Bool)) throws -> T {
        let d = try directory.resourceValues(forKeys: [.isDirectoryKey, .isSymbolicLinkKey])
        guard d.isDirectory == true, d.isSymbolicLink == false else { throw LZCloudKitV2OutboxError.unsafeLocation }
        let descriptor = Darwin.open(directory.appendingPathComponent(".pending-lock").path,
                                     O_RDWR | O_CREAT | O_NOFOLLOW | O_NONBLOCK, S_IRUSR | S_IWUSR)
        guard descriptor >= 0 else { throw LZCloudKitV2OutboxError.unsafeLocation }
        defer { _ = Darwin.close(descriptor) }
        var stat = Darwin.stat()
        guard fstat(descriptor, &stat) == 0, (stat.st_mode & S_IFMT) == S_IFREG else {
            throw LZCloudKitV2OutboxError.unsafeLocation
        }
        guard flock(descriptor, LOCK_EX | LOCK_NB) == 0 else { throw LZCloudKitV2OutboxError.busy }
        defer { _ = flock(descriptor, LOCK_UN) }

        // A failed authentication or corrupt journal is never replaced with an
        // empty queue. Account/key switch cannot adopt someone else's work.
        var journal = Journal(version: 1, scope: scope, entries: [])
        var fileStat = Darwin.stat()
        if lstat(target.path, &fileStat) == 0 {
            guard (fileStat.st_mode & S_IFMT) == S_IFREG, (28...Self.maxBytes).contains(Int(fileStat.st_size))
                else { throw LZCloudKitV2OutboxError.unsafeLocation }
            let envelope = try Data(contentsOf: target)
            guard envelope.count == Int(fileStat.st_size) else { throw LZCloudKitV2OutboxError.unsafeLocation }
            let sealed = try AES.GCM.SealedBox(combined: envelope)
            journal = try JSONDecoder().decode(Journal.self, from: AES.GCM.open(sealed, using: key, authenticating: binding))
            guard journal.version == 1, journal.scope == scope, journal.entries.count <= capacity,
                Set(journal.entries.map(\.prepared.writeId)).count == journal.entries.count,
                Set(journal.entries.map(\.prepared.bookId)).count == journal.entries.count else {
                throw LZCloudKitV2OutboxError.wrongScope
            }
        } else if errno != ENOENT { throw LZCloudKitV2OutboxError.unsafeLocation }

        let (result, changed) = try block(&journal)
        if changed {
            let plain = try JSONEncoder().encode(journal)
            guard plain.count + 28 <= Self.maxBytes,
                  let encrypted = try AES.GCM.seal(plain, using: key, authenticating: binding).combined else {
                throw LZCloudKitV2OutboxError.capacity
            }
            // Atomic rename means an app/process interruption yields the
            // previous queue or the fully encrypted new one. Raw book bytes
            // are never written here. No claim of system power-loss durability.
#if os(iOS)
            try encrypted.write(to: target, options: [.atomic, .completeFileProtectionUntilFirstUserAuthentication])
#else
            try encrypted.write(to: target, options: [.atomic])
#endif
        }
        return result
    }

    @discardableResult
    func enqueue(_ prepared: LZCloudKitV2PreparedImport, generation: UInt64) throws -> String {
        guard generation > 0 else { throw LZCloudKitV2OutboxError.wrongScope }
        _ = try writer.validate(prepared)
        return try withJournal { journal in
            if let previous = journal.entries.first(where: { $0.prepared.bookId == prepared.bookId }) {
                guard previous.prepared.writeId == prepared.writeId && previous.generation == generation,
                      previous.prepared.nativeBook.sealedBookManifest == prepared.nativeBook.sealedBookManifest
                    else { throw LZCloudKitV2OutboxError.ambiguousLocalIntent }
                return (previous.prepared.writeId, false)
            }
            guard journal.entries.count < capacity else { throw LZCloudKitV2OutboxError.capacity }
            journal.entries.append(.init(generation: generation, prepared: prepared))
            return (prepared.writeId, true)
        }
    }

    func pendingIds() throws -> [String] {
        try withJournal { ($0.entries.map(\.prepared.writeId), false) }
    }

    // Explicitly invoked by a validated caller; no worker/polling is installed.
    // Live integration must hold the corresponding local intent/session lease
    // while publishing. This proof revalidates BookID, revision and original
    // exact local content fingerprint rather than treating queued data as auth.
    func send(_ writeId: String,
              authorizeLocalIntent: @escaping (String, Int64, String) async throws -> Bool) async throws {
        guard LZCloudKitV2Scope.isHex(writeId, 32) else { throw LZCloudKitV2OutboxError.noPendingWrite }
        let next = try withJournal { journal in
            (journal.entries.first { $0.prepared.writeId == writeId }, false)
        }
        guard let next else { throw LZCloudKitV2OutboxError.noPendingWrite }
        let manifest = try writer.validate(next.prepared)
        let current = try await writer.operatorAPI.read()
        guard current.generation == next.generation,
              current.trash[next.prepared.bookId] == nil, !current.terminal.contains(next.prepared.bookId) else {
            throw LZCloudKitV2OutboxError.wrongScope
        }
        if let already = current.books[next.prepared.bookId] {
            guard already.importWriteId == writeId else { throw LZCloudKitV2OutboxError.ambiguousLocalIntent }
            // Writer path verifies the exact original assets and returns without
            // a second write; that ack stays valid even if local intent expired.
        } else {
            guard try await authorizeLocalIntent(next.prepared.bookId, manifest.localBookRevision,
                                                 next.prepared.originalFingerprint) else {
                throw LZCloudKitV2OutboxError.ambiguousLocalIntent
            }
        }
        try await writer.publish(prepared: next.prepared, generation: next.generation, revision: current.revision) {
            try await authorizeLocalIntent(next.prepared.bookId, manifest.localBookRevision, next.prepared.originalFingerprint)
        }
        // Never discard on a timeout/conflict. An interrupted remove only
        // causes another exact reconciliation using this same write ID.
        try removeExact(next)
    }

    /// Remove a local pending packet only after an explicitly cancelled staged
    /// upload has a durable exact terminal receipt in the identical scope.
    /// This method never sends or deletes cloud content.
    func acknowledgeStagedCancellation(_ writeId: String) async throws {
        guard LZCloudKitV2Scope.isHex(writeId, 32) else { throw LZCloudKitV2OutboxError.noPendingWrite }
        let next = try withJournal { journal in
            (journal.entries.first { $0.prepared.writeId == writeId }, false)
        }
        guard let next, next.prepared.needsStagedUpload == true else { throw LZCloudKitV2OutboxError.noPendingWrite }
        _ = try writer.validate(next.prepared)
        let state = try await writer.operatorAPI.read()
        guard state.generation == next.generation, state.stagedImports?[writeId] == nil,
              state.cancelledImports?[writeId] == next.prepared.bookId,
              state.terminal.contains(next.prepared.bookId) else { throw LZCloudKitV2OutboxError.ambiguousLocalIntent }
        try removeExact(next)
    }

    private func removeExact(_ pending: Pending) throws {
        try withJournal { journal in
            guard let index = journal.entries.firstIndex(where: { $0.prepared.writeId == pending.prepared.writeId })
                else { return ((), false) } // a concurrent exact reconciliation already removed it
            guard journal.entries[index].generation == pending.generation,
                  journal.entries[index].prepared.nativeBook.sealedBookManifest == pending.prepared.nativeBook.sealedBookManifest
                else { throw LZCloudKitV2OutboxError.ambiguousLocalIntent }
            journal.entries.remove(at: index)
            return ((), true)
        }
    }
}

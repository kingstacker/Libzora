// Explicit enrollment logic only. The regular product does not compile this
// module or provide a zone-creation port. Offline callers inject exact fakes.
import CloudKit
import Foundation

struct LZV2EnrollmentIdentity: Equatable {
    let zone: CKRecordZone.ID
    let accountGeneration: UInt64
    let isolatedProfile: Bool
}

struct LZV2EnrollmentPlan: Equatable {
    let identity: LZV2EnrollmentIdentity
    let enrollmentID: String
}

protocol LZV2EnrollmentPort {
    // nil means confirmed absence of the exact control in the exact zone,
    // never a timeout, partial response, or identity change.
    func fetchExactControl(_ id: CKRecord.ID) async throws -> Data?
    // The only allowed creation. Existing zones/control must never be reused
    // or overwritten unless the receipt already proves this enrollment.
    func createExactNewZoneAndControl(_ id: CKRecord.ID, initial: Data) async throws
}

actor LZCloudKitV2Enrollment {
    private let cipher: LZCloudKitV2LedgerCipher
    private let port: any LZV2EnrollmentPort
    private var prepared: LZV2EnrollmentPlan?
    private var active: LZV2EnrollmentPlan?
    private var inFlight = false
    private var verifiedEnrollments: Set<String> = []

    init(cipher: LZCloudKitV2LedgerCipher, port: any LZV2EnrollmentPort) {
        self.cipher = cipher
        self.port = port
    }

    // A read-only preflight. A profile is valid only when the approved
    // coordinator has verified the actual account and standalone local root.
    func prepare(observed: LZV2EnrollmentIdentity, confirmation: String) throws -> LZV2EnrollmentPlan {
        guard observed.zone == cipher.scope.zone, observed.isolatedProfile, observed.accountGeneration > 0,
              LZCloudKitV2Scope.isHex(confirmation, 32), active == nil, prepared == nil, !inFlight else {
            throw LZCloudKitV2Error.boundary
        }
        let plan = LZV2EnrollmentPlan(identity: observed, enrollmentID: confirmation)
        prepared = plan
        return plan
    }

    func enable(_ plan: LZV2EnrollmentPlan,
                observe: () async throws -> LZV2EnrollmentIdentity) async throws {
        guard prepared == plan, active == nil, !inFlight else { throw LZCloudKitV2Error.boundary }
        inFlight = true
        defer { inFlight = false }
        guard try await observe() == plan.identity, prepared == plan else { throw LZCloudKitV2Error.boundary }
        let exact = cipher.scope.controlID()
        let existing = try await port.fetchExactControl(exact)
        guard try await observe() == plan.identity, prepared == plan else { throw LZCloudKitV2Error.boundary }
        let envelope: Data
        if let existing {
            // A retry can adopt only its own exact receipt, not a legacy or
            // unknown control. A different key fails deciphering as well.
            envelope = existing
        } else {
            guard !verifiedEnrollments.contains(plan.enrollmentID) else { throw LZCloudKitV2Error.boundary }
            let initial = LZV2Ledger(zoneName: cipher.scope.zone.zoneName, generation: 1, revision: 0,
                                    enrollmentID: plan.enrollmentID)
            try await port.createExactNewZoneAndControl(exact, initial: cipher.seal(initial))
            guard prepared == plan, let reread = try await port.fetchExactControl(exact)
                else { throw LZCloudKitV2Error.boundary }
            envelope = reread
        }
        let receipt = try cipher.open(envelope)
        guard receipt.generation == 1, receipt.enrollmentID == plan.enrollmentID,
              try await observe() == plan.identity, prepared == plan else { throw LZCloudKitV2Error.boundary }
        verifiedEnrollments.insert(plan.enrollmentID)
        active = plan
        prepared = nil
    }

    func isActive(_ plan: LZV2EnrollmentPlan) -> Bool { active == plan }

    /// Roll back local selection/in-flight completion only. A remote enrollment
    /// with an uncertain commit is retained, not deleted or replaced by V1.
    func rollback() { active = nil; prepared = nil }
}

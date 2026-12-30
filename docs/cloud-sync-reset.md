# Official cloud reset contract

## Scope and user intent

On iOS, Profile → Backup & Restore has a dedicated Reset cloud sync data action
below the local backup controls. Opening it only checks availability. It never clears
cloud data in response to decryption failure or an ordinary sync. Reset requires
an authenticated owner in the same international account, endpoint, environment
and session, a typed `RESET CLOUD SYNC` confirmation, account password or bound
Apple reauthentication, and a final destructive confirmation.

Reset does not require the old encryption key or an active cloud subscription.
It does not delete the local library, local book files or local reading data, and
must not affect another region, account, iCloud, S3 or WebDAV. The present reset
entry is official-cloud only. S3/WebDAV users can choose a separate directory or
manage their own storage; there is no automatic bulk-delete fallback.

## Server protocol

- `GET /api/cloud-sync/status` advertises `version: 1`,
  `resetSupported: true`, and a nonnegative Int64 `syncGeneration`.
  A missing capability means unsupported, not permission to attempt deletion.
- `POST /api/cloud-sync/reset` sends bounded JSON with a known Content-Length:
  `requestId`, `expectedGeneration`, `confirmation`, and either
  `currentPassword` or `appleIdentityToken` + `appleNonce` (optional
  `appleAuthorizationCode`). It sends no encryption key, account ID or region
  override. Apple requests use the existing challenge endpoint with action
  `cloud-reset`.
- A committed response must contain **all** of `version: 1`, the same
  `requestId`, `syncGeneration: expectedGeneration + 1`, and boolean
  `cleanupPending`. Missing, foreign or inconsistent fields never count as
  success. The sheet keeps an exact retry in memory only; no credential, Apple
  proof or reset request is persisted.
- The server advances the generation under its account-serialized transaction,
  retires the logical object namespace and pending upload authorizations, and
  schedules physical cleanup through its existing safe queue. No old upload or
  Worker ticket can publish into the new generation.
- After the first reset, cloud object/list/upload/commit/delete requests require
  `X-Libzora-Sync-Generation` matching the account. Status/reset are exempt.
  Generation zero retains pre-reset client compatibility. The server rejects
  old clients without a matching header after a reset.

The matching server implementation lives in the separate Libzora_server
repository. Its migration, gateway route, database integration tests and
isolated Worker/R2 acceptance must be completed before enabling reset in a live
service. Client capability checks deliberately keep unsupported deployments
closed.

## Client sequencing and crash safety

`S3SyncService.ResetOfficialCloudAsync` rejects a busy transfer gate instead of
queuing a destructive action behind a long upload. It checks the expected owner
again, disables the saved official profile before making the reset request, and
remains disabled on uncertain or failed results. It never resumes automatically.

After a verified response it clears only the old cloud target's derived
baseline, clears the device-local sync/backup key, saves a disabled profile for
the new generation and invalidates library-sync confirmation. The new storage
identity partitions subsequent baselines, snapshot caches and upload spools
away from old checkpoints. Existing book rows and files are kept.

Another device's normal/automatic sync never adopts a newer server generation.
Explicit re-enable first acknowledges the server reset, disables the old local
profile and requires new key setup and library confirmation. This prevents
unattended old-key uploads into a newly empty cloud space.

## Presentation and scheduling

The native app owns manual, pull and automatic sync progress across navigation.
Bookshelf, reading materials and reading data pulls refresh locally and request
one manual sync for the enabled saved provider, regardless of the auto switch.
Repeated pulls share one app-owned request. Disabled sync remains local-only.
Local book/import and reading-data writes use a coalescing debounce; a write
made during a transfer remains pending for a follow-up pass.

Successful and no-change results appear once in a short-lived toast capsule.
Active file progress and resumable paused/error details remain available.
Account/session changes cancel or discard stale results. The sync form displays
neutral loading while checking access rather than presenting an incorrect off
switch.

## Irreversible loss and cleanup limits

Cloud-only files and reading data without a local copy cannot be recovered
following reset. Users should check other devices for copies or a retained key
before confirming. New keys do not decrypt old backups.

`cleanupPending` reports queued physical work, not immediate physical erasure.
The server's existing in-flight safety deadline and cleanup delay still apply.
Already issued short-lived signed reads cannot be instantaneously revoked;
new old-generation list/read/sign requests are blocked. Membership is unchanged;
new uploads still require normal device and cloud entitlement authorization.

## Verification

- `OfficialCloudQaObjectStoreTests.Reset.cs`: no-key reset, local preservation,
  malformed replies, exact retries, unsupported/foreign/unconfirmed rejection,
  generation mismatch before object access and explicit reconfiguration.
- `SyncBuyoutTests.Automatic.cs` and `AutomaticSyncCoordinatorTests.cs`: imported
  books, in-flight writes, debounce, disabled/changed targets and account/permit
  isolation.
- `NativeSyncRunTests.swift`: transient success, paused/errors, stale events,
  coalesced pulls, navigation ownership and account/onboarding cancellation.
- `test_ios_sync_refresh.py`: all three page refresh contracts.

Do not use real user cloud reset as a QA smoke test. Exercise destructive cases
only with an explicitly isolated synthetic account and storage environment.

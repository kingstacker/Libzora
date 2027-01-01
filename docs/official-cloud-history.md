# Official cloud version history

Version history is an official-cloud v7 feature, not protocol rollback. Book files and covers are shared by encrypted references; the API never receives the sync key or plaintext library metadata. Do not enable a user's disabled sync connection to create or restore history.

## User workflow

Desktop: Sync details → Version history. iOS: Sync → Version history. Close the reader before saving or restoring a version.

On iOS, pull down to refresh. **Sync and save snapshot** shows progress in its row. On desktop and iOS, **Restore** beside a timestamp opens a preview before full replacement. If another device already restored the cloud library, apply that version first. Applying the latest cloud version is a separate recovery path, not a historical comparison.

- **Sync and save snapshot** first reconciles local changes, then pins the current authenticated device head. Pins survive subsequent publications until explicitly deleted or until the account's storage limits prevent a new publication. Unchanged data does not create duplicate versions.
- **Automatic history** retains at most one previous view per hour when space is available. The service compacts automatic versions to hourly points for the last day, daily points for the last week and weekly points for the remainder of a 30-day window. Existing references remain protected until that historical head retires. Old automatic history is pruned during later publications; retention does not delete content as soon as a clock boundary is reached.
- A batch of at least ten added/removed books pins the previous view as a protection snapshot before publication. This can fail if preserving the version would exceed quota; it must not silently destroy a pinned version to make room.
- **Restore preview** authenticates and decrypts only the selected historical head on device and compares it to the verified synchronized baseline. Books, annotations, bookmarks and page tabs show current and target totals, restored and removed IDs, and changed records with matching IDs. Book changes refer to metadata. These are counts, not a field-by-field diff. Never include titles, notes, IDs or row payloads in the summary, upload or log the counts, or add them to list metadata. A failed preview offers retry, not replacement. Refresh invalidates the preview; use the same source ID, cursor and epoch at confirmation.
- **Merge missing content** recovers missing books, annotations, bookmarks and related records while keeping current values for existing IDs. **Merge selected book** limits that recovery to one selected book. This is not an overwrite operation for a single current book.
- **Restore entire library** selects the historical portable library view. It does not restore account sessions, credentials or platform-only settings. The API archives all current device heads as protection versions and atomically publishes a new checkpoint.
- **Delete snapshot** requires confirmation. Deleting a pin on a current head merely removes the pin; it never deletes the active device head. Deleting an archived version releases its historical references, not necessarily physical space immediately.

The API bounds the list to 256 saved versions. Saved heads and objects referenced only by history count toward the normal cloud quota; shared files are not duplicated. The displayed exclusive history usage includes archived manifests and objects referenced by archived versions but not by current heads. It is not the immediate reclaimable physical storage amount.

## Restore safety

A restore uses a new commit ID and an incremented account restore epoch, not older synchronization timestamps. The epoch is authenticated inside the manifest. Ordinary readers reject heads for a different epoch; historical preview may explicitly read an older epoch. The server accepts the new head only if the expected cursor, source version, account/session, generation, quota, references and old head version still match. Staged uploads retain the epoch they were authorized for and cannot publish an older library after another device restores it.

Before preparing a restore, the client must be synchronized and have no pending deletions or cleanup. A changed remote view invalidates the preview. Before replacing local data, the backup importer acquires the exclusive writer lock and revalidates the original database revision, settings, file proofs and prepared archive. A new local edit, login generation or changed connection prevents replacement. Full replacement and adoption restore the synchronized preferences and field versions, not the temporary library’s sync, AI or mail profiles. Merge includes annotations retained outside the library and never imports progress or statistics across a reading-data reset. Confirmed deletion of a saved version does not require a successful preview or a clean local baseline. The authenticated prepared archive is imported through the existing backup journal and rollback mechanism; restart after success so no open service writes an old in-memory state.

Other devices do not automatically merge their pre-restore libraries. They expose **Apply cloud version** and require explicit confirmation. Before applying it, the client saves a local encrypted protection archive, retaining unsynced imports and notes and materializing cloud-only book files needed by that archive. A missing/corrupt file aborts the operation rather than discarding local data. Recovery after a lost response or interrupted import follows the same explicit adoption path. A later server restore leaves an older local epoch fenced again.

The historical source and all pre-restore protection versions remain available for undo while retained. Restoring a protection version is another forward commit with a new epoch. An active authorized official-cloud connection is required; this page does not bypass expired entitlements or perform retained-account export.

## Validation

Exercise history list/pin/delete, cross-account isolation, shared-reference protection, quota limits, hourly compaction, stale cursor, epoch mismatch, malformed or missing segments, lost publication acknowledgement, local edits during preparation, full/merge/selected recovery and offline replicas. Fixtures must be synthetic and use new temporary PostgreSQL clusters. The `.nativepreview.history` Debug-only simulator fixture is read-only and cannot mutate a real cloud or local library.

# CloudKit V2 trash groundwork

This is not an enabled sync provider. Existing iCloud settings and the legacy Apple native build do not link or invoke V2. There is no automatic activation, migration, cleanup or deletion of the current iCloud library. Disconnecting or removing the app is not a cloud cleanup action.

V2 uses a separately derived CloudKit private custom zone and a versioned encrypted control record. It stages encrypted imports before publication and binds acknowledged writes to an exact generation. The retirement transaction records terminal book state before any cleanup. Cleanup plans contain only the selected book's unreferenced managed objects, preserve shared objects, and re-read exact keys before final acknowledgement. A stale writer cannot restore a book after its terminal state. The managed V1 evidence verifier is read-only and returns a blocking result for the real legacy default zone until a reliable write freeze and a complete authenticated inventory can be established.

The offline transport and retirement fixtures exercise failure, retry, reference preservation and old-writer fencing without connecting to a user's cloud. The current app has no V2 trash or enrollment route. Keep read-only legacy evaluation, product activation, real two-device validation and any approved migration or cleanup as separate work.

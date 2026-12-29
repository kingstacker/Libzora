# Official cloud delta sync (v7)

Official cloud uses v7 exclusively whenever the official cloud service is enabled. There is no separate protocol opt-in, account allowlist or v6 fallback. The user's cloud-sync preference remains unchanged; an application upgrade does not enable a disabled connection. S3, WebDAV and iCloud retain their existing v6 contracts. Deploy the paired server before distributing the new client, and validate Worker/R2 transport in isolated storage before a production rollout.

## Required capabilities

A verified international status response must report `deltaProtocol: 7`, a nonnegative `deltaCursor` and safe snapshot reference registration. Missing, zero or unsupported protocol versions are rejected by the product transport. The server rejects every v6 snapshot write and destructive reclamation request, including uploads begun before the upgrade and writes attempted before the first v7 status query. Rollback is not a feature flag flip. Never reset the user's cloud, change their key, copy between regions or delete their data to resolve a compatibility failure.

A new device starts with an authenticated v7 checkpoint. No older official-cloud transport, migration flag, importer or automatic format conversion exists. An unsupported head stops the pass before publication. The local client pins its own published ETag; a changed version forces a read even when the feed has not advanced. An absent head is created conditionally, never by adopting an intervening writer's version.

A v7 manifest is an encrypted envelope with `Version` and `MinimumReaderVersion` set to 7 and a `libzoraDeltaHead` extension. Old readers reject it. It references a bounded sequence of immutable encrypted objects, not local paths. The shared portable entity schema is not a separate official-cloud protocol. A read-only export reconstructs the same authenticated v7 data without publishing or reclaiming objects.

## Publication and recovery

1. Capture the local SQLite revision and changed records. Reconcile with verified peer snapshots using the existing entity merge, deletion, history and settings rules. Durable changes newer than the captured baseline remain outstanding.
2. Build a checkpoint or a changeset against this device's previous published view. Use a new random commit identifier. Bind the account/environment/generation scope, device, predecessor and commit inside authenticated encryption. The server never receives the key or plaintext record contents. Wire object names are keyed; the service can still observe sizes, timing, device keys and opaque references.
3. Persist the encrypted pending segment and authenticated retry metadata locally. Upload the immutable segment using the normal encrypted Worker path. Publish the manifest last, using the observed snapshot version and registering all retained segments plus required book objects. Interrupted uploads can reuse the segment; a lost commit response requires reading and merging the authoritative head. Do not treat an uploaded segment as published until its manifest commits.
4. Persist the validated local head, its local authentication seal and the last applied feed cursor. The cursor refers to the server view **before** this client's publication. A self-notification is not an acknowledgement of changes on another device.
5. On the next pass, compare the authorized feed cursor with the saved one. Reject regressions, gaps and mismatches. A concurrent listing/feed mismatch requires a fresh authorized pass. A truncated feed explicitly requesting reset forces a full head read; it is not permission to erase data. Verify the final per-device commit against the manifest. A cursor alone is not proof of authenticity.

The public segment framing contains the transport magic, format marker, random salt, nonce, authentication tag and padded ciphertext. The baseline digest, device, commit context and timestamp are reconstructed locally for authentication, not serialized into that public header. The control plane still sees the opaque commit ID, device object key, generation, size and reference list. The bounded feed delivers at most 500 changes per page, including retired object keys. A client behind the 2,048-event window must reconcile from authenticated heads.

Active v7 readers batch durable progress and time changes over a 45-second window, without postponing explicit sync, reader exit or background flush. This interval is a scheduling target, not a guarantee when offline, throttled, suspended, or in power-saving mode. The same authenticated changeset can contain both a reading-position record and other concurrent edits. No dedicated server plaintext progress API exists.

A manifest supports up to 20,016 references to accommodate 20,000 library objects and up to 16 segments. Revisioned cleanup covers the 50,000-object namespace and retires covered heads before orphaned objects, chaining the revision returned by each batch of at most 10,000 keys.

The chain is bounded to 16 segments and 16 MiB of cumulative changes after its checkpoint. On rotation a fresh checkpoint replaces the chain in the new manifest. Old segments are only eligible for the existing retention and revision-pinned reclamation process. Purge corrections and compaction use standalone checkpoints. Unknown forward-compatible data must never authorize reclamation. A bounded sealed replay cache can reuse a byte-identical authenticated prefix; mutable merge objects must not escape into the cache.

## Validation before enablement

Use synthetic accounts and empty isolated storage only. Cover wrong keys and scope, altered, missing or reordered segments, offline changes, truncated feeds, dropped responses, duplicate submissions, conditional conflicts, old-client in-flight uploads, account switches, reset generation changes, quota exhaustion, revocation, offline devices, retained export and checkpoint recovery. Compare reconstructed libraries against the original data, including reading statistics, annotations, deletion and settings. Simulated object-store timings do not predict production latency. Never log signed tickets, sync keys, user data or full object paths.
